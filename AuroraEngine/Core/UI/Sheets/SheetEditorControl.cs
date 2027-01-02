using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.EditingBar;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Search;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.Core.UI.Windows;
using Image = Arctis.Imaging.Image;
using System.Numerics;
using System.Text;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Sheets
{
    // One open sheet: the scroll viewport, the grid under it, the page tabs, and the file behind them.
    [A_XSDType("SheetEditor", "UI")]
    public sealed class SheetEditorControl : StackPanelControl, IClipboardTarget, IFileEditor, IFindable
    {
        public SheetDocument document { get; private set; } = null!;
        public string? path { get; private set; }
        public bool unsaved => document.unsaved;
        public UndoStack undo => document.undo;

        bool IFileEditor.isDirty => unsaved;

        // selection, in cells
        public int activeRow { get; private set; }
        public int activeColumn { get; private set; }
        public int anchorRow { get; private set; }
        public int anchorColumn { get; private set; }

        // the cell the field is open on
        public bool editing { get; private set; }
        public int editRow { get; private set; }
        public int editColumn { get; private set; }

        private SheetControl? sheet;
        public readonly ScrollableControl scroller;
        private readonly SheetPageStripControl strip;

        // the shown page; kept when it is removed so a neighbour can be shown
        public int pageIndex { get; private set; }

        // the last copy's text and the cells it came from, for Paste link
        private static string? copiedText;
        private static (SheetDocument document, string? path, SheetPage page, int top, int left, int bottom, int right) copiedFrom;
        private static int[] copiedRows = Array.Empty<int>();

        // honoured at the end of Arrange
        private bool scrollToActivePending;
        private SessionTab? pendingView;

        // the layer edits land in: the picked one while it is on the page, else the topmost
        private SheetLayer? pickedLayer;
        private SheetLayer Layer => pickedLayer != null && sheet!.page.layers.Contains(pickedLayer) ? pickedLayer : sheet!.page.layers[^1];
        public SheetLayer editLayer => Layer;

        public SheetPage page => sheet!.page;

        // formula bar: the active cell's address and its text
        private readonly LabelControl cellName;
        private readonly TextBoxControl formula;

        // what the editing bar's tools do here, made the first time a bar asks
        public BarFunctions? bar => field ??= new SheetBar(this);

        CaretPlace IFileEditor.place => sheet != null && !bare ? CaretPlace.Cell(activeRow, activeColumn, sheet.page.name) : default;

        [A_XSDElementProperty("Bare", "UI", "Shows the cells alone: no formula bar, headers, page tabs or selection.")]
        public bool bare
        {
            get => field;
            set
            {
                field = value;
                FindByName("SheetEditor.Bar").hidden = value;
                strip.hidden = value;
            }
        }

        public SheetEditorControl()
        {
            ParseXML("sheet-editor", this);
            cellName = (LabelControl)FindByName("SheetEditor.Cell");
            formula = (TextBoxControl)FindByName("SheetEditor.Formula");
            formula.onCommit = value => { CommitFormula(value); if (sheet != null) UIEngine.SetActiveControl(sheet); };
            formula.onCancel = () => { SyncFormula(); if (sheet != null) UIEngine.SetActiveControl(sheet); };
            formula.onBlur = () => CommitFormula(formula.text);

            Scroller viewport = (Scroller)FindByName("SheetEditor.Scroll");
            viewport.editor = this;
            scroller = viewport;
            strip = (SheetPageStripControl)FindByName("SheetEditor.Pages");
            strip.Attach(this);
            SheetBook.changed += BookChanged;
        }

        public override void OnDestroy()
        {
            SheetBook.changed -= BookChanged;
            base.OnDestroy();
        }

        public void LoadPath(string nameOrPath)
        {
            path = Path.GetFullPath(Path.IsPathRooted(nameOrPath) ? nameOrPath : Paths.Doc(nameOrPath));
            Load(SheetBook.Get(path));
            if (SheetCsv.IsCsv(path)) strip.Hide();
        }

        public void Load(SheetDocument loaded)
        {
            document = loaded;
            version++;
            Build(0);
        }

        // A fresh grid on one page, the selection back at A1 and the view at the top.
        private void Build(int index)
        {
            bool active = sheet != null && (ReferenceEquals(UIEngine.activeControl, sheet) || ReferenceEquals(UIEngine.activeControl, sheet.field));
            pageIndex = index;
            pickedLayer = null;
            editing = false;
            activeRow = activeColumn = anchorRow = anchorColumn = 0;

            sheet?.Destroy();
            sheet = new SheetControl(this, document.pages[index]);
            sheet.field.onCommit = value => FinishEdit(value, true);
            sheet.field.onBlur = () => { if (editing) FinishEdit(sheet!.field.text, false); };
            sheet.field.onCancel = CancelEdit;
            scroller.AddChild(sheet);
            scroller.SetScrollOffset(Vector2.Zero);
            GatherFound();
            if (active) UIEngine.SetActiveControl(sheet);
            strip.Sync();
            SyncFormula();
        }

        #region ---- file ----
        public void Save()
        {
            if (editing) sheet!.field.Commit();
            if (path == null) return;
            document.Save(path);
            document.unsaved = false;
        }

        public void Repath(string newPath, string name)
        {
            path = newPath;
            document.name = name;
        }

        // Cells changed somewhere in the vault: this file's own edits make it unsaved.
        private void BookChanged(SheetDocument? edited)
        {
            if (ReferenceEquals(edited, document)) document.unsaved = true;
            version++;
            if (sheet == null || destroyed) return;

            int index = document.pages.IndexOf(sheet.page);
            if (index < 0)
            {
                Build(Math.Min(pageIndex, document.pages.Count - 1));
                return;
            }
            pageIndex = index;
            if (document.fixedSize)
            {
                anchorRow = Math.Min(anchorRow, sheet.page.rows - 1);
                anchorColumn = Math.Min(anchorColumn, sheet.page.columns - 1);
                if (activeRow >= sheet.page.rows || activeColumn >= sheet.page.columns) Select(activeRow, activeColumn, true);
            }
            if (!editing) KeepOnMerge();
            sheet.CellsChanged();
            strip.Sync();
            SyncFormula();
        }

        public void Undo()
        {
            if (undo.Undo()) RequestScrollToActive();
        }

        public void Redo()
        {
            if (undo.Redo()) RequestScrollToActive();
        }
        #endregion

        #region ---- pages ----
        public void ShowPage(int index)
        {
            if (sheet == null || index < 0 || index >= document.pages.Count || ReferenceEquals(sheet.page, document.pages[index])) return;
            if (editing) sheet.field.Commit();
            Build(index);
        }

        public void AddPage()
        {
            if (editing) sheet!.field.Commit();
            Record("Add page", new SheetPageEdit(document, document.pages.Count, SheetPage.Blank(FreePageName()), true));
            ShowPage(document.pages.Count - 1);
        }

        // A CSV file as a new page named after it, shown after; one undo step.
        public void ImportPage(string csvPath)
        {
            if (editing) sheet!.field.Commit();
            SheetPage page = SheetCsv.Load(csvPath).pages[0];
            string name = page.name.Trim();
            if (name.Length == 0 || name.Contains('!') || document.pages.Exists(other => other.name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                name = FreePageName();
            page.name = name;

            Record("Import CSV", new SheetPageEdit(document, document.pages.Count, page, true));
            ShowPage(document.pages.Count - 1);
        }

        // The last page stays.
        public void DeletePage(int index)
        {
            if (document.pages.Count < 2 || index < 0 || index >= document.pages.Count) return;
            if (editing) sheet!.field.Commit();
            Record("Delete page", new SheetPageEdit(document, index, document.pages[index], false));
        }

        // False for an empty name, one holding "!", or another page's.
        public bool RenamePage(int index, string name)
        {
            name = name.Trim();
            if (index < 0 || index >= document.pages.Count) return false;

            SheetPage page = document.pages[index];
            if (name == page.name) return true;
            if (name.Length == 0 || name.Contains('!')) return false;
            foreach (SheetPage other in document.pages)
                if (!ReferenceEquals(other, page) && other.name.Equals(name, StringComparison.OrdinalIgnoreCase)) return false;

            Record("Rename page", new SheetPageRenameEdit(document, page, page.name, name));
            return true;
        }

        // Writes "<sheet> - <page>.csv" beside the file, over an earlier export; the written path, or null without a file.
        public string? ExportPage(int index)
        {
            if (path == null || index < 0 || index >= document.pages.Count) return null;
            if (editing) sheet!.field.Commit();

            SheetPage page = document.pages[index];
            string name = SheetBook.BaseName(path);
            string target = Path.Combine(Path.GetDirectoryName(path)!, $"{name} - {page.name}{SheetCsv.extension}");
            SheetCsv.Export(page, target);
            return target;
        }

        private string FreePageName()
        {
            for (int n = 1; ; n++)
            {
                string name = "Sheet " + n;
                if (!document.pages.Exists(page => page.name.Equals(name, StringComparison.OrdinalIgnoreCase))) return name;
            }
        }

        private void Record(string label, IEditRecord edit)
        {
            using (undo.Begin(label))
            {
                edit.Redo();
                undo.Push(edit);
            }
        }
        #endregion

        #region ---- layers ----
        public void EditLayer(SheetLayer layer)
        {
            if (editing) sheet!.field.Commit();
            pickedLayer = layer;
        }

        public void ToggleLayer(SheetLayer layer)
        {
            if (editing) sheet!.field.Commit();
            Record(layer.visible ? "Hide layer" : "Show layer", new SheetLayerShowEdit(document, page, layer));
        }

        // A new layer on top, edited from then on.
        public void AddLayer()
        {
            if (editing) sheet!.field.Commit();
            SheetLayer layer = new SheetLayer { name = FreeLayerName() };
            Record("Add layer", new SheetLayerEdit(document, page, page.layers.Count, layer, true));
            pickedLayer = layer;
        }

        // Deletes the edited layer; the last one stays.
        public void DeleteLayer()
        {
            if (page.layers.Count < 2) return;
            if (editing) sheet!.field.Commit();
            SheetLayer layer = Layer;
            Record("Delete layer", new SheetLayerEdit(document, page, page.layers.IndexOf(layer), layer, false));
        }

        private string FreeLayerName()
        {
            for (int n = 1; ; n++)
            {
                string name = "Layer " + n;
                if (!page.layers.Exists(layer => layer.name.Equals(name, StringComparison.OrdinalIgnoreCase))) return name;
            }
        }
        #endregion

        #region ---- selection ----
        public void Select(int row, int column, bool extend)
        {
            bool clamped = sheet != null && document.fixedSize;
            activeRow = Math.Clamp(row, 0, clamped ? sheet!.page.rows - 1 : int.MaxValue);
            activeColumn = Math.Clamp(column, 0, clamped ? sheet!.page.columns - 1 : int.MaxValue);
            KeepOnMerge();
            if (!extend)
            {
                anchorRow = activeRow;
                anchorColumn = activeColumn;
            }

            sheet?.InvalidateLayout();
            RequestScrollToActive();
            SyncFormula();
        }

        // Steps from the active cell, from the far side of the merge it is.
        public void Move(int rows, int columns, bool extend)
        {
            SheetRange from = Active();
            int row = (rows > 0 ? from.bottom : from.top) + rows;
            if (sheet != null && rows != 0) row = rows > 0 ? sheet.page.NextShown(row) : sheet.page.PreviousShown(Math.Max(0, row));
            Select(row, (columns > 0 ? from.right : from.left) + columns, extend);
        }

        // The active cell, or the merge it is.
        internal SheetRange Active() => sheet != null && sheet.page.MergeAt(activeRow, activeColumn, out SheetRange merge)
            ? merge : new SheetRange(activeRow, activeColumn, activeRow, activeColumn);

        // Has a merge's top left cell active in place of one it covers.
        private void KeepOnMerge()
        {
            if (sheet != null && sheet.page.MergeAt(activeRow, activeColumn, out SheetRange merge)) (activeRow, activeColumn) = (merge.top, merge.left);
        }

        // Commits an open edit, then steps down (up with back).
        public void Enter(bool back)
        {
            if (editing) sheet!.field.Commit();
            Move(back ? -1 : 1, 0, false);
        }

        // Commits an open edit, then steps right (left with back).
        public void Tab(bool back)
        {
            if (editing) sheet!.field.Commit();
            Move(0, back ? -1 : 1, false);
        }

        public void SelectAll()
        {
            (int rows, int columns) = sheet!.page.Used();
            anchorRow = anchorColumn = 0;
            Select(Math.Max(0, rows - 1), Math.Max(0, columns - 1), true);
        }

        public bool IsSelected(int row, int column) => Range().Contains(row, column);

        // The selected cells, every merge among them whole.
        internal SheetRange Range()
        {
            SheetRange picked = new SheetRange(Math.Min(anchorRow, activeRow), Math.Min(anchorColumn, activeColumn),
                Math.Max(anchorRow, activeRow), Math.Max(anchorColumn, activeColumn));
            return sheet != null ? sheet.page.Whole(picked) : picked;
        }

        // Shown rows of the page from a row down, as many as asked.
        private int[] ShownRows(int from, int count)
        {
            int[] rows = new int[count];
            int row = sheet!.page.NextShown(from);
            for (int i = 0; i < count; i++)
            {
                rows[i] = row;
                row = sheet.page.NextShown(row + 1);
            }
            return rows;
        }

        // How many of a range's rows are shown.
        private int ShownIn(in SheetRange range)
        {
            int count = 0;
            for (int r = sheet!.page.NextShown(range.top); r <= range.bottom; r = sheet.page.NextShown(r + 1)) count++;
            return count;
        }

        internal void RequestScrollToActive()
        {
            scrollToActivePending = true;
            scroller.InvalidateArrange();
        }
        #endregion

        #region ---- editing ----
        // Opens the field on the active cell, holding its text with keep, empty without.
        public void BeginEdit(bool keep)
        {
            if (editing || sheet == null || sheet.page.IsHidden(activeRow)) return;

            editing = true;
            (editRow, editColumn) = (activeRow, activeColumn);

            TextBoxControl field = sheet.field;
            SheetFormat format = sheet.page.Format(editRow, editColumn);
            field.fontName = format.font ?? "default";
            field.fontSize = sheet.SizeOf(in format);
            field.text = keep ? Layer.Get(editRow, editColumn) ?? string.Empty : string.Empty;
            UIEngine.SetActiveControl(field);
            field.Focus();
            if (keep) field.MoveCaret(CaretMove.LineEnd, false);

            sheet.InvalidateLayout();
            RequestScrollToActive();
        }

        // Writes chars typed over a cell that is not being edited, replacing what it held.
        public void TypeOver(Queue<char> input)
        {
            if (editing || input.Count == 0) return;

            BeginEdit(false);
            if (!editing)
            {
                input.Clear();
                return;
            }
            while (input.Count > 0)
                sheet!.field.WriteChar(input.Dequeue());
        }

        private void FinishEdit(string value, bool refocus)
        {
            if (!editing) return;
            editing = false;

            Write("Edit cell", new List<(int, int, string?)> { (editRow, editColumn, value) });
            if (refocus) UIEngine.SetActiveControl(sheet!);
            sheet!.InvalidateLayout();
        }

        private void CancelEdit()
        {
            if (!editing) return;
            editing = false;

            UIEngine.SetActiveControl(sheet!);
            sheet!.InvalidateLayout();
        }

        // Empties every selected cell of the edited layer.
        public void Clear() => Clear("Clear cells");

        private void Clear(string label)
        {
            if (editing || sheet == null) return;

            (int top, int left, int bottom, int right) = Range();
            List<(int, int, string?)> cleared = new List<(int, int, string?)>();
            foreach (long key in Layer.cells.Keys)
            {
                int row = SheetDocument.RowOf(key);
                int column = SheetDocument.ColumnOf(key);
                if (row >= top && row <= bottom && column >= left && column <= right && !sheet.page.IsHidden(row))
                    cleared.Add((row, column, null));
            }

            Write(label, cleared);
        }

        // One undo step setting each cell to its value.
        private void Write(string label, List<(int row, int column, string? value)> cells)
        {
            List<(int, int, string?, string?)> changed = new List<(int, int, string?, string?)>();
            foreach ((int row, int column, string? value) in cells)
            {
                string? before = Layer.Get(row, column);
                string? after = string.IsNullOrEmpty(value) ? null : value;
                if (before != after) changed.Add((row, column, before, after));
            }
            if (changed.Count == 0) return;

            SheetCellEdit edit = new SheetCellEdit(document, sheet!.page, Layer, changed);
            using (undo.Begin(label))
            {
                edit.Redo();
                undo.Push(edit);
            }
        }
        #endregion

        #region ---- sums and formula bar ----
        // Writes =SUM() of the unbroken run of numbers above the active cell, or left of it when there are none above.
        public void AutoSum()
        {
            if (editing || sheet == null) return;

            string? range = NumberRun(-1, 0) ?? NumberRun(0, -1);
            if (range == null) return;
            Write("Sum", new List<(int, int, string?)> { (activeRow, activeColumn, "=SUM(" + range + ")") });
        }

        // The run of numbers starting beside the active cell and walking one way, as A1:A4; null when that neighbour is not a number.
        private string? NumberRun(int rowStep, int columnStep)
        {
            int nearRow = activeRow + rowStep, nearColumn = activeColumn + columnStep;
            if (!IsNumber(nearRow, nearColumn)) return null;

            int farRow = nearRow, farColumn = nearColumn;
            while (IsNumber(farRow + rowStep, farColumn + columnStep))
            {
                farRow += rowStep;
                farColumn += columnStep;
            }
            return SheetDocument.Address(farRow, farColumn) + ":" + SheetDocument.Address(nearRow, nearColumn);
        }

        private bool IsNumber(int row, int column) =>
            row >= 0 && column >= 0 && SheetBook.calc.Value(sheet!.page, row, column).kind == SheetValueKind.Number;

        // Gives this sheet's grid the active control, then acts, so a tool acts on its own sheet.
        internal void On(Action action)
        {
            if (sheet != null && !editing) UIEngine.SetActiveControl(sheet);
            action();
        }

        // Runs onText on the formula box while it is typed in, else onCells on the grid.
        internal void OnText(Action onText, Action onCells)
        {
            if (formula.isEditing) onText();
            else On(onCells);
        }

        public void FocusFormula()
        {
            if (sheet != null && !editing) UIEngine.SetActiveControl(formula);
        }

        private void SyncFormula()
        {
            if (sheet == null || formula.isEditing) return;

            cellName.text = SheetDocument.Address(activeRow, activeColumn);
            formula.text = Layer.Get(activeRow, activeColumn) ?? string.Empty;
        }

        private void CommitFormula(string value)
        {
            if (sheet == null || editing) return;
            Write("Edit cell", new List<(int, int, string?)> { (activeRow, activeColumn, value) });
        }
        #endregion

        #region ---- formatting ----
        // Bolds the selection, or unbolds it when the active cell is bold.
        public void ToggleBold()
        {
            if (editing || sheet == null) return;
            bool on = !sheet.page.Format(activeRow, activeColumn).bold;
            Restyle("Bold", format => format with { bold = on });
        }

        // Has search find the selection's formulas by their results, or no longer when the active cell's is.
        public void ToggleFindable()
        {
            if (editing || sheet == null) return;
            bool on = !sheet.page.Format(activeRow, activeColumn).isFindable;
            Restyle("Find by result", format => format with { isFindable = on });
        }

        public void SetFill(string? hex) => Restyle("Fill", format => format with { fill = string.IsNullOrEmpty(hex) ? null : hex });

        public void SetNumberFormat(string? number) => Restyle("Number format", format => format with { number = number });

        // One undo step changing the format of every selected cell.
        private void Restyle(string label, Func<SheetFormat, SheetFormat> change)
        {
            if (editing || sheet == null) return;

            (int top, int left, int bottom, int right) = Range();
            List<(int, int, SheetFormat, SheetFormat)> changed = new List<(int, int, SheetFormat, SheetFormat)>();
            for (int r = sheet.page.NextShown(top); r <= bottom; r = sheet.page.NextShown(r + 1))
                for (int c = left; c <= right; c++)
                {
                    SheetFormat before = sheet.page.Format(r, c);
                    SheetFormat after = change(before);
                    if (before != after) changed.Add((r, c, before, after));
                }
            Reformat(label, changed);
        }

        // One undo step changing cells' formats, with the height of each row not sized by hand following its largest text.
        private void Reformat(string label, List<(int row, int column, SheetFormat before, SheetFormat after)> changed)
        {
            if (changed.Count == 0) return;

            SheetPage shown = sheet!.page;
            int first = int.MaxValue;
            int last = -1;
            for (int i = 0; i < changed.Count; i++)
            {
                if (changed[i].before.size == changed[i].after.size) continue;
                first = Math.Min(first, changed[i].row);
                last = Math.Max(last, changed[i].row);
            }

            using (undo.Begin(label))
            {
                int[] before = LargestSizes(shown, first, last);
                Record(label, new SheetFormatEdit(document, shown, changed));
                int[] after = LargestSizes(shown, first, last);
                for (int i = 0; i < before.Length; i++)
                {
                    float? height = shown.rowHeights.TryGetValue(first + i, out float own) ? own : null;
                    float? fitting = sheet.FittingHeight(after[i]);
                    if (height != sheet.FittingHeight(before[i]) || height == fitting) continue;
                    Record(label, new SheetBandEdit(document, shown, false, first + i, height, fitting));
                }
            }
        }

        // The largest text size set in each row from first to last, 0 for none; a merge over several rows counts for none of them.
        private static int[] LargestSizes(SheetPage page, int first, int last)
        {
            if (last < first) return Array.Empty<int>();

            int[] largest = new int[last - first + 1];
            foreach ((long key, SheetFormat format) in page.formats)
            {
                int row = SheetDocument.RowOf(key);
                if (row < first || row > last || format.size <= largest[row - first]) continue;
                if (page.MergeAt(row, SheetDocument.ColumnOf(key), out SheetRange merge) && merge.top != merge.bottom) continue;
                largest[row - first] = format.size;
            }
            return largest;
        }

        // The size a format's text is drawn at on the shown page.
        internal int SizeOf(in SheetFormat format) => sheet!.SizeOf(in format);

        public void SetFont(string asset) => Restyle("Font", format => format with { font = asset == "default" ? null : asset });

        public void SetTextSize(int px) => Restyle("Text size", format => format with { size = px });

        // Draws a line on those edges of the selection, or with None takes it off them, off the cells beside them too.
        public void SetBorders(SheetEdges edges, SheetLine line)
        {
            if (editing || sheet == null) return;

            SheetPage shown = sheet.page;
            SheetRange range = Range();
            range = range with { top = shown.NextShown(range.top), bottom = shown.PreviousShown(range.bottom) };
            bool isInside = (edges & SheetEdges.Inside) != 0;
            bool isTop = (edges & SheetEdges.Top) != 0;
            bool isRight = (edges & SheetEdges.Right) != 0;
            bool isBottom = (edges & SheetEdges.Bottom) != 0;
            bool isLeft = (edges & SheetEdges.Left) != 0;

            List<(int, int, SheetFormat, SheetFormat)> changed = new List<(int, int, SheetFormat, SheetFormat)>();
            void Put(int row, int column, SheetBorders borders)
            {
                SheetFormat before = shown.Format(row, column);
                if (before.borders != borders && !shown.IsHidden(row)) changed.Add((row, column, before, before with { borders = borders }));
            }

            for (int r = range.top; r <= range.bottom; r++)
                for (int c = range.left; c <= range.right; c++)
                {
                    SheetBorders own = shown.Format(r, c).borders;
                    Put(r, c, new SheetBorders(
                        (r == range.top ? isTop : isInside) ? line : own.top,
                        (c == range.right ? isRight : isInside) ? line : own.right,
                        (r == range.bottom ? isBottom : isInside) ? line : own.bottom,
                        (c == range.left ? isLeft : isInside) ? line : own.left));
                }
            for (int c = range.left; c <= range.right; c++)
            {
                if (isTop && range.top > 0) Put(range.top - 1, c, shown.Format(range.top - 1, c).borders with { bottom = SheetLine.None });
                if (isBottom) Put(range.bottom + 1, c, shown.Format(range.bottom + 1, c).borders with { top = SheetLine.None });
            }
            for (int r = range.top; r <= range.bottom; r++)
            {
                if (isLeft && range.left > 0) Put(r, range.left - 1, shown.Format(r, range.left - 1).borders with { right = SheetLine.None });
                if (isRight) Put(r, range.right + 1, shown.Format(r, range.right + 1).borders with { left = SheetLine.None });
            }
            Reformat("Borders", changed);
        }

        #region ---- merging ----
        // Makes the selection one cell holding its first value, asking first when there are others to lose.
        public void Merge()
        {
            if (editing || sheet == null || document.isCsv) return;

            SheetPage shown = sheet.page;
            SheetRange range = Range();
            if (range.IsCell || range == Active()) return;
            if (ShownIn(in range) <= range.bottom - range.top)
            {
                Notify("The filter hides rows in the selection. Clear the filter to merge these cells.");
                return;
            }
            if (!HasSeveralValues(shown, in range)) Merge(shown, range);
            else
                ConfirmWindow.Ask(UIEngine.WindowOf(this), "Merging keeps only the first value in the selection and deletes the others.", null,
                    ("Cancel", _ => { }),
                    ("Merge", _ =>
                    {
                        if (!destroyed && ReferenceEquals(sheet?.page, shown)) Merge(shown, range);
                    }));
        }

        private void Notify(string text) => ConfirmWindow.Ask(UIEngine.WindowOf(this), text, null, ("OK", _ => { }));

        // Whether a layer holds more than one value in a range.
        private static bool HasSeveralValues(SheetPage page, in SheetRange range)
        {
            foreach (SheetLayer layer in page.layers)
            {
                int count = 0;
                foreach (long key in layer.cells.Keys)
                    if (range.Contains(SheetDocument.RowOf(key), SheetDocument.ColumnOf(key)) && ++count > 1) return true;
            }
            return false;
        }

        private void Merge(SheetPage page, SheetRange range)
        {
            List<SheetRange> after = new List<SheetRange>(page.merges.Count + 1);
            foreach (SheetRange merge in page.merges)
                if (!merge.DoesIntersect(in range)) after.Add(merge);
            after.Add(range);

            long corner = SheetDocument.Key(range.top, range.left);
            using (undo.Begin("Merge cells"))
            {
                foreach (SheetLayer layer in page.layers)
                {
                    long first = long.MaxValue;
                    List<(int, int, string?, string?)> cells = new List<(int, int, string?, string?)>();
                    foreach ((long key, SheetCell cell) in layer.cells)
                    {
                        int row = SheetDocument.RowOf(key);
                        int column = SheetDocument.ColumnOf(key);
                        if (!range.Contains(row, column)) continue;
                        first = Math.Min(first, key);
                        if (key != corner) cells.Add((row, column, cell.raw, null));
                    }
                    if (cells.Count == 0) continue;
                    if (first != corner) cells.Add((range.top, range.left, null, layer.cells[first].raw));
                    Record("Merge cells", new SheetCellEdit(document, page, layer, cells));
                }
                Record("Merge cells", new SheetMergeEdit(document, page, page.merges.ToArray(), after.ToArray()));
            }
            Select(range.top, range.left, false);
        }

        // Splits every merge in the selection into its cells again.
        public void Split()
        {
            if (editing || sheet == null) return;

            SheetPage shown = sheet.page;
            SheetRange range = Range();
            List<SheetRange> after = new List<SheetRange>(shown.merges.Count);
            foreach (SheetRange merge in shown.merges)
                if (!merge.DoesIntersect(in range)) after.Add(merge);
            if (after.Count < shown.merges.Count) Record("Split cells", new SheetMergeEdit(document, shown, shown.merges.ToArray(), after.ToArray()));
        }

        // Whether writing a block from the active cell would reach into a merge; one value into a merge does not.
        private bool IsCutByMerge(int rows, int columns)
        {
            if (rows == 1 && columns == 1) return false;
            SheetRange block = new SheetRange(activeRow, activeColumn, activeRow + rows - 1, activeColumn + columns - 1);
            foreach (SheetRange merge in sheet!.page.merges)
                if (merge.DoesIntersect(in block)) return true;
            return false;
        }
        #endregion

        // A header drag that already wrote its size, recorded as one undo step.
        internal void ResizeBand(bool column, int index, float? before, float? after)
        {
            if (before == after) return;

            SheetBandEdit edit = new SheetBandEdit(document, sheet!.page, column, index, before, after);
            using (undo.Begin(column ? "Column width" : "Row height"))
            {
                edit.Redo();
                undo.Push(edit);
            }
        }

        // The width every selected column has, or the height every selected row has; null when they differ.
        internal float? BandSize(bool column)
        {
            if (sheet == null) return null;

            (int top, int left, int bottom, int right) = Range();
            int first = column ? left : sheet.page.NextShown(top);
            int last = column ? right : bottom;
            float size = column ? sheet.page.ColumnWidth(first) : sheet.page.RowHeight(first);
            for (int i = first + 1; i <= last; i++)
                if ((column || !sheet.page.IsHidden(i)) && (column ? sheet.page.ColumnWidth(i) : sheet.page.RowHeight(i)) != size) return null;

            return size;
        }

        // One undo step giving every selected column a width, or every selected row a height, in pixels at 100% zoom.
        internal void SetBandSize(bool column, float size)
        {
            if (editing || sheet == null) return;

            (int top, int left, int bottom, int right) = Range();
            int last = column ? right : bottom;
            float kept = MathF.Max(sheet.minBandSize, size);
            Dictionary<int, float> bands = column ? sheet.page.columnWidths : sheet.page.rowHeights;
            using (undo.Begin(column ? "Column width" : "Row height"))
                for (int i = column ? left : top; i <= last; i++)
                {
                    float? before = bands.TryGetValue(i, out float own) ? own : null;
                    if (before == kept || !column && sheet.page.IsHidden(i)) continue;

                    SheetBandEdit edit = new SheetBandEdit(document, sheet.page, column, i, before, kept);
                    edit.Redo();
                    undo.Push(edit);
                }
        }

        // Adds rows and columns past the far edges of a fixed page.
        public void Grow(int rows, int columns)
        {
            rows = Math.Max(0, rows);
            columns = Math.Max(0, columns);
            if (sheet == null || !document.fixedSize || rows + columns == 0) return;
            if (editing) sheet.field.Commit();

            SheetPage shown = sheet.page;
            Record("Grow page", new SheetSizeEdit(document, shown, (shown.rows, shown.columns), (shown.rows + rows, shown.columns + columns)));
        }

        // Inserts as many empty rows (or columns) as the selection spans, before it.
        public void Insert(bool column)
        {
            if (sheet == null) return;
            if (editing) sheet.field.Commit();

            SheetRange range = Range();
            int at = column ? range.left : range.top;
            int count = column ? range.right - range.left + 1 : Math.Max(1, ShownIn(in range));
            Record(column ? "Insert columns" : "Insert rows", new SheetInsertEdit(document, sheet.page, column, at, count));
        }

        // Deletes the shown rows (or the columns) the selection spans, here and in every formula and note reading them, as one
        // undo step.
        public void Delete(bool column)
        {
            if (sheet == null) return;
            if (editing) sheet.field.Commit();

            (int top, int left, int bottom, int right) = Range();
            SheetPage shown = sheet.page;
            string label = column ? "Delete columns" : "Delete rows";
            int conditions = shown.filter?.conditionCount ?? 0;

            List<SheetRows> runs = new List<SheetRows>(4);
            if (column) runs.Add(new SheetRows(left, right));
            else
                for (int r = shown.NextShown(top); r <= bottom; r = shown.NextShown(r + 1)) SheetHiddenRows.Append(runs, r, r);
            if (runs.Count == 0) return;

            SheetCut cut = new SheetCut(runs);
            using (undo.Begin(label))
            {
                Record(label, new SheetDeleteEdit(document, shown, column, cut));
                if (SheetBook.DeletedElsewhere(document, shown, column, cut, label) is LinkedEdit others) undo.Push(others);
                if (column && shown.filter != null && shown.filter.conditionCount < conditions) SetFilter(label, shown.filter.Applied(shown));
            }
            Select(column ? activeRow : shown.NextShown(top), column ? left : activeColumn, false);
        }

        // Copies the selection's first row over the ones under it, or its first column over the ones right of it: formulas with
        // their parts not behind a $ moved along, and formats. Nothing when a merge is selected.
        public void Fill(bool right)
        {
            if (editing || sheet == null) return;

            SheetRange range = Range();
            foreach (SheetRange merge in sheet.page.merges)
                if (merge.DoesIntersect(in range)) return;

            (int top, int left, int bottom, int last) = range;
            SheetPage shown = sheet.page;
            top = shown.NextShown(top);
            int count = (bottom - top + 1) * (last - left + 1);
            if (count <= 0) return;
            List<(int, int, string?)> cells = new List<(int, int, string?)>(count);
            List<(int, int, SheetFormat, SheetFormat)> formats = new List<(int, int, SheetFormat, SheetFormat)>();
            for (int r = right ? top : shown.NextShown(top + 1); r <= bottom; r = shown.NextShown(r + 1))
                for (int c = right ? left + 1 : left; c <= last; c++)
                {
                    int fromRow = right ? r : top;
                    int fromColumn = right ? left : c;
                    string? raw = Layer.Get(fromRow, fromColumn);
                    cells.Add((r, c, SheetFormula.IsFormula(raw) ? SheetFormula.MoveRelative(raw!, r - fromRow, c - fromColumn) : raw));

                    SheetFormat before = sheet.page.Format(r, c);
                    SheetFormat after = sheet.page.Format(fromRow, fromColumn);
                    if (before != after) formats.Add((r, c, before, after));
                }

            string label = right ? "Fill right" : "Fill down";
            using (undo.Begin(label))
            {
                Write(label, cells);
                Reformat(label, formats);
            }
        }
        #endregion

        #region ---- freezing ----
        // Keeps the rows above the active cell, the columns left of it, or both in view; neither unfreezes.
        public void Freeze(bool rows, bool columns)
        {
            if (editing || sheet == null) return;

            SheetPage shown = sheet.page;
            SheetRange cell = Active();
            (int rows, int columns) after = (rows ? cell.top : 0, columns ? cell.left : 0);
            bool isNothing = after == (0, 0) && (rows || columns);
            if (!isNothing && after != (shown.frozenRows, shown.frozenColumns))
                Record(after == (0, 0) ? "Unfreeze" : "Freeze", new SheetFreezeEdit(document, shown, after));
        }
        #endregion

        #region ---- printing ----
        private static readonly SheetPrint defaultPrint = new SheetPrint();

        // The shown page's print settings; never written through.
        public SheetPrint printing => sheet != null ? PrintOf(sheet.page) : defaultPrint;

        internal static SheetPrint PrintOf(SheetPage page) => page.print ?? defaultPrint;

        // Changes a copy of the shown page's print settings. A CSV has nowhere to keep any.
        public void SetPrint(Action<SheetPrint> change)
        {
            if (sheet != null) SetPrint(sheet.page, change);
        }

        // Changes a copy of any page's.
        internal void SetPrint(SheetPage page, Action<SheetPrint> change)
        {
            if (editing || document.isCsv || !document.pages.Contains(page)) return;

            SheetPrint before = PrintOf(page);
            SheetPrint after = before.Clone();
            change(after);
            if (!XNode.DeepEquals(SheetXml.WritePrint(before), SheetXml.WritePrint(after)))
                Record("Print settings", new SheetPrintEdit(document, page, after));
        }

        // Prints the selection alone, or everything.
        public void SetPrintArea(bool isSelection) => SetPrint(print => print.area = isSelection ? Range() : null);

        // Prints the selection's rows, or its columns, again on every sheet of paper after their own.
        public void Repeat(bool columns)
        {
            SheetRange range = Range();
            SetPrint(print =>
            {
                if (columns) print.repeatColumns = new SheetRows(range.left, range.right);
                else print.repeatRows = new SheetRows(range.top, range.bottom);
            });
        }

        public void RepeatNothing() => SetPrint(print => print.repeatRows = print.repeatColumns = null);

        // What every sheet of paper of the document draws.
        public RecordedPage[] PaperPages() => PaperPages(out _);

        // The same, with the page each is of.
        internal RecordedPage[] PaperPages(out SheetPage[] owners)
        {
            if (editing) sheet!.field.Commit();
            return SheetPaper.Pages(this, out owners);
        }
        #endregion

        #region ---- sorting ----
        // the block whose first row the user said is or is not a header
        private (SheetPage? page, int row, int column) headerOf;
        private bool hasPickedHeader;

        // Sorts the selected rows, or the block round a cell, by the active cell's column.
        public void Sort(bool isDescending)
        {
            if (editing || sheet == null) return;

            SheetRange range = SortRange(out bool hasHeader);
            if (hasHeader) range = range with { top = range.top + 1 };
            Sort(range, activeColumn, isDescending);
        }

        // Sorts the filter's rows by one of its columns.
        internal void SortFiltered(int column, bool isDescending)
        {
            if (editing || sheet?.page.filter is not SheetFilter filter) return;
            Sort(filter.Grown(sheet.page) with { top = filter.range.top + 1 }, column, isDescending);
        }

        // Whether a sort would leave the first row in place, and whether the user may say so; a filter's header always stays.
        public bool SortHasHeader(out bool canPick)
        {
            canPick = false;
            if (sheet == null) return false;
            SheetRange range = SortRange(out bool hasHeader);
            canPick = sheet.page.filter is not SheetFilter filter || !filter.range.DoesIntersect(in range);
            return hasHeader;
        }

        public void PickSortHeader(bool hasHeader)
        {
            if (sheet == null) return;
            SheetRange range = SortRange(out _);
            headerOf = (sheet.page, range.top, range.left);
            hasPickedHeader = hasHeader;
        }

        // The rows a sort works on, a header among them when there is one.
        private SheetRange SortRange(out bool hasHeader)
        {
            SheetPage shown = sheet!.page;
            SheetRange range = Range();
            bool isCell = range == Active();
            hasHeader = false;
            if (shown.filter is SheetFilter filter && filter.range.DoesIntersect(in range))
            {
                hasHeader = isCell || range.top <= filter.range.top;
                return isCell ? filter.Grown(shown) : hasHeader ? range with { top = filter.range.top } : range;
            }

            if (isCell) range = SheetSort.Block(shown, activeRow, activeColumn);
            hasHeader = headerOf == (shown, range.top, range.left) ? hasPickedHeader : SheetSort.HasHeader(shown, in range);
            return range;
        }

        // One undo step putting whole rows of a range in a column's order on every layer, then filtering them again.
        private void Sort(SheetRange range, int column, bool isDescending)
        {
            SheetPage shown = sheet!.page;
            if (range.bottom <= range.top || column < range.left || column > range.right) return;
            foreach (SheetRange merge in shown.merges)
                if (merge.DoesIntersect(in range))
                {
                    Notify("Rows with merged cells cannot be sorted. Split the merged cells first.");
                    return;
                }

            int[] order = SheetSort.Order(shown, in range, column, isDescending);
            string label = isDescending ? "Sort Z to A" : "Sort A to Z";
            using (undo.Begin(label))
            {
                List<(int, int, SheetFormat, SheetFormat)> formats = SheetSort.FormatMoves(shown, in range, order);
                foreach (SheetLayer layer in shown.layers)
                {
                    List<(int, int, string?, string?)> cells = SheetSort.Moves(layer, in range, order);
                    if (cells.Count > 0) Record(label, new SheetCellEdit(document, shown, layer, cells));
                }
                Reformat(label, formats);
                if (shown.filter != null && shown.filter.conditionCount > 0) SetFilter(label, shown.filter.Applied(shown));
            }
        }
        #endregion

        #region ---- filtering ----
        // Puts a filter on the selected cells, or the block round a cell, their first row its header; takes it off when there is one.
        public void ToggleFilter()
        {
            if (editing || sheet == null) return;
            if (sheet.page.filter != null) SetFilter("Remove filter", null);
            else if (NewFilter() is SheetFilter filter) SetFilter("Filter", filter);
        }

        private SheetFilter? NewFilter()
        {
            SheetRange range = Range();
            if (range == Active()) range = SheetSort.Block(sheet!.page, activeRow, activeColumn);
            return range.bottom > range.top ? new SheetFilter(range) : null;
        }

        // Keeps the rows that show what the active cell does in its column, in a new filter when it is in none.
        public void FilterByCell()
        {
            if (editing || sheet == null) return;

            SheetPage shown = sheet.page;
            SheetFilter? filter = shown.filter != null && shown.filter.range.Contains(activeRow, activeColumn) ? shown.filter : NewFilter();
            if (filter == null || !filter.range.Contains(activeRow, activeColumn) || filter.range.top == activeRow) return;

            string text = SheetFilter.TextOf(shown, activeRow, activeColumn, out _);
            SheetCondition condition = new SheetCondition(SheetTest.None, shown: new[] { text });
            SetFilter("Filter by this cell", filter.With(activeColumn, condition).Applied(shown));
        }

        // Sets what a filtered column keeps, null for everything.
        public void SetCondition(int column, SheetCondition? condition)
        {
            if (editing || sheet?.page.filter is not SheetFilter filter || column < filter.range.left || column > filter.range.right) return;
            SetFilter("Filter", filter.With(column, condition).Applied(sheet.page));
        }

        // Shows every row again, the filter's buttons left on.
        public void ClearFilter()
        {
            if (editing || sheet?.page.filter is not SheetFilter filter || filter.conditionCount == 0) return;
            SetFilter("Clear filter", new SheetFilter(filter.range));
        }

        // Filters the rows as they are now.
        public void ApplyFilter()
        {
            if (editing || sheet?.page.filter is not SheetFilter filter) return;
            SetFilter("Filter again", filter.Applied(sheet.page));
        }

        // One undo step; an active cell it hides gives way to the next shown one.
        private void SetFilter(string label, SheetFilter? filter)
        {
            SheetPage shown = sheet!.page;
            Record(label, new SheetFilterEdit(document, shown, filter));
            if (shown.IsHidden(activeRow) || shown.IsHidden(anchorRow)) Select(shown.NextShown(activeRow), activeColumn, false);
        }
        #endregion

        #region ---- clipboard ----
        // The selection's shown rows, tab-separated; a merge alone is one cell.
        public bool Copy()
        {
            if (editing || sheet == null) return false;

            SheetRange range = Range();
            if (range == Active()) range = new SheetRange(activeRow, activeColumn, activeRow, activeColumn);
            (int top, int left, int bottom, int right) = range;
            StringBuilder text = new StringBuilder();
            int[] rows = ShownRows(top, ShownIn(in range));
            for (int i = 0; i < rows.Length; i++)
            {
                if (i > 0) text.Append("\r\n");
                for (int c = left; c <= right; c++)
                {
                    if (c > left) text.Append('\t');
                    text.Append(SheetBook.calc.Value(sheet.page, rows[i], c).Display());
                }
            }

            copiedText = text.ToString();
            copiedRows = rows;
            copiedFrom = (document, path, sheet.page, top, left, bottom, right);
            ClipboardText.Set(copiedText);
            return true;
        }

        public bool Cut()
        {
            if (!Copy()) return false;
            copiedText = null;
            Clear("Cut");
            return true;
        }

        // Formulas reading the copied cells, from the active cell; a plain paste when the clipboard holds something else.
        public bool PasteLink()
        {
            if (editing || sheet == null) return false;

            string? text = ClipboardText.Get();
            if (string.IsNullOrEmpty(text)) return false;
            if (copiedText == null || text != copiedText) return Paste(text);

            (SheetDocument source, string? sourcePath, SheetPage page, _, int left, _, int right) = copiedFrom;
            if (!ReferenceEquals(source, document) && document.isCsv) return Paste(text);
            if (copiedRows.Length == 0) return true;
            int[] rows = ShownRows(activeRow, copiedRows.Length);
            if (IsCutByMerge(rows[^1] - activeRow + 1, right - left + 1)) return true;
            string prefix = ReferenceEquals(page, sheet.page) ? ""
                : ReferenceEquals(source, document) ? SheetFormula.Prefix(null, page.name) + "!"
                : SheetFormula.Prefix(sourcePath != null ? SheetBook.FilePart(path, sourcePath) : source.name ?? "", page.name) + "!";

            List<(int, int, string?)> cells = new List<(int, int, string?)>();
            for (int i = 0; i < rows.Length; i++)
                for (int c = left; c <= right; c++)
                    cells.Add((rows[i], activeColumn + c - left, "=" + prefix + SheetDocument.Address(copiedRows[i], c)));

            int row = activeRow;
            int column = activeColumn;
            Write("Paste link", cells);
            anchorRow = row;
            anchorColumn = column;
            Select(rows[^1], column + right - left, true);
            return true;
        }

        // A note link to the last copied cells while the clipboard still holds them; null otherwise.
        internal static string? CopiedReference(string clipboardText, string? home)
        {
            if (copiedText == null || clipboardText != copiedText || copiedFrom.path == null) return null;
            (_, string path, SheetPage page, int top, int left, int bottom, int right) = copiedFrom;
            return (SheetBook.filePrefix?.Invoke(home, path) ?? "") + SheetLinks.Reference(path, page.name, top, left, bottom, right);
        }

        // Tab-separated rows from the active cell, selected after.
        public bool Paste(string text)
        {
            if (editing || sheet == null) return false;

            string[] rows = text.Replace("\r\n", "\n").Split('\n');
            int count = rows.Length > 1 && rows[^1].Length == 0 ? rows.Length - 1 : rows.Length;

            List<(int, int, string?)> cells = new List<(int, int, string?)>();
            int width = 1;
            int[] into = ShownRows(activeRow, count);
            for (int r = 0; r < count; r++)
            {
                string[] values = rows[r].Split('\t');
                width = Math.Max(width, values.Length);
                for (int c = 0; c < values.Length; c++)
                    cells.Add((into[r], activeColumn + c, values[c]));
            }
            int last = into[^1];
            if (IsCutByMerge(last - activeRow + 1, width)) return true;

            int row = activeRow;
            int column = activeColumn;
            using (undo.Begin("Paste"))
            {
                SheetPage shown = sheet.page;
                if (document.fixedSize && (last >= shown.rows || column + width > shown.columns))
                    Record("Paste", new SheetSizeEdit(document, shown, (shown.rows, shown.columns),
                        (Math.Max(shown.rows, last + 1),Math.Max(shown.columns, column + width))));
                Write("Paste", cells);
            }
            anchorRow = row;
            anchorColumn = column;
            Select(last, column + width - 1, true);
            return true;
        }

        public bool PasteImage(Image image) => false;
        #endregion

        #region ---- search ----
        IFindable? IFileEditor.findable => sheet != null && !bare ? this : null;

        // goes up with every change to a cell here or to one a formula here may read
        private int version;

        int IFindable.version => version;

        bool IFindable.canReplace => true;

        // the sheet's text as search reads it, and the version it is of
        private FindPiece[] pieces = Array.Empty<FindPiece>();
        private int piecesVersion = -1;

        // what search found, and the cells of the shown page it is in
        private FindResult? found;
        private int foundPicked;
        private readonly HashSet<long> foundCells = new HashSet<long>();
        private long pickedCell = -1;

        FindPiece[] IFindable.Pieces()
        {
            if (piecesVersion == version) return pieces;

            piecesVersion = version;
            return pieces = DocumentPieces.Of(document, true, true);
        }

        string IFindable.WhereOf(in FindPiece piece) =>
            piece.part == FindPart.Name ? "" : SheetDocument.Address(SheetDocument.RowOf(piece.place), SheetDocument.ColumnOf(piece.place));

        void IFindable.Mark(FindResult? result, int picked)
        {
            found = result;
            foundPicked = picked;
            GatherFound();
            sheet?.InvalidateArrange();
        }

        // The found cells of the shown page.
        private void GatherFound()
        {
            foundCells.Clear();
            pickedCell = -1;
            if (found == null || sheet == null) return;

            ReadOnlySpan<FindHit> hits = found.hits;
            for (int i = 0; i < hits.Length; i++)
            {
                ref readonly FindPiece piece = ref found.pieces[hits[i].piece];
                if (piece.part == FindPart.Name || !ReferenceEquals(piece.holder, sheet.page)) continue;

                foundCells.Add(piece.place);
                if (i == foundPicked) pickedCell = piece.place;
            }
        }

        internal bool IsFound(int row, int column, out bool isPicked)
        {
            long key = SheetDocument.Key(row, column);
            isPicked = key == pickedCell;
            return foundCells.Count > 0 && foundCells.Contains(key);
        }

        void IFindable.Show(FindResult result, int hit)
        {
            FindPiece piece = result.pieces[result.hits[hit].piece];
            if (editing) sheet!.field.Commit();
            ShowPage(document.pages.IndexOf((SheetPage)piece.holder));
            if (piece.part != FindPart.Name) Select(SheetDocument.RowOf(piece.place), SheetDocument.ColumnOf(piece.place), false);
        }

        void IFindable.Replace(FindResult result, ReadOnlySpan<int> hits, string replacement)
        {
            if (editing) sheet!.field.Commit();
            using (undo.Begin("Replace")) DocumentPieces.Replace(document, undo, result, hits, replacement);
        }

        void IFindable.TakeFocus()
        {
            if (sheet != null) UIEngine.SetActiveControl(sheet);
        }
        #endregion

        #region ---- view ----
        // Active cell and anchor in the caret/anchor fields, scroll in ScrollX and TopDelta, page in TopBlock.
        public SessionTab ViewState()
        {
            if (pendingView != null) return pendingView;

            Vector2 scroll = scroller.GetScrollOffset();
            return new SessionTab
            {
                topBlock = pageIndex,
                caretBlock = activeRow,
                caretOffset = activeColumn,
                anchorBlock = anchorRow,
                anchorOffset = anchorColumn,
                scrollX = scroll.X,
                topDelta = scroll.Y
            };
        }

        public void RestoreView(SessionTab view)
        {
            if (sheet != null && view.topBlock > 0 && view.topBlock < document.pages.Count) Build(view.topBlock);
            if (view.caretBlock >= 0)
            {
                anchorRow = Math.Max(0, view.anchorBlock);
                anchorColumn = Math.Max(0, view.anchorOffset);
                activeRow = view.caretBlock;
                activeColumn = Math.Max(0, view.caretOffset);
            }

            pendingView = view;
            sheet?.InvalidateLayout();
            scroller.InvalidateArrange();
        }

        // The grid's viewport; applies a restored view or scrolls the active cell into view.
        [A_XSDType("SheetScroll", "UI")]
        public sealed class Scroller : ScrollableControl
        {
            internal SheetEditorControl editor = null!;

            protected override void ArrangeCore(LayoutRect finalRect)
            {
                base.ArrangeCore(finalRect);
                SheetControl? sheet = editor.sheet;
                if (sheet == null) return;

                Vector2 before = GetScrollOffset();
                if (editor.pendingView != null)
                {
                    SessionTab view = editor.pendingView;
                    editor.pendingView = null;
                    editor.scrollToActivePending = false;
                    SetScrollOffset(new Vector2(view.scrollX, view.topDelta));
                }
                else if (editor.scrollToActivePending)
                {
                    editor.scrollToActivePending = false;
                    LayoutRect cell = sheet.CellRect(editor.activeRow, editor.activeColumn);
                    Vector2 inset = sheet.InsetOf(editor.activeRow, editor.activeColumn);
                    ScrollIntoView(new LayoutRect(cell.x - inset.X, cell.y - inset.Y, cell.width + inset.X, cell.height + inset.Y));
                }

                if (GetScrollOffset() != before) base.ArrangeCore(finalRect);
                else SetFlag(ArrangeFlags.ArrangeDirty, false);
            }
        }
        #endregion
    }
}
