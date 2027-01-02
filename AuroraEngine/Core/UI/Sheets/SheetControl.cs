using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using Silk.NET.GLFW;
using System.Globalization;
using System.Numerics;

namespace ArctisAurora.Core.UI.Sheets
{
    // One page of a sheet as a grid; only the cells in the viewport have controls.
    [A_XSDType("SheetGrid", "UI")]
    public class SheetControl : ContainerControl
    {
        #region ---- written sizes ----
        // the headers and a fixed sheet's + edges, at 100% content zoom
        [A_XSDElementProperty("HeaderWidth", "UI", "Width of the column of row numbers in pixels.")]
        public float headerWidth;
        [A_XSDElementProperty("HeaderHeight", "UI", "Height of the row of column letters in pixels.")]
        public float headerHeight;
        [A_XSDElementProperty("GrowWidth", "UI", "Width of the edges a fixed sheet grows by in pixels.")]
        public float growWidth;
        [A_XSDElementProperty("GrowGap", "UI", "Space round the edges a fixed sheet grows by in pixels.")]
        public float growGap;
        [A_XSDElementProperty("MinBandSize", "UI", "Smallest a column or row can be dragged, in pixels.")]
        public float minBandSize;
        [A_XSDElementProperty("TextSize", "UI", "Size of the text of a cell given none of its own, in pixels.")]
        public int textSize;

        // the same at every content zoom
        [A_XSDElementProperty("LineWidth", "UI", "Width of the grid's lines in pixels.")]
        public float lineWidth;
        [A_XSDElementProperty("BorderWidth", "UI", "Width of a thin border in pixels.")]
        public float borderWidth;
        [A_XSDElementProperty("ThickBorderWidth", "UI", "Width of a thick border in pixels.")]
        public float thickBorderWidth;
        [A_XSDElementProperty("OutlineWidth", "UI", "Width of the outline round the active cell in pixels.")]
        public float outlineWidth;
        [A_XSDElementProperty("GripSize", "UI", "How far from a header's edge a press still resizes it, in pixels.")]
        public float gripSize;

        // how far an unfixed page reaches past its used cells
        [A_XSDElementProperty("SpareRows", "UI", "Empty rows shown under the last used one.")]
        public int spareRows;
        [A_XSDElementProperty("SpareColumns", "UI", "Empty columns shown right of the last used one.")]
        public int spareColumns;
        #endregion

        private static readonly Vector2 unbounded = new Vector2(float.MaxValue, float.MaxValue);

        private readonly SheetEditorControl editor;
        public readonly SheetPage page;

        // what it draws, in Sheet.ui.axml
        private readonly SheetPaneControl body;
        private readonly SheetPaneControl topPane;
        private readonly SheetPaneControl leftPane;
        private readonly SheetPaneControl cornerPane;
        internal readonly TextBoxControl field;
        private readonly Control growRows;
        private readonly Control growColumns;
        private readonly PartsControl growMarks;
        private readonly PartsControl headerGround;
        private readonly PartsControl headerLines;
        private readonly PartsControl columnNames;
        private readonly PartsControl rowNames;
        private readonly PartsControl frozenNames;
        private readonly PartsControl freezeLines;

        // used extent, rebuilt after an edit
        private bool usedStale = true;
        private (int rows, int columns) used;

        // the page's hidden rows, measured; null while none are
        private SheetHiddenRows? hiddenRows;

        // the frozen rows and columns the view has room for, and where the cells that scroll start
        private int frozenRows;
        private int frozenColumns;
        private Vector2 split;

        // the column whose filter button is pressed and where that is, opened on release
        private int pressedFunnel = -1;
        private Vector2 funnelFoot;

        // header edge drag
        private bool resizing;
        private bool resizeColumn;
        private int resizeIndex;
        private float? resizeBefore;
        private CursorShape shownCursor = CursorShape.Arrow;

        // a right press on a + edge, true for the rows edge, opened on release
        private bool? growMenu;

        // whether each of the last two left presses was on a + edge, newest in bit 0
        private int growPresses;

        // content zoom, multiplying every design size above and the stored band sizes
        private float zoom = 1f;

        // off screen for a PDF or a printer: one sheet of paper's cells alone
        internal readonly bool isPaper;
        private PaperCells paper;

