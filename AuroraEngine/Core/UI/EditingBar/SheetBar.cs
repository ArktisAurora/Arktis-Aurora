using ArctisAurora.Core.Filing;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.Core.UI.Text;
using System.Globalization;

namespace ArctisAurora.Core.UI.EditingBar
{
    // The bar over a sheet.
    internal sealed class SheetBar : BarFunctions
    {
        private static readonly (string, string)[] csvFilters = { ("CSV", "*.csv") };

        private readonly SheetEditorControl editor;

        // the sheet and its active cell, read once a tick
        private bool hasSheet;
        private bool canStyle;
        private SheetFormat format;

        // its font's and size's captions, and what they were made from
        private string fontAsset = string.Empty;
        private string fontText = string.Empty;
        private int size;
        private string sizeText = string.Empty;

        // its page's paper, and the caption made from it
        private PageLayout? paper;
        private string paperText = string.Empty;

        // what turns a CSV into a sheet in this bar's app
        private Action? convertCsv;

        public SheetBar(SheetEditorControl editor) => this.editor = editor;

        internal override void Refresh(EditingBarControl bar)
        {
            convertCsv = bar.convertCsv;
            hasSheet = editor.document != null;
            canStyle = hasSheet && !editor.editing;
            format = canStyle ? editor.page.Format(editor.activeRow, editor.activeColumn) : default;
            if (!canStyle) return;

            string font = format.font ?? "default";
            if (fontAsset != font)
            {
                fontAsset = font;
                fontText = FontLibrary.FamilyOf(font);
            }
            int px = editor.SizeOf(in format);
            if (size != px)
            {
                size = px;
                sizeText = px.ToString(CultureInfo.InvariantCulture);
            }
            if (!ReferenceEquals(paper, editor.printing.paper))
            {
                paper = editor.printing.paper;
                paperText = BarMenus.PaperCaption(paper);
            }
        }

        internal override SlotState StateOf(BarSlot slot)
        {
            switch (slot)
            {
                case BarSlot.Undo or BarSlot.Redo: return Use(canStyle, SlotUse.One);
                case BarSlot.Cut or BarSlot.Copy: return Use(hasSheet, SlotUse.One);
                case BarSlot.Paste: return Use(hasSheet, canStyle ? SlotUse.Many : SlotUse.One);

                case BarSlot.Font: return canStyle ? new SlotState(SlotUse.Many, false, fontText) : default;
                case BarSlot.TextSize: return canStyle ? new SlotState(SlotUse.Many, false, sizeText) : default;
                case BarSlot.Borders: return Use(canStyle, SlotUse.Many);
                case BarSlot.MergeCells: return canStyle && !editor.document!.isCsv ? new SlotState(SlotUse.Many, !editor.Active().IsCell) : default;
                case BarSlot.Bold: return canStyle ? new SlotState(SlotUse.One, format.bold) : default;
                case BarSlot.Highlight: return canStyle ? new SlotState(SlotUse.Many, format.fill != null, null, BarMenus.lastHighlight) : default;
                case BarSlot.NumberFormat: return canStyle ? new SlotState(SlotUse.Many, false, BarMenus.NumberCaption(format.number)) : default;

                case BarSlot.RowAbove or BarSlot.ColumnLeft or BarSlot.ClearCells or BarSlot.Sum or BarSlot.Function: return Use(canStyle, SlotUse.One);
                case BarSlot.SheetPage: return Use(hasSheet && !editor.document!.isCsv, SlotUse.One);
                case BarSlot.Layer: return Use(hasSheet, SlotUse.Many);
                case BarSlot.TableSize or BarSlot.DeleteCells or BarSlot.FillCells: return Use(canStyle, SlotUse.Many);
                case BarSlot.Sort: return Use(canStyle, SlotUse.Many);
                case BarSlot.Filter: return canStyle ? new SlotState(SlotUse.Many, editor.page.filter != null) : default;
                case BarSlot.Freeze: return canStyle ? new SlotState(SlotUse.Many, editor.page.frozenRows + editor.page.frozenColumns > 0) : default;
                case BarSlot.FindByResult: return canStyle ? new SlotState(SlotUse.One, format.isFindable) : default;
                case BarSlot.Csv: return Use(hasSheet, editor.document?.isCsv == true && convertCsv == null ? SlotUse.One : SlotUse.Many);

                case BarSlot.Paper: return CanSetPrint ? new SlotState(SlotUse.Many, false, paperText) : default;
                case BarSlot.Portrait: return CanSetPrint ? new SlotState(SlotUse.One, !editor.printing.paper.landscape) : default;
                case BarSlot.Landscape: return CanSetPrint ? new SlotState(SlotUse.One, editor.printing.paper.landscape) : default;
                case BarSlot.Margins: return Use(CanSetPrint, SlotUse.Many);
                case BarSlot.PrintArea: return CanSetPrint ? new SlotState(SlotUse.Many, editor.printing.area != null) : default;
                case BarSlot.RepeatRows:
                    return CanSetPrint ? new SlotState(SlotUse.Many, editor.printing.repeatRows != null || editor.printing.repeatColumns != null) : default;
                case BarSlot.Fit: return CanSetPrint ? new SlotState(SlotUse.Many, editor.printing.IsFitted || editor.printing.scale != 100) : default;
                case BarSlot.Print: return Use(hasSheet, SlotUse.Many);

                default: return default;
            }
        }

