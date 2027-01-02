using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using System.Numerics;

namespace ArctisAurora.Core.UI.Sheets
{
    // The button on a filtered column's header cell.
    public readonly struct FunnelPart
    {
        // whether the column has a condition
        public readonly bool isOn;

        public FunnelPart(bool isOn) => this.isOn = isOn;
    }

    // The cells of a sheet's page in one part of its view, cut to it: all of them, or the ones of a frozen part or of the rest.
    [A_XSDType("SheetPane", "UI")]
    public sealed class SheetPaneControl : ContainerControl
    {
        private static readonly Vector2 unbounded = new Vector2(float.MaxValue, float.MaxValue);

        // what it draws, in Controls.ui.axml
        private readonly PartsControl fills;
        private readonly PartsControl found;
        private readonly PartsControl foundPicked;
        private readonly PartsControl lines;
        private readonly PartsControl borders;
        private readonly PartsControl cells;
        private readonly PartsControl findable;
        private readonly PartsControl funnels;
        private readonly Control selection;
        private readonly PartsControl outline;

        private SheetControl grid = null!;
        private SheetEditorControl editor = null!;
        private SheetPage page = null!;

        // the part of the view it has, where the page's corner is for it, and the cells in it
        private bool isShown = true;
        private LayoutRect view;
        private Vector2 origin;
        private SheetRange inView;

        // the merges the view touches, gathered each arrange
        private readonly List<SheetRange> merges = new List<SheetRange>();

        public SheetPaneControl()
        {
            ControlParts.Build(this);
            hitTestable = false;
            fills = Parts("SheetPane.Fills");
            found = Parts("SheetPane.Found");
            foundPicked = Parts("SheetPane.FoundPicked");
            lines = Parts("SheetPane.Lines");
            borders = Parts("SheetPane.Borders");
            cells = Parts("SheetPane.Cells");
            findable = Parts("SheetPane.Findable");
            funnels = Parts("SheetPane.Funnels");
            selection = FindByName("SheetPane.Selection");
            outline = Parts("SheetPane.Outline");
        }

        private PartsControl Parts(string part) => (PartsControl)FindByName(part);

        internal void Attach(SheetControl grid, SheetEditorControl editor)
        {
            this.grid = grid;
            this.editor = editor;
            page = grid.page;
        }

        #region ---- showing ----
        // Draws the cells of a range in a part of the view, cut to rect.
        internal void Show(LayoutRect rect, LayoutRect view, Vector2 origin, in SheetRange inView)
        {
            isShown = true;
            this.view = view;
            this.origin = origin;
            this.inView = inView;
            SetFlag(ArrangeFlags.ArrangeDirty, true);
            Arrange(rect);
        }

        // Draws nothing.
        internal void Clear(LayoutRect nowhere)
        {
            if (!isShown) return;
            isShown = false;
            SetFlag(ArrangeFlags.ArrangeDirty, true);
            Arrange(nowhere);
        }

        // The filter button under a point.
        internal bool FunnelAt(Vector2 point, out LayoutRect funnel)
        {
            funnel = default;
            if (!isShown || !arrangedRect.Contains(point)) return false;

            for (int i = 0; i < funnels.children.Count; i++)
                if (funnels.children[i] is Control button && button.arrangedRect.Contains(point))
                {
                    funnel = button.arrangedRect;
                    return true;
                }
            return false;
        }
        #endregion

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            foreach (Entity child in children)
                if (child is Control control) control.Measure(unbounded);
            arrange.desired = Vector2.Zero;
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Arrange(finalRect);

            if (isShown)
            {
                ArrangeGrid();
                ArrangeSelection();
            }
            else selection.Arrange(new LayoutRect(finalRect.x, finalRect.y, 0f, 0f));

            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Settle(finalRect);
        }

        private LayoutRect RectOf(in SheetRange range) => grid.RectOf(in range, origin);

        // The grid's lines, then the text of every visible cell.
        private void ArrangeGrid()
        {
            (int firstRow, int firstColumn, int lastRow, int lastColumn) = inView;
            page.MergesIn(in inView, merges);
            if (grid.HasGridLines) ArrangeLines();

            for (int i = 0; i < merges.Count; i++)
                ArrangeCell(merges[i].top, merges[i].left, RectOf(merges[i]));
            for (int r = firstRow; r <= lastRow; r = page.NextShown(r + 1))
                for (int c = firstColumn; c <= lastColumn; c++)
                {
                    SheetRange own = MergeInView(r, c);
                    SheetBorders drawn = page.Format(r, c).borders;
                    if (drawn != default) ArrangeBorders(in drawn, r, c, in own);
                    if (own.IsCell) ArrangeCell(r, c, RectOf(in own));
                }
        }