        public SheetControl(SheetEditorControl editor, SheetPage page, bool isPaper = false)
        {
            this.editor = editor;
            this.page = page;
            this.isPaper = isPaper;
            ParseXML("sheet", this);
            body = Pane("SheetGrid.Body");
            topPane = Pane("SheetGrid.Top");
            leftPane = Pane("SheetGrid.Left");
            cornerPane = Pane("SheetGrid.Corner");
            field = (TextBoxControl)FindByName("SheetGrid.Field");
            growRows = FindByName("SheetGrid.GrowRows");
            growColumns = FindByName("SheetGrid.GrowColumns");
            growMarks = Parts("SheetGrid.GrowMarks");
            headerGround = Parts("SheetGrid.HeaderGround");
            headerLines = Parts("SheetGrid.HeaderLines");
            columnNames = Parts("SheetGrid.ColumnNames");
            rowNames = Parts("SheetGrid.RowNames");
            frozenNames = Parts("SheetGrid.FrozenNames");
            freezeLines = Parts("SheetGrid.FreezeLines");

            MeasureHidden();
            SetZoom(isPaper ? PdfExport.zoom : DocumentEditorControl.DocumentZoom);
        }

        // Whether it draws its cells alone.
        internal bool IsBare => isPaper || editor.bare;

        // How much wider than on screen borders are drawn.
        internal float BorderScale => isPaper ? zoom : 1f;

        internal bool HasGridLines => !isPaper || page.print?.hasGridLines == true;

        private PartsControl Parts(string part) => (PartsControl)FindByName(part);

        private SheetPaneControl Pane(string part)
        {
            SheetPaneControl pane = (SheetPaneControl)FindByName(part);
            pane.Attach(this, editor);
            return pane;
        }

        // Cells were written; the extent, the hidden rows and the row heights may have changed.
        internal void CellsChanged()
        {
            usedStale = true;
            MeasureHidden();
            InvalidateLayout();
        }

        private void MeasureHidden()
        {
            hiddenRows = page.filter != null && page.filter.hidden.runs.Length > 0 ? page.filter.hidden : null;
            hiddenRows?.Measure(page);
        }

        // Re-lays the grid at a content zoom; a bare one keeps its written size.
        internal void SetZoom(float value)
        {
            if (value == zoom || editor.bare && !isPaper) return;
            ScaleBy(value / zoom);
            zoom = value;
            InvalidateLayout();
        }

        #region ---- geometry ----
        // zoomed header bands and page geometry
        public float HeaderWidth => IsBare ? 0f : headerWidth * zoom;
        public float HeaderHeight => IsBare ? 0f : headerHeight * zoom;
        internal float ColumnLeft(int column) => page.ColumnLeft(column) * zoom;
        internal float RowTop(int row) => (hiddenRows != null ? hiddenRows.RowTop(page, row) : page.RowTop(row)) * zoom;
        private float ColumnWidth(int column) => page.ColumnWidth(column) * zoom;
        private float RowHeight(int row) => hiddenRows != null && hiddenRows.Contains(row) ? 0f : page.RowHeight(row) * zoom;
        private int ColumnAt(float x) => page.ColumnAt(x / zoom);
        private int RowAt(float y) => hiddenRows != null ? hiddenRows.RowAt(page, y / zoom) : page.RowAt(y / zoom);

        // where A1 is for the cells that scroll, and for the frozen ones
        private Vector2 Origin => new Vector2(arrangedRect.x + HeaderWidth, arrangedRect.y + HeaderHeight);

        private Vector2 FrozenOrigin
        {
            get
            {
                LayoutRect view = Viewport();
                return new Vector2(view.x + HeaderWidth, view.y + HeaderHeight);
            }
        }

        // Where A1 is for the band a row and a column are in.
        private Vector2 OriginOf(int row, int column)
        {
            Vector2 origin = Origin;
            if (frozenRows == 0 && frozenColumns == 0) return origin;

            Vector2 frozen = FrozenOrigin;
            return new Vector2(column < frozenColumns ? frozen.X : origin.X, row < frozenRows ? frozen.Y : origin.Y);
        }

        // Where the cells that scroll start, from the view's corner: past the headers and what is frozen.
        private Vector2 ScrollInset => new Vector2(HeaderWidth + ColumnLeft(frozenColumns), HeaderHeight + RowTop(frozenRows));