        // A CSV has nowhere to keep print settings.
        private bool CanSetPrint => canStyle && !editor.document!.isCsv;

        private void SetPaper(PageLayout page) => editor.SetPrint(print => print.paper = page);

        private void Turn(bool isLandscape) =>
            editor.On(() => BarMenus.EditPage(editor.printing.paper, SetPaper, page => page.landscape = isLandscape));

        private static SlotState Use(bool can, SlotUse use) => can ? new SlotState(use) : default;

        internal override void Run(BarSlot slot)
        {
            switch (slot)
            {
                case BarSlot.Undo: editor.OnText(TextInputActions.Undo, editor.Undo); break;
                case BarSlot.Redo: editor.OnText(TextInputActions.Redo, editor.Redo); break;
                case BarSlot.Cut: editor.OnText(TextInputActions.Cut, TextInputActions.Cut); break;
                case BarSlot.Copy: editor.OnText(TextInputActions.Copy, TextInputActions.Copy); break;
                case BarSlot.Paste: editor.OnText(TextInputActions.Paste, SheetActions.PasteLink); break;

                case BarSlot.Bold: editor.On(editor.ToggleBold); break;
                case BarSlot.Highlight: editor.On(() => editor.SetFill(BarMenus.lastHighlight)); break;

                case BarSlot.RowAbove: editor.On(() => editor.Insert(false)); break;
                case BarSlot.ColumnLeft: editor.On(() => editor.Insert(true)); break;
                case BarSlot.MergeCells: editor.On(editor.Merge); break;
                case BarSlot.ClearCells: editor.On(editor.Clear); break;
                case BarSlot.Sum: editor.On(editor.AutoSum); break;
                case BarSlot.Function: editor.FocusFormula(); break;

                case BarSlot.SheetPage: editor.On(editor.AddPage); break;
                case BarSlot.Filter: editor.On(editor.ToggleFilter); break;
                case BarSlot.FindByResult: editor.On(editor.ToggleFindable); break;
                case BarSlot.Csv: ExportCsv(); break;
                case BarSlot.Portrait: Turn(false); break;
                case BarSlot.Landscape: Turn(true); break;
            }
        }

        internal override void TakeFocus()
        {
            if (!editor.destroyed) editor.On(static () => { });
        }

