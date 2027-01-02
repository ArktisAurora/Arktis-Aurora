using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Notes;
using Silk.NET.GLFW;
using System.Numerics;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Document
{
    public enum TableRule { None, Plain, Double, Heavy, Light, Cmid }

    [Flags]
    public enum RuleTrim { None = 0, Left = 1, Right = 2, Both = 3 }

    // a cell's rules along its top and bottom edges; widths px, 0 = the kind's own
    public struct CellRules
    {
        public TableRule above;
        public TableRule below;
        public float aboveWidth;
        public float belowWidth;
        public RuleTrim aboveTrim;
        public RuleTrim belowTrim;
    }

    // LaTeX's rule measures: \arrayrulewidth and \doublerulesep in pt; booktabs rule widths and \cmidrulekern in em, rule seps in ex.
    internal static class TableRules
    {
        internal const float pxPerPt = 96f / 72.27f;
        internal const float arrayRule = 0.4f;
        internal const float doubleRuleSep = 2f;
        internal const float heavyRule = 0.08f;
        internal const float lightRule = 0.05f;
        internal const float cmidRule = 0.03f;
        internal const float cmidRuleKern = 0.5f;
        internal const float aboveRuleSep = 0.4f;
        internal const float belowRuleSep = 0.65f;
        internal const float exPerEm = 0.430555f;
    }

    // A table in a note: fixed-width columns of cells, each cell a stack of blocks.
    [A_XSDType("DocumentTable", "UI")]
    public class TableControl : GridListControl
    {
        // the table this control shows, and the model cell behind each view cell
        public readonly NoteTable model;
        private readonly Dictionary<StackPanelControl, NoteCell> cellOf = new Dictionary<StackPanelControl, NoteCell>();

        // how many rows a cell covers, for those over more than one
        private readonly Dictionary<StackPanelControl, int> rowSpans = new Dictionary<StackPanelControl, int>();

        // column widths in design pixels, before zoom
        public float[] widths => model.widths;

        // cell borders, laid over the cells
        public bool showBorders { get => model.showBorders; set => model.showBorders = value; }
        private readonly PartsControl borders;

        // the gap above the table, px; null takes the layout's block spacing
        public float? spaceBefore { get => model.spaceBefore; set => model.spaceBefore = value; }
        public float shrinkBefore { get => model.shrinkBefore; set => model.shrinkBefore = value; }

        // where a table narrower than the note sits; Justify is Left
        public TextAlignment alignment { get => model.alignment; set => model.alignment = value; }

        // LaTeX rules: along cell tops and bottoms, down column edges; drawn whether or not the borders are
        public TableRule[] leftRules => model.leftRules;
        public TableRule[] rightRules => model.rightRules;
        private readonly PartsControl ruleLines;

        // the cell inset across and down, px; null = cellInset all round
        public Vector2? cellPadding { get => model.cellPadding; set => model.cellPadding = value; }

        // a break before the table, and the float it is part of; null in the flow
        public PageBreak pageBreak { get => model.pageBreak; set => model.pageBreak = value; }
        public PageInsert? insert { get => model.insert; set => model.insert = value; }

        // column edges, one per column, over the borders
        private readonly List<ColumnGrip> grips = new List<ColumnGrip>();

        // column resize in progress
        private int resizeColumn = -1;
        private float resizeGrab;
        private float resizeWidth;
        private XElement? resizeBefore;

        private float zoom = 1f;
        private float stretch = 1f;

        // written sizes, in Table.ui.axml
        [A_XSDElementProperty("CellInset", "UI", "Space round a cell's text where the note says none, in pixels.")]
        public float cellInset;
        [A_XSDElementProperty("BorderWidth", "UI", "Width of the cells' borders in pixels.")]
        public float borderWidth;
        [A_XSDElementProperty("GripSize", "UI", "Width of the strip on a column's edge that a press drags it by, in pixels.")]
        public float gripSize;
        [A_XSDElementProperty("MinColumnWidth", "UI", "Narrowest a column can be dragged, in pixels.")]
        public float minColumnWidth;

        public TableControl(NoteTable model)
        {
            this.model = model;
            foreach (float width in widths)
                columnDefinitions.Add(new ColumnDefinition { sizeMode = GridSizeMode.Fixed, value = width });
            StackPanelControl[] latest = new StackPanelControl[widths.Length];
            foreach (NoteCell[] row in model.rows)
                AddRow(row, latest);
            foreach ((StackPanelControl cell, int span) in rowSpans)
                SetRowSpan(cell, span);

            // after the cells, so the lines are drawn over them
            ParseXML("table", this);
            borders = (PartsControl)FindByName("DocumentTable.Borders");
            ruleLines = (PartsControl)FindByName("DocumentTable.Rules");
            ApplyInsets();
        }

        // Its lines are no cells.
        public override void AddChild(Entity entity)
        {
            if (entity is not PartsControl parts)
            {
                base.AddChild(entity);
                return;
            }
            parts.parent = this;
            children.Add(parts);
            MarkTreeOrderDirty();
        }

        // Appends a view row over a model row, one cell per model cell; a continued cell grows the one above it, which
        // latest holds by the column it starts at.
        private void AddRow(NoteCell[] cells, StackPanelControl[] latest)
        {
            int row = rowDefinitions.Count;
            rowDefinitions.Add(new RowDefinition { sizeMode = GridSizeMode.Auto });

            int c = 0;
            foreach (NoteCell source in cells)
            {
                if (source.continues)
                {
                    rowSpans[latest[c]] = row - latest[c].gridRow + 1;
                    c += source.span;
                    continue;
                }

                StackPanelControl cell = new StackPanelControl
                {
                    gridRow = (short)row,
                    gridColumn = (short)c
                };
                latest[c] = cell;
                c += source.span;

                foreach (NoteBlock note in source.blocks)
                {
                    BlockControl block = new BlockControl(note);
                    block.StartEffects();
                    cell.AddChild(block);
                }
                AddChild(cell);
                cellOf[cell] = source;
                if (source.span > 1) SetColumnSpan(cell, source.span);
            }
        }

        // The table inside the sideways scroller a note holds it in.
        public ScrollableControl Hosted()
        {
            ScrollableControl viewport = new ScrollableControl { scrollDirection = ScrollDirection.Horizontal };
            viewport.AddChild(this);
            return viewport;
        }

        public int RowCount => rowDefinitions.Count;

        // A cell's blocks by grid position; a place inside a span gives the spanning cell's.
        internal List<BlockControl> CellBlocks(int row, int column) =>
            CellAt(row, column).children.OfType<BlockControl>().ToList();

        // The cell covering a grid position.
        internal StackPanelControl CellAt(int row, int column)
        {
            foreach (Entity child in children)
                if (child is StackPanelControl cell && cell.gridRow <= row && row < cell.gridRow + RowSpan(cell)
                    && cell.gridColumn <= column && column < cell.gridColumn + cellOf[cell].span) return cell;

            throw new ArgumentOutOfRangeException(nameof(row), $"no cell at row {row}, column {column}");
        }

        // Rows a cell covers.
        internal int RowSpan(StackPanelControl cell) => rowSpans.TryGetValue(cell, out int span) ? span : 1;

        // Cells in reading order.
        public List<StackPanelControl> Cells()
        {
            List<StackPanelControl> cells = new List<StackPanelControl>();
            foreach (Entity child in children)
                if (child is StackPanelControl cell) cells.Add(cell);

            return cells;
        }

        // Every cell's blocks in reading order, appended to a document's flat block list.
        internal void AppendBlocks(List<BlockControl> into)
        {
            foreach (Entity child in children)
            {
                if (child is not StackPanelControl cell) continue;

                foreach (Entity entry in cell.children)
                    if (entry is BlockControl block) into.Add(block);
            }
        }

        // First block of the cell after or before the one holding from; null past either end.
        internal BlockControl? StepCell(BlockControl from, int direction)
        {
            List<StackPanelControl> cells = Cells();

            int index = cells.IndexOf(from.parent as StackPanelControl);
            int next = index + direction;
            if (index < 0 || next < 0 || next >= cells.Count) return null;

            foreach (Entity entry in cells[next].children)
                if (entry is BlockControl block) return block;

            return null;
        }

        // The last block starting at or above a point in the cell holding it; null outside every cell.
        internal BlockControl? BlockAt(Vector2 point)
        {
            foreach (Entity child in children)
            {
                if (child is not StackPanelControl cell || !Box(cell).Contains(point)) continue;

                BlockControl? found = null;
                foreach (Entity entry in cell.children)
                {
                    if (entry is not BlockControl block) continue;
                    if (found == null || block.arrangedRect.y <= point.Y) found = block;
                }
                return found;
            }
            return null;
        }

        internal void SetZoom(float value, float widen)
        {
            bool changed = zoom != value;
            if (changed || stretch != widen)
            {
                zoom = value;
                stretch = widen;
                float scale = zoom * stretch;
                for (int c = 0; c < widths.Length; c++)
                    columnDefinitions[c].value = widths[c] * scale;
                InvalidateLayout();
            }

            foreach (Entity child in children)
            {
                if (child is not StackPanelControl cell) continue;

                foreach (Entity entry in cell.children)
                    if (entry is BlockControl block) block.SetZoom(zoom);
            }
            if (changed) ApplyInsets();
        }

        public void ApplyLayout(DocumentLayout layout)
        {
            foreach (Entity child in children)
            {
                if (child is not StackPanelControl cell) continue;

                foreach (Entity entry in cell.children)
                    if (entry is BlockControl block) block.ApplyLayout(layout);
            }
            ApplyInsets();
        }

        // Each cell's inset: the padding, plus the room its row's rules and their gaps take.
        public void ApplyInsets()
        {
            Vector2 pad = (cellPadding ?? new Vector2(cellInset)) * zoom;
            List<StackPanelControl> cells = Cells();
            float[] top = new float[rowDefinitions.Count];
            float[] bottom = new float[rowDefinitions.Count];
            foreach (StackPanelControl cell in cells)
            {
                if (cellOf[cell].rules is not CellRules r) continue;
                float em = Em(cell);
                int row = cell.gridRow;
                if (r.above != TableRule.None)
                {
                    top[row] = MathF.Max(top[row], Band(r.above, r.aboveWidth, em) + Gap(r.above, TableRules.belowRuleSep, em));
                    if (row > 0) bottom[row - 1] = MathF.Max(bottom[row - 1], Gap(r.above, TableRules.aboveRuleSep, em));
                }
                int last = row + RowSpan(cell) - 1;
                if (r.below != TableRule.None)
                    bottom[last] = MathF.Max(bottom[last], Gap(r.below, TableRules.aboveRuleSep, em) + Band(r.below, r.belowWidth, em));
            }

            foreach (StackPanelControl cell in cells)
                cell.margin = new Thickness(pad.Y + top[cell.gridRow], pad.X, pad.Y + bottom[cell.gridRow + RowSpan(cell) - 1], pad.X);
        }

        // The cell's type size, zoomed.
        private float Em(StackPanelControl cell)
        {
            foreach (Entity entry in cell.children)
                if (entry is BlockControl block) return block.fontSize * zoom;
            return 0f;
        }

        // One line of a rule, px, never under 1.
        private float Line(TableRule kind, float width, float em) => MathF.Max(1f, width > 0f ? width * zoom : kind switch
        {
            TableRule.Heavy => TableRules.heavyRule * em,
            TableRule.Light => TableRules.lightRule * em,
            TableRule.Cmid => TableRules.cmidRule * em,
            _ => TableRules.arrayRule * TableRules.pxPerPt * zoom
        });

        // The height a rule takes: one line, or two and the gap between.
        private float Band(TableRule kind, float width, float em) =>
            kind == TableRule.Double ? 2f * Line(kind, width, em) + TableRules.doubleRuleSep * TableRules.pxPerPt * zoom : Line(kind, width, em);

        // A booktabs rule's sep, ex; none for \hline.
        private static float Gap(TableRule kind, float ex, float em) =>
            kind is TableRule.Heavy or TableRule.Light or TableRule.Cmid ? ex * TableRules.exPerEm * em : 0f;

        #region ---- pages ----
        // The height that has to fit for the table to start on a page: its first row, with those merged into it.
        internal float FirstRowHeight(PageBands bands)
        {
            if (rowDefinitions.Count == 0) return 0f;

            LastMerged(0, out float height);
            return height <= bands.height ? height : rowDefinitions[0].resolvedSize;
        }

        // The last of the rows that merged cells tie to this one, and the height of them all.
        private int LastMerged(int row, out float height)
        {
            height = rowDefinitions[row].resolvedSize;
            while (row + 1 < rowDefinitions.Count && ContinuesInto(row + 1))
                height += rowDefinitions[++row].resolvedSize;
            return row;
        }

        // Whether a cell from above reaches into a row.
        private bool ContinuesInto(int row)
        {
            NoteCell[] cells = model.rows[row];
            for (int i = 0; i < cells.Length; i++)
                if (cells[i].continues) return true;
            return false;
        }

        internal float Axis => model.axis * zoom;

        // How far the table rises above the baseline of the line it is centred on, as TeX's \vcenter.
        internal float AboveAxis()
        {
            float height = 0f;
            for (int r = 0; r < rowDefinitions.Count; r++)
                height += rowDefinitions[r].resolvedSize;
            return height * 0.5f + Axis;
        }

        // Pushes each row that would cross a page break to the next page, through the gap above it, merged rows together
        // when a page holds them; returns the table's height.
        internal float Paginate(float top, PageBands bands, PageSpace? space = null)
        {
            float y = top;
            for (int r = 0; r < rowDefinitions.Count;)
            {
                int first = r;
                int last = LastMerged(r, out float together);
                bool isWhole = together <= bands.height;
                for (; r <= last; r++)
                {
                    if (r > 0)
                    {
                        float height = isWhole ? together : rowDefinitions[r].resolvedSize;
                        float pushed = isWhole && r > first ? y : space?.Push(bands, y, height) ?? bands.Push(y, height);
                        rowDefinitions[r - 1].gapAfter = pushed - y;
                        y = pushed;
                    }
                    y += rowDefinitions[r].resolvedSize;
                }
            }

            if (rowDefinitions.Count > 0) rowDefinitions[^1].gapAfter = 0f;
            return y - top;
        }
        #endregion

        #region ---- layout ----
        // Measures without page gaps; Paginate sets them after.
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            foreach (RowDefinition row in rowDefinitions)
                row.gapAfter = 0f;

            Vector2 desired = base.MeasureCore(availableSize);
            borders.Measure(availableSize);
            ruleLines.Measure(availableSize);
            foreach (ColumnGrip grip in grips)
                grip.Measure(availableSize);

            return desired;
        }

        // Moves the columns across the slot by the alignment.
        protected override void ArrangeCore(LayoutRect finalRect)
        {
            float slack = finalRect.width - arrange.desired.X;
            if (slack > 0f && alignment is TextAlignment.Center or TextAlignment.Right)
                finalRect = new LayoutRect(finalRect.x + (alignment == TextAlignment.Center ? slack * 0.5f : slack), finalRect.y,
                    arrange.desired.X, finalRect.height);
            else if (model.indent > 0f)
                finalRect = new LayoutRect(finalRect.x + model.indent * zoom, finalRect.y, arrange.desired.X, finalRect.height);
            base.ArrangeCore(finalRect);
            ArrangeBorders();
            ArrangeRules();
            ArrangeGrips();
        }

        // Cell rules across each cell, trimmed by \cmidrulekern; column rules down each run of rows a page gap does not split.
        private void ArrangeRules()
        {
            ruleLines.Arrange(arrangedRect);
            List<LayoutRect> across = new List<LayoutRect>();
            foreach (StackPanelControl cell in Cells())
            {
                if (cellOf[cell].rules is not CellRules r) continue;
                LayoutRect box = Box(cell);
                float em = Em(cell);
                if (r.above != TableRule.None)
                    Across(across, box, box.y, r.above, r.aboveWidth, r.aboveTrim, em);
                if (r.below != TableRule.None)
                    Across(across, box, box.Bottom - Band(r.below, r.belowWidth, em), r.below, r.belowWidth, r.belowTrim, em);
            }
            foreach (LayoutRect line in across)
                ruleLines.Next().Arrange(line);

            LayoutRect rect = arrangedRect;
            float x = rect.x + padding.left;
            for (int c = 0; c < widths.Length; c++)
            {
                float right = x + columnDefinitions[c].resolvedSize;
                if (leftRules[c] != TableRule.None) Down(x, false, leftRules[c]);
                if (rightRules[c] != TableRule.None) Down(right, true, rightRules[c]);
                x = right + columnDefinitions[c].gapAfter;
            }
            ruleLines.Settle(arrangedRect);
        }

        private void Across(List<LayoutRect> into, LayoutRect box, float y, TableRule kind, float width, RuleTrim trim, float em)
        {
            float kern = TableRules.cmidRuleKern * em;
            float left = box.x + ((trim & RuleTrim.Left) != 0 ? kern : 0f);
            float right = box.Right - ((trim & RuleTrim.Right) != 0 ? kern : 0f);
            float line = Line(kind, width, em);
            Join(into, new LayoutRect(left, y, right - left, line));
            if (kind == TableRule.Double)
                Join(into, new LayoutRect(left, y + line + TableRules.doubleRuleSep * TableRules.pxPerPt * zoom, right - left, line));
        }

        // Extends a line this one continues, so neighbouring cells' rules draw as one.
        private static void Join(List<LayoutRect> into, LayoutRect line)
        {
            for (int i = 0; i < into.Count; i++)
            {
                LayoutRect had = into[i];
                if (had.y != line.y || had.height != line.height || MathF.Abs(had.Right - line.x) > 0.01f) continue;
                into[i] = new LayoutRect(had.x, had.y, line.Right - had.x, had.height);
                return;
            }
            into.Add(line);
        }

        // A column rule at edge x, inside the table: rightward from a left edge, leftward from a right one.
        private void Down(float x, bool fromRight, TableRule kind)
        {
            float line = Line(kind, 0f, 0f);
            float band = Band(kind, 0f, 0f);
            float start = fromRight ? x - band : x;
            float y = arrangedRect.y;
            for (int r = 0; r < rowDefinitions.Count; r++)
            {
                float top = y;
                while (r < rowDefinitions.Count - 1 && rowDefinitions[r].gapAfter <= 0.5f)
                    y += rowDefinitions[r++].resolvedSize;
                y += rowDefinitions[r].resolvedSize;
                ruleLines.Next().Arrange(new LayoutRect(start, top, line, y - top));
                if (kind == TableRule.Double)
                    ruleLines.Next().Arrange(new LayoutRect(start + band - line, top, line, y - top));
                y += rowDefinitions[r].gapAfter;
            }
        }

        // A grip centred on each column's right edge, the table's full height.
        private void ArrangeGrips()
        {
            List<StackPanelControl> cells = Cells();
            LayoutRect rect = arrangedRect;
            for (int c = 0; c < widths.Length && c < cells.Count; c++)
                Grip(c).Arrange(new LayoutRect(Box(cells[c]).Right - gripSize * 0.5f, rect.y, gripSize, rect.height));
        }

        private ColumnGrip Grip(int column)
        {
            while (grips.Count <= column)
            {
                ColumnGrip grip = new ColumnGrip(this, grips.Count);
                grip.parent = this;
                children.Add(grip);
                grips.Add(grip);
                MarkTreeOrderDirty();
                grip.Measure(arrange.measuredOffer);
            }
            return grips[column];
        }

        // Top and left on every cell, right on the last column, bottom where no row follows directly.
        private void ArrangeBorders()
        {
            borders.Arrange(arrangedRect);
            List<StackPanelControl> cells = showBorders ? Cells() : new List<StackPanelControl>();

            for (int i = 0; i < cells.Count; i++)
            {
                LayoutRect box = Box(cells[i]);
                int last = cells[i].gridRow + RowSpan(cells[i]) - 1;
                bool lastColumn = cells[i].gridColumn + ColumnSpan(cells[i]) == widths.Length;

                // a cell over a page gap has a box on each page
                float top = box.y;
                float y = box.y;
                for (int r = cells[i].gridRow; r < last; r++)
                {
                    y += rowDefinitions[r].resolvedSize;
                    if (rowDefinitions[r].gapAfter <= 0.5f) continue;

                    Border(new LayoutRect(box.x, top, box.width, y - top), lastColumn, true);
                    top = y += rowDefinitions[r].gapAfter;
                }
                Border(new LayoutRect(box.x, top, box.width, box.Bottom - top), lastColumn,
                    last == rowDefinitions.Count - 1 || rowDefinitions[last].gapAfter > 0.5f);
            }
            borders.Settle(arrangedRect);
        }

        private void Border(LayoutRect box, bool isRight, bool isBottom)
        {
            borders.Next().Arrange(new LayoutRect(box.x, box.y, box.width, borderWidth));
            borders.Next().Arrange(new LayoutRect(box.x, box.y, borderWidth, box.height));
            if (isRight) borders.Next().Arrange(new LayoutRect(box.Right - borderWidth, box.y, borderWidth, box.height));
            if (isBottom) borders.Next().Arrange(new LayoutRect(box.x, box.Bottom - borderWidth, box.width, borderWidth));
        }

        // A cell's rect with its inset added back.
        private static LayoutRect Box(StackPanelControl cell)
        {
            LayoutRect r = cell.arrangedRect;
            Thickness m = cell.margin;
            return new LayoutRect(r.x - m.left, r.y - m.top, r.width + m.totalHorizontal, r.height + m.totalVertical);
        }
        #endregion

        #region ---- column resize ----
        private void BeginResize(int column, float x)
        {
            if (parent?.parent is not DocumentControl { readOnly: false }) return;

            resizeColumn = column;
            resizeGrab = x;
            resizeWidth = widths[column];
            resizeBefore = DocumentXml.WriteTable(model);
        }

        // Sized from where the grab started, in design pixels.
        private void Resize(float x)
        {
            if (resizeColumn < 0) return;

            float width = MathF.Max(minColumnWidth, MathF.Round(resizeWidth + (x - resizeGrab) / (zoom * stretch)));
            if (width == widths[resizeColumn]) return;

            widths[resizeColumn] = width;
            columnDefinitions[resizeColumn].value = width * zoom * stretch;
            InvalidateLayout();
        }

        private void EndResize()
        {
            if (resizeColumn < 0) return;

            bool changed = widths[resizeColumn] != resizeWidth;
            resizeColumn = -1;
            if (changed) model.dirty = true;
            if (changed && parent?.parent is DocumentControl document) document.RecordTableResize(this, resizeBefore!);
            resizeBefore = null;
        }

        // The draggable right edge of one column; there is nothing to see.
        private sealed class ColumnGrip : PanelControl
        {
            private readonly TableControl table;
            private readonly int column;

            internal ColumnGrip(TableControl table, int column)
            {
                this.table = table;
                this.column = column;
            }

            internal override void Emit(float z) { }

            public override bool OnPointerEnter(PointerEvent e)
            {
                UIEngine.WindowOf(this)?.os.ChangeCursor(CursorShape.HResize);
                return base.OnPointerEnter(e);
            }

            public override bool OnPointerExit(PointerEvent e)
            {
                UIEngine.WindowOf(this)?.os.ChangeCursor(CursorShape.Arrow);
                return base.OnPointerExit(e);
            }

            public override bool OnPointerPress(PointerEvent e)
            {
                table.BeginResize(column, e.point.X);
                StartDrag();
                return true;
            }

            public override void OnDrag(PointerEvent e)
            {
                table.Resize(e.point.X);
                base.OnDrag(e);
            }

            public override void OnDragStop(bool accepted)
            {
                table.EndResize();
                base.OnDragStop(accepted);
            }
        }
        #endregion
    }
}