        // Lines at every visible band's far edge, and on paper at the near edges too.
        private void ArrangeLines()
        {
            (int firstRow, int firstColumn, int lastRow, int lastColumn) = inView;
            bool fixedSize = editor.document.fixedSize;
            float lineHeight = fixedSize ? MathF.Min(view.Bottom, origin.Y + grid.RowTop(page.rows)) - view.y : view.height;
            float lineLength = fixedSize ? MathF.Min(view.Right, origin.X + grid.ColumnLeft(page.columns)) - view.x : view.width;

            float hairline = UIScaling.Hairline(this, grid.lineWidth);
            if (grid.isPaper)
            {
                PlaceLine(view.x, view.y, hairline, view.height);
                PlaceLine(view.x, view.y, view.width, hairline);
            }
            for (int c = firstColumn; c <= lastColumn; c++)
            {
                float right = UIScaling.Snap(this, origin.X + grid.ColumnLeft(c + 1));
                float top = view.y;
                for (int r = firstRow; SheetRange.NextCrossing(merges, true, c, r, out int start, out int end); r = end + 1)
                {
                    PlaceLine(right - hairline, top, hairline, origin.Y + grid.RowTop(start) - top);
                    top = origin.Y + grid.RowTop(end + 1);
                }
                PlaceLine(right - hairline, top, hairline, view.y + lineHeight - top);
            }
            for (int r = firstRow; r <= lastRow; r = page.NextShown(r + 1))
            {
                float bottom = UIScaling.Snap(this, origin.Y + grid.RowTop(r + 1));
                float left = view.x;
                for (int c = firstColumn; SheetRange.NextCrossing(merges, false, r, c, out int start, out int end); c = end + 1)
                {
                    PlaceLine(left, bottom - hairline, origin.X + grid.ColumnLeft(start) - left, hairline);
                    left = origin.X + grid.ColumnLeft(end + 1);
                }
                PlaceLine(left, bottom - hairline, view.x + lineLength - left, hairline);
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
            if (!grid.isPaper && editor.IsFound(r, c, out bool isPicked)) (isPicked ? foundPicked : found).Next().Arrange(cell);

            if (page.filter != null && page.filter.IsHeader(r, c) && !grid.IsBare)
                cell.width -= PlaceAtEnd(funnels.Next(new FunnelPart(page.filter.ConditionOn(c) != null)), cell);
            if (!grid.isPaper && editor.editing && r == editor.editRow && c == editor.editColumn) return;
            if (format.isFindable && !grid.IsBare) cell.width -= PlaceAtEnd(findable.Next(), cell);

            SheetValue value = SheetBook.calc.Value(page, r, c);
            string? text = value.Display(format.number);
            if (string.IsNullOrEmpty(text)) return;
            if (editor.bare && !grid.isPaper && text == SheetFormula.reference) text = SheetFormula.skipped;

            TextPart part = new TextPart(text, isBold: format.bold, fontName: format.font ?? "default", fontSize: grid.SizeOf(in format));
            PlaceCell(cells.Next(in part), cell, value.kind == SheetValueKind.Number);
        }

        // The lines on a cell's sides, over the grid's own; none inside the merge it is in.
        private void ArrangeBorders(in SheetBorders drawn, int r, int c, in SheetRange merge)
        {
            // a sheet of paper cuts off what is before its first cell, as the grid does before A1
            int firstRow = grid.isPaper ? inView.top : 0;
            int firstColumn = grid.isPaper ? inView.left : 0;
            LayoutRect cell = RectOf(new SheetRange(r, c, r, c));
            float left = UIScaling.Snap(this, cell.x);
            float top = UIScaling.Snap(this, cell.y);
            float right = UIScaling.Snap(this, cell.Right);
            float bottom = UIScaling.Snap(this, cell.Bottom);

            if (drawn.top != SheetLine.None && r == merge.top)
            {
                float width = WidthOf(drawn.top);
                borders.Next().Arrange(new LayoutRect(left, r == firstRow ? top : top - width, right - left, width));
            }
            if (drawn.bottom != SheetLine.None && r == merge.bottom)
            {
                float width = WidthOf(drawn.bottom);
                borders.Next().Arrange(new LayoutRect(left, bottom - width, right - left, width));
            }
            if (drawn.left != SheetLine.None && c == merge.left)
            {
                float width = WidthOf(drawn.left);
                float corner = drawn.top != SheetLine.None && r > firstRow ? WidthOf(drawn.top) : 0f;
                borders.Next().Arrange(new LayoutRect(c == firstColumn ? left : left - width, top - corner, width, bottom - top + corner));
            }
            if (drawn.right != SheetLine.None && c == merge.right)
            {
                float width = WidthOf(drawn.right);
                float corner = drawn.top != SheetLine.None && r > firstRow ? WidthOf(drawn.top) : 0f;
                borders.Next().Arrange(new LayoutRect(right - width, top - corner, width, bottom - top + corner));
            }
        }

        private float WidthOf(SheetLine line) => UIScaling.Hairline(this, (line == SheetLine.Thick ? grid.thickBorderWidth : grid.borderWidth) * grid.BorderScale);

        // A mark at the end of a cell; what it takes of the cell's width.
        private static float PlaceAtEnd(Control mark, LayoutRect cell)
        {
            Vector2 size = mark.Measure(unbounded);
            float room = size.X + mark.margin.right;
            mark.Arrange(new LayoutRect(cell.Right - room, cell.y + (cell.height - size.Y) * 0.5f, size.X, size.Y));
            return room;
        }

        // Shaded range and outlined active cell.
        private void ArrangeSelection()
        {
            if (grid.IsBare)
            {
                selection.Arrange(new LayoutRect(arrangedRect.x, arrangedRect.y, 0f, 0f));
                return;
            }

            SheetRange range = editor.Range();
            SheetRange picked = editor.Active();
            selection.Arrange(range != picked ? RectOf(in range) : LayoutRect.Empty);

            LayoutRect cell = RectOf(in picked);
            float left = UIScaling.Snap(this, cell.x);
            float top = UIScaling.Snap(this, cell.y);
            LayoutRect active = new LayoutRect(left, top, UIScaling.Snap(this, cell.Right) - left, UIScaling.Snap(this, cell.Bottom) - top);
            outline.PlaceOutline(active, UIScaling.Hairline(this, grid.outlineWidth));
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
    }
}