        internal override List<ContextMenuEntry> Menu(BarSlot slot)
        {
            switch (slot)
            {
                case BarSlot.Paste:
                    return new List<ContextMenuEntry>
                    {
                        new ContextMenuButton("Reference to each cell", () => editor.OnText(TextInputActions.Paste, SheetActions.PasteLink)),
                        new ContextMenuButton("Values only", () => editor.OnText(TextInputActions.Paste, TextInputActions.Paste))
                    };
                case BarSlot.Font: return BarMenus.FontEntries(editor);
                case BarSlot.TextSize: return BarMenus.TextSizeEntries(editor, sizeText);
                case BarSlot.Borders: return BarMenus.BorderEntries(editor);
                case BarSlot.MergeCells:
                    return new List<ContextMenuEntry>(2)
                    {
                        new ContextMenuButton("Merge", () => editor.On(editor.Merge)),
                        new ContextMenuButton("Split again", () => editor.On(editor.Split))
                    };
                case BarSlot.Highlight: return BarMenus.FillEntries(editor);
                case BarSlot.NumberFormat: return BarMenus.NumberEntries(editor);
                case BarSlot.TableSize: return BarMenus.BandSizeEntries(editor);
                case BarSlot.DeleteCells:
                    return new List<ContextMenuEntry>(2)
                    {
                        new ContextMenuButton("Rows", () => editor.On(() => editor.Delete(false))),
                        new ContextMenuButton("Columns", () => editor.On(() => editor.Delete(true)))
                    };
                case BarSlot.FillCells:
                    return new List<ContextMenuEntry>(2)
                    {
                        new ContextMenuButton("Down", () => editor.On(() => editor.Fill(false))),
                        new ContextMenuButton("Right", () => editor.On(() => editor.Fill(true)))
                    };
                case BarSlot.Sort:
                    List<ContextMenuEntry> sorts = new List<ContextMenuEntry>(4)
                    {
                        new ContextMenuButton("A to Z", () => editor.On(() => editor.Sort(false))),
                        new ContextMenuButton("Z to A", () => editor.On(() => editor.Sort(true)))
                    };
                    editor.SortHasHeader(out bool canPick);
                    if (!canPick) return sorts;
                    sorts.Add(new ContextMenuLine());
                    sorts.Add(new ContextMenuCheck("First row is a header", () => editor.SortHasHeader(out _), editor.PickSortHeader));
                    return sorts;
                case BarSlot.Filter:
                    return new List<ContextMenuEntry>(3)
                    {
                        new ContextMenuButton("By this cell", () => editor.On(editor.FilterByCell)),
                        new ContextMenuButton("Clear", () => editor.On(editor.ClearFilter)),
                        new ContextMenuButton("Apply again", () => editor.On(editor.ApplyFilter))
                    };
                case BarSlot.Freeze:
                    return new List<ContextMenuEntry>(4)
                    {
                        new ContextMenuButton("Rows above", () => editor.On(() => editor.Freeze(true, false))),
                        new ContextMenuButton("Columns to the left", () => editor.On(() => editor.Freeze(false, true))),
                        new ContextMenuButton("Both", () => editor.On(() => editor.Freeze(true, true))),
                        new ContextMenuButton("Unfreeze", () => editor.On(() => editor.Freeze(false, false)))
                    };
                case BarSlot.Layer: return new List<ContextMenuEntry>(1) { new ContextMenuContent(new SheetLayersControl(editor)) };
                case BarSlot.Csv:
                    List<ContextMenuEntry> entries = new List<ContextMenuEntry>(2);
                    if (editor.document?.isCsv != true) entries.Add(new ContextMenuButton("Import CSV...", ImportCsv));
                    entries.Add(new ContextMenuButton("Export page as CSV", ExportCsv));
                    if (editor.document?.isCsv == true && convertCsv != null) entries.Add(new ContextMenuButton("Convert CSV to sheet", convertCsv));
                    return entries;
                case BarSlot.Paper: return BarMenus.PaperEntries(() => editor.printing.paper, SetPaper);
                case BarSlot.Margins: return BarMenus.MarginEntries(() => editor.printing.paper, SetPaper);
                case BarSlot.PrintArea: return BarMenus.PrintAreaEntries(editor);
                case BarSlot.RepeatRows: return BarMenus.RepeatEntries(editor);
                case BarSlot.Fit: return BarMenus.FitEntries(editor);
                case BarSlot.Print: return BarMenus.PrintEntries(editor);
                default: return base.Menu(slot);
            }
        }

        private void ExportCsv() => editor.On(() => editor.ExportPage(editor.pageIndex));

        private void ImportCsv()
        {
            string start = editor.path != null ? Path.GetDirectoryName(editor.path)! : string.Empty;
            FilePicker.Pick(UIEngine.WindowOf(editor), start, csvFilters, picked =>
            {
                if (picked != null && !editor.destroyed) editor.On(() => editor.ImportPage(picked));
            });
        }
    }
}