        // What covers the view's edges before a cell: the headers alone for a frozen one, which never scrolls.
        internal Vector2 InsetOf(int row, int column)
        {
            Vector2 scrolled = ScrollInset;
            return new Vector2(column < frozenColumns ? HeaderWidth : scrolled.X, row < frozenRows ? HeaderHeight : scrolled.Y);
        }

        private int ColumnUnder(float x) => frozenColumns > 0 && x < split.X
            ? Math.Min(ColumnAt(x - FrozenOrigin.X), frozenColumns - 1)
            : Math.Max(ColumnAt(x - Origin.X), frozenColumns);

        private int RowUnder(float y) => frozenRows > 0 && y < split.Y
            ? Math.Min(RowAt(y - FrozenOrigin.Y), page.PreviousShown(frozenRows - 1))
            : Math.Max(RowAt(y - Origin.Y), page.NextShown(frozenRows));

        // A part not shown: no size, at the grid's corner.
        private LayoutRect Hidden => new LayoutRect(arrangedRect.x, arrangedRect.y, 0f, 0f);

        // The scroller's inner rect: the part of the grid on screen.
        private LayoutRect Viewport() =>
            parent is ScrollableControl scroller ? scroller.arrangedRect.Shrink(scroller.padding) : arrangedRect;

        // Where a cell is, or the whole merge it is in.
        public LayoutRect CellRect(int row, int column) =>
            page.MergeAt(row, column, out SheetRange merge)
                ? RectOf(in merge, OriginOf(row, column))
                : RectOf(new SheetRange(row, column, row, column), OriginOf(row, column));

        internal LayoutRect RectOf(in SheetRange range, Vector2 origin)
        {
            float left = ColumnLeft(range.left);
            float top = RowTop(range.top);
            float width = range.left == range.right ? ColumnWidth(range.left) : ColumnLeft(range.right + 1) - left;
            float height = range.top == range.bottom ? RowHeight(range.top) : RowTop(range.bottom + 1) - top;
            return new LayoutRect(origin.X + left, origin.Y + top, width, height);
        }

        // The size a format's text is drawn at.
        internal int SizeOf(in SheetFormat format) => format.size > 0 ? format.size : textSize;

        // The height of a row whose largest text has a size; null for the default height.
        internal float? FittingHeight(int size) => size > textSize ? SheetPage.defaultRowHeight * size / textSize : null;

        // The cell under a point; false over the headers.
        public bool CellAt(Vector2 point, out int row, out int column)
        {
            LayoutRect view = Viewport();
            row = RowUnder(point.Y);
            column = ColumnUnder(point.X);
            return point.X >= view.x + HeaderWidth && point.Y >= view.y + HeaderHeight;
        }

        // The column or row whose far edge is under a header point.
        private bool EdgeAt(Vector2 point, out bool column, out int index)
        {
            LayoutRect view = Viewport();
            index = -1;
            column = point.Y < view.y + HeaderHeight && point.X >= view.x + HeaderWidth;
            if (column)
            {
                float x = point.X - (point.X < split.X ? FrozenOrigin.X : Origin.X);
                int c = ColumnAt(x + gripSize);
                if (c > 0 && MathF.Abs(x - ColumnLeft(c)) <= gripSize) index = c - 1;
            }
            else if (point.X < view.x + HeaderWidth && point.Y >= view.y + HeaderHeight)
            {
                float y = point.Y - (point.Y < split.Y ? FrozenOrigin.Y : Origin.Y);
                int r = RowAt(y + gripSize);
                if (r > 0 && MathF.Abs(y - RowTop(r)) <= gripSize) index = page.PreviousShown(r - 1);
            }
            return index >= 0;
        }
        #endregion

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            if (usedStale)
            {
                used = page.Used();
                usedStale = false;
            }

            foreach (Entity child in children)
                if (child is Control control) control.Measure(unbounded);

            if (editor.document.fixedSize)
            {
                arrange.desired = new Vector2(HeaderWidth + ColumnLeft(page.columns) + (growWidth + growGap * 2f) * zoom,
                    HeaderHeight + RowTop(page.rows) + (growWidth + growGap * 2f) * zoom);
                return arrange.desired;
            }

            int rows = Math.Max(used.rows, editor.activeRow + 1) + spareRows;
            int columns = Math.Max(used.columns, editor.activeColumn + 1) + spareColumns;
            arrange.desired = new Vector2(HeaderWidth + ColumnLeft(columns), HeaderHeight + RowTop(rows));
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Arrange(finalRect);
            if (isPaper)
            {
                ArrangePaper(finalRect);
                return;
            }

