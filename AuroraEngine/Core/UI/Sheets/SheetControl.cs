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
        private readonly PartsControl fills;
        private readonly PartsControl found;
        private readonly PartsControl foundPicked;
        private readonly PartsControl lines;
        private readonly PartsControl borders;
        private readonly PartsControl cells;
        private readonly PartsControl findable;
        private readonly Control selection;
        private readonly PartsControl outline;
        internal readonly TextBoxControl field;
        private readonly Control growRows;
        private readonly Control growColumns;
        private readonly PartsControl growMarks;
        private readonly PartsControl headerGround;
        private readonly PartsControl headerLines;
        private readonly PartsControl headerNames;

        // used extent, rebuilt after an edit
        private bool usedStale = true;
        private (int rows, int columns) used;

        // the merges the view touches, gathered each arrange
        private readonly List<SheetRange> merges = new List<SheetRange>();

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

        public SheetControl(SheetEditorControl editor, SheetPage page)
        {
            this.editor = editor;
            this.page = page;
            ParseXML("sheet", this);
            fills = Parts("SheetGrid.Fills");
            found = Parts("SheetGrid.Found");
            foundPicked = Parts("SheetGrid.FoundPicked");
            lines = Parts("SheetGrid.Lines");
            borders = Parts("SheetGrid.Borders");
            cells = Parts("SheetGrid.Cells");
            findable = Parts("SheetGrid.Findable");
            selection = FindByName("SheetGrid.Selection");
            outline = Parts("SheetGrid.Outline");
            field = (TextBoxControl)FindByName("SheetGrid.Field");
            growRows = FindByName("SheetGrid.GrowRows");
            growColumns = FindByName("SheetGrid.GrowColumns");
            growMarks = Parts("SheetGrid.GrowMarks");
            headerGround = Parts("SheetGrid.HeaderGround");
            headerLines = Parts("SheetGrid.HeaderLines");
            headerNames = Parts("SheetGrid.HeaderNames");

            SetZoom(DocumentEditorControl.DocumentZoom);
        }

        private PartsControl Parts(string part) => (PartsControl)FindByName(part);

        // Cells were written; the extent may have moved.
        internal void CellsChanged()
        {
            usedStale = true;
            InvalidateLayout();
        }

        // Re-lays the grid at a content zoom; a bare one keeps its written size.
        internal void SetZoom(float value)
        {
            if (value == zoom || editor.bare) return;
            ScaleBy(value / zoom);
            zoom = value;
            InvalidateLayout();
        }

        #region ---- geometry ----
        // zoomed header bands and page geometry
        public float HeaderWidth => editor.bare ? 0f : headerWidth * zoom;
        public float HeaderHeight => editor.bare ? 0f : headerHeight * zoom;
        private float ColumnLeft(int column) => page.ColumnLeft(column) * zoom;
        private float RowTop(int row) => page.RowTop(row) * zoom;
        private float ColumnWidth(int column) => page.ColumnWidth(column) * zoom;
        private float RowHeight(int row) => page.RowHeight(row) * zoom;
        private int ColumnAt(float x) => page.ColumnAt(x / zoom);
        private int RowAt(float y) => page.RowAt(y / zoom);

        private Vector2 Origin => new Vector2(arrangedRect.x + HeaderWidth, arrangedRect.y + HeaderHeight);

        // A part not shown: no size, at the grid's corner.
        private LayoutRect Hidden => new LayoutRect(arrangedRect.x, arrangedRect.y, 0f, 0f);

        // The scroller's inner rect: the part of the grid on screen.
        private LayoutRect Viewport() =>
            parent is ScrollableControl scroller ? scroller.arrangedRect.Shrink(scroller.padding) : arrangedRect;

        // Where a cell is, or the whole merge it is in.
        public LayoutRect CellRect(int row, int column) =>
            page.MergeAt(row, column, out SheetRange merge) ? RectOf(in merge) : RectOf(new SheetRange(row, column, row, column));

        private LayoutRect RectOf(in SheetRange range)
        {
            Vector2 origin = Origin;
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
            Vector2 origin = Origin;
            row = RowAt(point.Y - origin.Y);
            column = ColumnAt(point.X - origin.X);
            return point.X >= view.x + HeaderWidth && point.Y >= view.y + HeaderHeight;
        }

        // The column or row whose far edge is under a header point.
        private bool EdgeAt(Vector2 point, out bool column, out int index)
        {
            LayoutRect view = Viewport();
            Vector2 origin = Origin;
            index = -1;
            column = point.Y < view.y + HeaderHeight && point.X >= view.x + HeaderWidth;
            if (column)
            {
                float x = point.X - origin.X;
                int c = ColumnAt(x + gripSize);
                if (c > 0 && MathF.Abs(x - ColumnLeft(c)) <= gripSize) index = c - 1;
            }
            else if (point.X < view.x + HeaderWidth && point.Y >= view.y + HeaderHeight)
            {
                float y = point.Y - origin.Y;
                int r = RowAt(y + gripSize);
                if (r > 0 && MathF.Abs(y - RowTop(r)) <= gripSize) index = r - 1;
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

            LayoutRect view = Viewport();
            Vector2 origin = Origin;
            float cellsLeft = view.x + HeaderWidth;
            float cellsTop = view.y + HeaderHeight;

            bool fixedSize = editor.document.fixedSize;
            int columnLimit = fixedSize ? page.columns : int.MaxValue;
            int rowLimit = fixedSize ? page.rows : int.MaxValue;

            int firstColumn = Math.Min(ColumnAt(cellsLeft - origin.X), columnLimit - 1);
            int firstRow = Math.Min(RowAt(cellsTop - origin.Y), rowLimit - 1);
            int lastColumn = firstColumn;
            while (lastColumn + 1 < columnLimit && origin.X + ColumnLeft(lastColumn + 1) < view.Right) lastColumn++;
            int lastRow = firstRow;
            while (lastRow + 1 < rowLimit && origin.Y + RowTop(lastRow + 1) < view.Bottom) lastRow++;

            ArrangeGrid(view, origin, firstRow, lastRow, firstColumn, lastColumn);
            ArrangeSelection();
            ArrangeGrow(view, origin);
            if (!editor.bare) ArrangeHeaders(view, origin, firstRow, lastRow, firstColumn, lastColumn);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Settle(finalRect);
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

        // Lines at every visible band's far edge, then the text of every visible cell.
        private void ArrangeGrid(LayoutRect view, Vector2 origin, int firstRow, int lastRow, int firstColumn, int lastColumn)
        {
            bool fixedSize = editor.document.fixedSize;
            float lineHeight = fixedSize ? MathF.Min(view.Bottom, origin.Y + RowTop(page.rows)) - view.y : view.height;
            float lineLength = fixedSize ? MathF.Min(view.Right, origin.X + ColumnLeft(page.columns)) - view.x : view.width;

            page.MergesIn(new SheetRange(firstRow, firstColumn, lastRow, lastColumn), merges);
            float hairline = UIScaling.Hairline(this, lineWidth);
            for (int c = firstColumn; c <= lastColumn; c++)
            {
                float right = UIScaling.Snap(this, origin.X + ColumnLeft(c + 1));
                float top = view.y;
                for (int r = firstRow; SheetRange.NextCrossing(merges, true, c, r, out int start, out int end); r = end + 1)
                {
                    PlaceLine(right - hairline, top, hairline, origin.Y + RowTop(start) - top);
                    top = origin.Y + RowTop(end + 1);
                }
                PlaceLine(right - hairline, top, hairline, view.y + lineHeight - top);
            }
            for (int r = firstRow; r <= lastRow; r++)
            {
                float bottom = UIScaling.Snap(this, origin.Y + RowTop(r + 1));
                float left = view.x;
                for (int c = firstColumn; SheetRange.NextCrossing(merges, false, r, c, out int start, out int end); c = end + 1)
                {
                    PlaceLine(left, bottom - hairline, origin.X + ColumnLeft(start) - left, hairline);
                    left = origin.X + ColumnLeft(end + 1);
                }
                PlaceLine(left, bottom - hairline, view.x + lineLength - left, hairline);
            }

            for (int i = 0; i < merges.Count; i++)
                ArrangeCell(merges[i].top, merges[i].left, RectOf(merges[i]));
            for (int r = firstRow; r <= lastRow; r++)
                for (int c = firstColumn; c <= lastColumn; c++)
                {
                    SheetRange own = MergeInView(r, c);
                    SheetBorders drawn = page.Format(r, c).borders;
                    if (drawn != default) ArrangeBorders(in drawn, r, c, in own);
                    if (own.IsCell) ArrangeCell(r, c, RectOf(in own));
                }
        }

        private void PlaceLine(float x, float y, float width, float height) =>
            lines.Next().Arrange(new LayoutRect(x, y, MathF.Max(0f, width), MathF.Max(0f, height)));

        // The merge a cell in view is in, or the cell alone.
        private SheetRange MergeInView(int row, int column)
        {
            for (int i = 0; i < merges.Count; i++)
                if (merges[i].Contains(row, column)) return merges[i];
            return new SheetRange(row, column, row, column);
        }

        // A cell's fill, marks and text in the rect it is drawn in.
        private void ArrangeCell(int r, int c, LayoutRect cell)
        {
            SheetFormat format = page.Format(r, c);
            if (format.fill != null) fills.Next(new ColorPart(format.fill)).Arrange(cell);
            if (editor.IsFound(r, c, out bool isPicked)) (isPicked ? foundPicked : found).Next().Arrange(cell);

            if (editor.editing && r == editor.editRow && c == editor.editColumn) return;
            if (format.isFindable && !editor.bare) cell.width -= PlaceAtEnd(findable.Next(), cell);

            SheetValue value = SheetBook.calc.Value(page, r, c);
            string? text = value.Display(format.number);
            if (string.IsNullOrEmpty(text)) return;
            if (editor.bare && text == SheetFormula.reference) text = SheetFormula.skipped;

            TextPart part = new TextPart(text, isBold: format.bold, fontName: format.font ?? "default", fontSize: SizeOf(in format));
            PlaceCell(cells.Next(in part), cell, value.kind == SheetValueKind.Number);
        }

        // The lines on a cell's sides, over the grid's own; none inside the merge it is in.
        private void ArrangeBorders(in SheetBorders drawn, int r, int c, in SheetRange merge)
        {
            LayoutRect cell = RectOf(new SheetRange(r, c, r, c));
            float left = UIScaling.Snap(this, cell.x);
            float top = UIScaling.Snap(this, cell.y);
            float right = UIScaling.Snap(this, cell.Right);
            float bottom = UIScaling.Snap(this, cell.Bottom);

            if (drawn.top != SheetLine.None && r == merge.top)
            {
                float width = WidthOf(drawn.top);
                borders.Next().Arrange(new LayoutRect(left, r == 0 ? top : top - width, right - left, width));
            }
            if (drawn.bottom != SheetLine.None && r == merge.bottom)
            {
                float width = WidthOf(drawn.bottom);
                borders.Next().Arrange(new LayoutRect(left, bottom - width, right - left, width));
            }
            if (drawn.left != SheetLine.None && c == merge.left)
            {
                float width = WidthOf(drawn.left);
                float corner = drawn.top != SheetLine.None && r > 0 ? WidthOf(drawn.top) : 0f;
                borders.Next().Arrange(new LayoutRect(c == 0 ? left : left - width, top - corner, width, bottom - top + corner));
            }
            if (drawn.right != SheetLine.None && c == merge.right)
            {
                float width = WidthOf(drawn.right);
                float corner = drawn.top != SheetLine.None && r > 0 ? WidthOf(drawn.top) : 0f;
                borders.Next().Arrange(new LayoutRect(right - width, top - corner, width, bottom - top + corner));
            }
        }

        private float WidthOf(SheetLine line) => UIScaling.Hairline(this, line == SheetLine.Thick ? thickBorderWidth : borderWidth);

        // A mark at the end of a cell; what it takes of the cell's width.
        private static float PlaceAtEnd(Control mark, LayoutRect cell)
        {
            Vector2 size = mark.Measure(unbounded);
            float room = size.X + mark.margin.right;
            mark.Arrange(new LayoutRect(cell.Right - room, cell.y + (cell.height - size.Y) * 0.5f, size.X, size.Y));
            return room;
        }

        // Shaded range, outlined active cell, and the field over the cell being edited.
        private void ArrangeSelection()
        {
            if (editor.bare)
            {
                selection.Arrange(Hidden);
                field.Arrange(Hidden);
                return;
            }

            SheetRange range = editor.Range();
            selection.Arrange(range != editor.Active() ? RectOf(in range) : LayoutRect.Empty);

            LayoutRect cellRect = CellRect(editor.activeRow, editor.activeColumn);
            float left = UIScaling.Snap(this, cellRect.x);
            float top = UIScaling.Snap(this, cellRect.y);
            LayoutRect active = new LayoutRect(left, top, UIScaling.Snap(this, cellRect.Right) - left, UIScaling.Snap(this, cellRect.Bottom) - top);
            outline.PlaceOutline(active, UIScaling.Hairline(this, outlineWidth));

            if (!editor.editing)
            {
                field.Arrange(LayoutRect.Empty);
                return;
            }

            LayoutRect cell = CellRect(editor.editRow, editor.editColumn);
            field.Arrange(new LayoutRect(cell.x + outlineWidth, cell.y + outlineWidth,
                cell.width - outlineWidth * 2f, cell.height - outlineWidth * 2f));
        }

        // Column letters along the top, row numbers down the side, both pinned to the viewport.
        private void ArrangeHeaders(LayoutRect view, Vector2 origin, int firstRow, int lastRow, int firstColumn, int lastColumn)
        {
            headerGround.Next().Arrange(new LayoutRect(view.x, view.y, view.width, HeaderHeight));
            headerGround.Next().Arrange(new LayoutRect(view.x, view.y, HeaderWidth, view.height));
            float hairline = UIScaling.Hairline(this, lineWidth);
            headerLines.Next().Arrange(new LayoutRect(view.x, UIScaling.Snap(this, view.y + HeaderHeight) - hairline, view.width, hairline));
            headerLines.Next().Arrange(new LayoutRect(UIScaling.Snap(this, view.x + HeaderWidth) - hairline, view.y, hairline, view.height));

            for (int c = firstColumn; c <= lastColumn; c++)
            {
                float left = origin.X + ColumnLeft(c);
                if (left + ColumnWidth(c) <= view.x + HeaderWidth) continue;
                LayoutRect band = new LayoutRect(left, view.y, ColumnWidth(c), HeaderHeight);
                PartsControl.PlaceCentred(headerNames.Next(new TextPart(SheetDocument.ColumnName(c))), band);
            }
            for (int r = firstRow; r <= lastRow; r++)
            {
                float top = origin.Y + RowTop(r);
                if (top + RowHeight(r) <= view.y + HeaderHeight) continue;
                LayoutRect band = new LayoutRect(view.x, top, HeaderWidth, RowHeight(r));
                PartsControl.PlaceCentred(headerNames.Next(new TextPart((r + 1).ToString(CultureInfo.InvariantCulture))), band);
            }
        }

        // A number at the end of its cell when it fits, anything else at the start; text taller than the cell is cut to it.
        private static void PlaceCell(Control label, LayoutRect cell, bool isNumber)
        {
            label.Measure(unbounded);
            Vector2 size = label.DesiredSize;
            Thickness margin = label.margin;
            float room = MathF.Max(0f, cell.width - margin.totalHorizontal);
            float x = isNumber && size.X <= room ? cell.Right - margin.right - size.X : cell.x + margin.left;
            float height = MathF.Min(size.Y, cell.height);
            label.Arrange(new LayoutRect(x, cell.y + (cell.height - height) * 0.5f, MathF.Min(size.X, room), height));
        }
        #endregion

        #region ---- pointer ----
        public override bool OnPointerPress(PointerEvent e)
        {
            base.OnPointerPress(e);
            growMenu = null;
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
                Vector2 origin = Origin;
                float start = resizeColumn ? origin.X + ColumnLeft(resizeIndex) : origin.Y + RowTop(resizeIndex);
                float size = MathF.Max(minBandSize, ((resizeColumn ? e.point.X : e.point.Y) - start) / zoom);
                (resizeColumn ? page.columnWidths : page.rowHeights)[resizeIndex] = size;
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

        // Opens the grow popup after a right press on a + edge.
        public override bool OnPointerRelease(PointerEvent e)
        {
            bool handled = base.OnPointerRelease(e);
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
            if (e.tapCount != 2 || growPresses != 0 || !CellAt(e.point, out _, out _)) return base.OnPointerTap(e);

            editor.BeginEdit(true);
            return true;
        }
        #endregion
    }
}