            LayoutRect view = Viewport();
            Vector2 origin = Origin;
            Freeze(view);

            bool fixedSize = editor.document.fixedSize;
            int columnLimit = fixedSize ? page.columns : int.MaxValue;
            int rowLimit = fixedSize ? page.rows : int.MaxValue;

            int firstColumn = Math.Max(Math.Min(ColumnAt(split.X - origin.X), columnLimit - 1), frozenColumns);
            int firstRow = Math.Max(Math.Min(RowAt(split.Y - origin.Y), page.PreviousShown(rowLimit - 1)), page.NextShown(frozenRows));
            int lastColumn = firstColumn;
            while (lastColumn + 1 < columnLimit && origin.X + ColumnLeft(lastColumn + 1) < view.Right) lastColumn++;
            int lastRow = firstRow;
            for (int next = page.NextShown(lastRow + 1); next < rowLimit && origin.Y + RowTop(next) < view.Bottom; next = page.NextShown(next + 1)) lastRow = next;

            if (firstRow >= rowLimit) lastRow = firstRow - 1;

            SheetRange scrolled = new SheetRange(firstRow, firstColumn, lastRow, lastColumn);
            ArrangePanes(finalRect, view, origin, in scrolled);
            ArrangeField();
            ArrangeGrow(view, origin);
            if (!editor.bare) ArrangeHeaders(finalRect, view, origin, in scrolled);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts && (editor.bare || parts != columnNames && parts != rowNames)) parts.Settle(finalRect);
        }

        // Lays one sheet of paper out.
        internal void Lay(in PaperCells cells, LayoutRect sheet)
        {
            paper = cells;
            SetFlag(ArrangeFlags.ArrangeDirty, true);
            Arrange(sheet);
        }

        // A sheet of paper's cells in Body, and what it repeats in the panes round them.
        private void ArrangePaper(LayoutRect finalRect)
        {
            SheetRange cells = paper.cells;
            float left = paper.corner.X;
            float top = paper.corner.Y;
            SheetRange above = cells;
            SheetRange beside = cells;
            if (paper.rows is SheetRows rows)
            {
                above = cells with { top = page.NextShown(rows.first), bottom = page.PreviousShown(rows.last) };
                top += RowTop(rows.last + 1) - RowTop(rows.first);
            }
            if (paper.columns is SheetRows columns)
            {
                beside = cells with { left = columns.first, right = columns.last };
                left += ColumnLeft(columns.last + 1) - ColumnLeft(columns.first);
            }

            bool hasRows = paper.rows != null && above.bottom >= above.top;
            bool hasColumns = paper.columns != null;
            ShowPaper(body, in cells, left, top);
            if (hasRows) ShowPaper(topPane, in above, left, paper.corner.Y);
            else topPane.Clear(Hidden);
            if (hasColumns) ShowPaper(leftPane, in beside, paper.corner.X, top);
            else leftPane.Clear(Hidden);
            if (hasRows && hasColumns) ShowPaper(cornerPane, above with { left = beside.left, right = beside.right }, paper.corner.X, paper.corner.Y);
            else cornerPane.Clear(Hidden);

            field.Arrange(Hidden);
            growRows.Arrange(Hidden);
            growColumns.Arrange(Hidden);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Settle(finalRect);
        }

        // Draws a range in a pane with its first cell at a point.
        private void ShowPaper(SheetPaneControl pane, in SheetRange range, float x, float y)
        {
            float left = ColumnLeft(range.left);
            float top = RowTop(range.top);
            LayoutRect rect = new LayoutRect(x, y, ColumnLeft(range.right + 1) - left, RowTop(range.bottom + 1) - top);
            pane.Show(rect, rect, new Vector2(x - left, y - top), in range);
        }

        // Keeps the page's frozen rows and columns, or none of either the view is too small for.
        private void Freeze(LayoutRect view)
        {
            frozenRows = editor.bare || HeaderHeight + RowTop(page.frozenRows) + SheetPage.defaultRowHeight * zoom > view.height ? 0 : page.frozenRows;
            frozenColumns = editor.bare || HeaderWidth + ColumnLeft(page.frozenColumns) + SheetPage.defaultColumnWidth * zoom > view.width ? 0 : page.frozenColumns;
            split = new Vector2(view.x, view.y) + ScrollInset;
        }

        // The cells that scroll, and the frozen ones in up to three panes round them.
        private void ArrangePanes(LayoutRect finalRect, LayoutRect view, Vector2 origin, in SheetRange scrolled)
        {
            bool hasRows = frozenRows > 0;
            bool hasColumns = frozenColumns > 0;
            if (!hasRows && !hasColumns)
            {
                body.Show(finalRect, view, origin, in scrolled);
                topPane.Clear(Hidden);
                leftPane.Clear(Hidden);
                cornerPane.Clear(Hidden);
                return;
            }

            Vector2 frozen = FrozenOrigin;
            SheetRange above = scrolled with { top = 0, bottom = page.PreviousShown(Math.Max(0, frozenRows - 1)) };
            LayoutRect rest = new LayoutRect(hasColumns ? split.X : view.x, hasRows ? split.Y : view.y, 0f, 0f);
            rest.width = view.Right - rest.x;
            rest.height = view.Bottom - rest.y;
            LayoutRect top = new LayoutRect(rest.x, view.y, rest.width, split.Y - view.y);
            LayoutRect left = new LayoutRect(view.x, rest.y, split.X - view.x, rest.height);
            LayoutRect corner = new LayoutRect(view.x, view.y, left.width, top.height);

            body.Show(rest, rest, origin, in scrolled);
            if (hasRows) topPane.Show(top, top, new Vector2(origin.X, frozen.Y), in above);
            else topPane.Clear(Hidden);
            if (hasColumns) leftPane.Show(left, left, new Vector2(frozen.X, origin.Y), scrolled with { left = 0, right = frozenColumns - 1 });
            else leftPane.Clear(Hidden);
            if (hasRows && hasColumns) cornerPane.Show(corner, corner, frozen, above with { left = 0, right = frozenColumns - 1 });
            else cornerPane.Clear(Hidden);
        }

        // The + edges under the last row and right of the last column, cut to the viewport.
        private void ArrangeGrow(LayoutRect view, Vector2 origin)
        {
            if (!editor.document.fixedSize || editor.bare)
            {
                growRows.Arrange(Hidden);
                growColumns.Arrange(Hidden);
                return;
            }

            float gap = growGap * zoom;
            float width = growWidth * zoom;
            float right = origin.X + ColumnLeft(page.columns);
            float bottom = origin.Y + RowTop(page.rows);
            float left = MathF.Max(origin.X + gap, view.x + HeaderWidth);
            float top = MathF.Max(origin.Y + gap, view.y + HeaderHeight);

            LayoutRect rows = new LayoutRect(left, bottom + gap,
                MathF.Max(0f, MathF.Min(right - gap, view.Right) - left), width);
            LayoutRect columns = new LayoutRect(right + gap, top,
                width, MathF.Max(0f, MathF.Min(bottom - gap, view.Bottom) - top));
            growRows.Arrange(rows);
            growColumns.Arrange(columns);
            PartsControl.PlaceCentred(growMarks.Next(), rows);
            PartsControl.PlaceCentred(growMarks.Next(), columns);
        }

        // The + edge under a point; rows is true for the bottom one.
        private bool GrowAt(Vector2 point, out bool rows)
        {
            rows = growRows.arrangedRect.Contains(point);
            return editor.document.fixedSize && (rows || growColumns.arrangedRect.Contains(point));
        }

        // The field over the cell being edited, cut to the pane that is in.
        private void ArrangeField()
        {
            if (editor.bare || !editor.editing)
            {
                field.Arrange(editor.bare ? Hidden : LayoutRect.Empty);
                return;
            }

            LayoutRect cell = CellRect(editor.editRow, editor.editColumn);
            LayoutRect box = new LayoutRect(cell.x + outlineWidth, cell.y + outlineWidth,
                cell.width - outlineWidth * 2f, cell.height - outlineWidth * 2f);
            if (frozenRows > 0 || frozenColumns > 0)
            {
                bool isTop = editor.editRow < frozenRows;
                bool isLeft = editor.editColumn < frozenColumns;
                box = LayoutRect.Intersect(box, (isTop ? isLeft ? cornerPane : topPane : isLeft ? leftPane : body).arrangedRect);
            }
            field.Arrange(box);
        }

        // Column letters along the top, row numbers down the side, both pinned to the viewport.
        private void ArrangeHeaders(LayoutRect finalRect, LayoutRect view, Vector2 origin, in SheetRange scrolled)
        {
            headerGround.Next().Arrange(new LayoutRect(view.x, view.y, view.width, HeaderHeight));
            headerGround.Next().Arrange(new LayoutRect(view.x, view.y, HeaderWidth, view.height));
            float hairline = UIScaling.Hairline(this, lineWidth);
            headerLines.Next().Arrange(new LayoutRect(view.x, UIScaling.Snap(this, view.y + HeaderHeight) - hairline, view.width, hairline));
            headerLines.Next().Arrange(new LayoutRect(UIScaling.Snap(this, view.x + HeaderWidth) - hairline, view.y, hairline, view.height));

            LayoutRect overColumns = frozenColumns > 0 ? new LayoutRect(split.X, view.y, view.Right - split.X, HeaderHeight) : finalRect;
            LayoutRect besideRows = frozenRows > 0 ? new LayoutRect(view.x, split.Y, HeaderWidth, view.Bottom - split.Y) : finalRect;
            columnNames.Arrange(overColumns);
            rowNames.Arrange(besideRows);
            NameColumns(columnNames, view, origin.X, scrolled.left, scrolled.right);
            NameRows(rowNames, view, origin.Y, scrolled.top, scrolled.bottom);
            columnNames.Settle(overColumns);
            rowNames.Settle(besideRows);
            if (frozenRows == 0 && frozenColumns == 0) return;

            Vector2 frozen = FrozenOrigin;
            NameColumns(frozenNames, view, frozen.X, 0, frozenColumns - 1);
            NameRows(frozenNames, view, frozen.Y, 0, frozenRows - 1);
            if (frozenColumns > 0) freezeLines.Next().Arrange(new LayoutRect(UIScaling.Snap(this, split.X) - hairline, view.y, hairline, view.height));
            if (frozenRows > 0) freezeLines.Next().Arrange(new LayoutRect(view.x, UIScaling.Snap(this, split.Y) - hairline, view.width, hairline));
        }

        private void NameColumns(PartsControl names, LayoutRect view, float origin, int first, int last)
        {
            for (int c = first; c <= last; c++)
            {
                float left = origin + ColumnLeft(c);
                if (left + ColumnWidth(c) <= view.x + HeaderWidth) continue;
                LayoutRect band = new LayoutRect(left, view.y, ColumnWidth(c), HeaderHeight);
                PartsControl.PlaceCentred(names.Next(new TextPart(SheetDocument.ColumnName(c))), band);
            }
        }

        private void NameRows(PartsControl names, LayoutRect view, float origin, int first, int last)
        {
            for (int r = page.NextShown(first); r <= last; r = page.NextShown(r + 1))
            {
                float top = origin + RowTop(r);
                if (top + RowHeight(r) <= view.y + HeaderHeight) continue;
                LayoutRect band = new LayoutRect(view.x, top, HeaderWidth, RowHeight(r));
                PartsControl.PlaceCentred(names.Next(new TextPart((r + 1).ToString(CultureInfo.InvariantCulture))), band);
            }
        }
        #endregion

        #region ---- pointer ----
        public override bool OnPointerPress(PointerEvent e)
        {
            base.OnPointerPress(e);
            growMenu = null;
            pressedFunnel = -1;
            stopsContextMenu = false;
            bool grow = GrowAt(e.point, out bool bottom);
            if (e.button == PointerEvent.leftButton) growPresses = (growPresses << 1 | (grow ? 1 : 0)) & 3;
            if (grow)
            {
                if (e.button == PointerEvent.leftButton)
                {
                    int step = InputHandler.instance.IsModifierDown(InputModifier.Extend) ? SettingsRegistry.Get<SheetSettings>().grow.step : 1;
                    editor.Grow(bottom ? step : 0, bottom ? 0 : step);
                }
                else if (e.button == PointerEvent.rightButton)
                {
                    growMenu = bottom;
                    stopsContextMenu = true;
                }
                return true;
            }
            if (e.button == PointerEvent.rightButton)
            {
                if (CellAt(e.point, out int row, out int column) && !editor.IsSelected(row, column))
                    editor.Select(row, column, false);
                return false;
            }
            if (e.button != PointerEvent.leftButton) return false;

            if (FunnelAt(e.point, out int filtered, out funnelFoot))
            {
                pressedFunnel = filtered;
                return true;
            }
            if (EdgeAt(e.point, out bool edgeColumn, out int index))
            {
                resizing = true;
                resizeColumn = edgeColumn;
                resizeIndex = index;
                resizeBefore = (edgeColumn ? page.columnWidths : page.rowHeights).TryGetValue(index, out float size) ? size : null;
                StartDrag();
            }
            else if (CellAt(e.point, out int row, out int column))
            {
                editor.Select(row, column, InputHandler.instance.IsModifierDown(InputModifier.Extend));
                StartDrag();
            }
            return true;
        }

        public override void OnDrag(PointerEvent e)
        {
            base.OnDrag(e);
            if (resizing)
            {
                Vector2 origin = resizeColumn ? OriginOf(int.MaxValue, resizeIndex) : OriginOf(resizeIndex, int.MaxValue);
                float start = resizeColumn ? origin.X + ColumnLeft(resizeIndex) : origin.Y + RowTop(resizeIndex);
                float size = MathF.Max(minBandSize, ((resizeColumn ? e.point.X : e.point.Y) - start) / zoom);
                (resizeColumn ? page.columnWidths : page.rowHeights)[resizeIndex] = size;
                if (!resizeColumn) MeasureHidden();
                InvalidateLayout();
                return;
            }
            if (CellAt(e.point, out int row, out int column)) editor.Select(row, column, true);
        }

        public override void OnDragStop(bool accepted)
        {
            base.OnDragStop(accepted);
            if (!resizing) return;

            resizing = false;
            float? after = (resizeColumn ? page.columnWidths : page.rowHeights).TryGetValue(resizeIndex, out float size) ? size : null;
            editor.ResizeBand(resizeColumn, resizeIndex, resizeBefore, after);
            ShowCursor(CursorShape.Arrow);
        }

        // The filter button under a point: its column, and where its popup goes.
        private bool FunnelAt(Vector2 point, out int column, out Vector2 foot)
        {
            foot = default;
            if (!CellAt(point, out _, out column) || page.filter == null) return false;
            if (!cornerPane.FunnelAt(point, out LayoutRect funnel) && !leftPane.FunnelAt(point, out funnel)
                && !topPane.FunnelAt(point, out funnel) && !body.FunnelAt(point, out funnel)) return false;
            foot = new Vector2(funnel.x, funnel.Bottom);
            return true;
        }

        // Opens the filter popup after a press on a filter button, the grow popup after a right press on a + edge.
        public override bool OnPointerRelease(PointerEvent e)
        {
            bool handled = base.OnPointerRelease(e);
            if (e.button == PointerEvent.leftButton && pressedFunnel >= 0)
            {
                int column = pressedFunnel;
                Vector2 foot = funnelFoot;
                Engine.Post(() =>
                {
                    if (!destroyed) SheetFilterPopup.Open(editor, this, foot, column);
                });
                return true;
            }
            if (e.button != PointerEvent.rightButton || growMenu is not bool rows) return handled;

            growMenu = null;
            Vector2 point = e.point;
            Engine.Post(() =>
            {
                stopsContextMenu = false;
                if (!destroyed) SheetGrowPopup.Open(editor, this, point, rows);
            });
            return true;
        }

        public override bool OnPointerMove(PointerEvent e)
        {
            bool handled = base.OnPointerMove(e);
            if (!resizing)
                ShowCursor(EdgeAt(e.point, out bool column, out _) ? column ? CursorShape.HResize : CursorShape.VResize : CursorShape.Arrow);
            return handled;
        }

        public override bool OnPointerExit(PointerEvent e)
        {
            if (!resizing) ShowCursor(CursorShape.Arrow);
            return base.OnPointerExit(e);
        }

        private void ShowCursor(CursorShape shape)
        {
            if (shownCursor == shape) return;
            shownCursor = shape;
            UIEngine.WindowOf(this)?.os.ChangeCursor(shape);
        }

        public override bool OnPointerTap(PointerEvent e)
        {
            if (e.tapCount != 2 || growPresses != 0 || pressedFunnel >= 0 || !CellAt(e.point, out _, out _)) return base.OnPointerTap(e);

            editor.BeginEdit(true);
            return true;
        }
        #endregion
    }
}
