using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;
using System.Numerics;

namespace ArctisAurora.Core.UI.Notes
{
    // A note's drawn figure: its options over the drawing, which shows the marks of the one picked.
    [A_XSDType("Figure", "UI")]
    public sealed class FigureControl : ContainerControl
    {
        // One square of a matrix.
        private readonly struct CellPart
        {
            public readonly string color;
            public readonly float alpha;

            public CellPart(string color, float alpha)
            {
                this.color = color;
                this.alpha = alpha;
            }
        }

        private static readonly Vector2 unbounded = new Vector2(float.MaxValue, float.MaxValue);

        // sizes at 100% zoom
        [A_XSDElementProperty("OptionsGap", "UI", "Space between the options and the drawing, in pixels.")]
        public float optionsGap;
        [A_XSDElementProperty("LineWidth", "UI", "Width of the grid lines and the arrows' shafts, in pixels.")]
        public float lineWidth;

        public readonly NoteFigure note;

        // what it draws, in Figure.ui.axml
        private readonly SwitchControl options;
        private readonly PartsControl cells;
        private readonly PartsControl lines;
        private readonly PartsControl shafts;
        private readonly PartsControl heads;
        private readonly PartsControl captions;

        private float zoom = 1f;

        // The option shown.
        public int picked { get; private set; }

        public FigureControl(NoteFigure note)
        {
            this.note = note;
            ParseXML("figure", this);
            options = (SwitchControl)FindByName("Figure.Options");
            cells = (PartsControl)FindByName("Figure.Cells");
            lines = (PartsControl)FindByName("Figure.Lines");
            shafts = (PartsControl)FindByName("Figure.Shafts");
            heads = (PartsControl)FindByName("Figure.Heads");
            captions = (PartsControl)FindByName("Figure.Captions");

            picked = note.selected;
            options.options = note.options;
            options.selected = picked;
            options.onChanged = Pick;
            if (note.options.Length == 0) options.Hide();
        }

        // Leaves the options out, for a figure that is printed.
        public void HideOptions() => options.Hide();

        #region ---- switching ----
        // Shows an option here and in every figure of the note in the same group that has it.
        private void Pick(int option)
        {
            Take(option);
            if (note.group == null || parent == null) return;

            string name = note.options[option];
            List<Entity> siblings = parent.children;
            for (int i = 0; i < siblings.Count; i++)
            {
                if (siblings[i] is not FigureControl other || other == this || other.note.group != note.group) continue;

                int same = Array.IndexOf(other.note.options, name);
                if (same < 0) continue;
                other.options.selected = same;
                other.Take(same);
            }
        }

        private void Take(int option)
        {
            picked = option;
            InvalidateArrange();
        }
        #endregion

        #region ---- layout ----
        internal void SetZoom(float value)
        {
            if (value == zoom) return;

            for (int i = 0; i < children.Count; i++)
                ((Control)children[i]).ScaleBy(value / zoom);
            zoom = value;
        }

        // Height of the options and the gap under them.
        private float DrawingTop => options.hidden ? 0f : options.DesiredSize.Y + optionsGap * zoom;

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            for (int i = 0; i < children.Count; i++)
                ((Control)children[i]).Measure(unbounded);
            arrange.desired = new Vector2(availableSize.X, DrawingTop + note.height * zoom);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Arrange(finalRect);

            Vector2 size = options.DesiredSize;
            if (!options.hidden) options.Arrange(new LayoutRect(finalRect.x, finalRect.y, size.X, size.Y));

            float left = finalRect.x;
            float top = finalRect.y + DrawingTop;
            uint shown = 1u << picked;
            ArrangeCells(left, top, shown);
            ArrangeLines(left, top);
            ArrangeArrows(left, top, shown);
            ArrangeCaptions(left, top, shown);

            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Settle(finalRect);
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }

        private void ArrangeCells(float left, float top, uint shown)
        {
            FigureCell[] all = note.cells;
            for (int i = 0; i < all.Length; i++)
            {
                ref readonly FigureCell cell = ref all[i];
                if ((cell.options & shown) == 0) continue;

                float side = cell.side * zoom;
                cells.Next(new CellPart(cell.color, cell.alpha)).Arrange(new LayoutRect(left + cell.x * zoom, top + cell.y * zoom, side, side));
            }
        }

        private void ArrangeLines(float left, float top)
        {
            float hairline = UIScaling.Hairline(this, lineWidth);
            FigureGrid[] all = note.grids;
            for (int i = 0; i < all.Length; i++)
            {
                ref readonly FigureGrid grid = ref all[i];
                float side = grid.side * zoom;
                float x = left + grid.x * zoom;
                float y = top + grid.y * zoom;
                float width = grid.columns * side + hairline;
                float height = grid.rows * side + hairline;
                for (int row = 0; row <= grid.rows; row++)
                    lines.Next().Arrange(new LayoutRect(x, UIScaling.Snap(this, y + row * side), width, hairline));
                for (int column = 0; column <= grid.columns; column++)
                    lines.Next().Arrange(new LayoutRect(UIScaling.Snap(this, x + column * side), y, hairline, height));
            }
        }

        private void ArrangeArrows(float left, float top, uint shown)
        {
            float hairline = UIScaling.Hairline(this, lineWidth);
            FigureArrow[] all = note.arrows;
            for (int i = 0; i < all.Length; i++)
            {
                ref readonly FigureArrow arrow = ref all[i];
                if ((arrow.options & shown) == 0) continue;

                float x = left + arrow.x * zoom;
                float y = top + arrow.y * zoom;
                float width = arrow.width * zoom;
                Control head = heads.Next();
                Vector2 box = head.DesiredSize;
                shafts.Next().Arrange(new LayoutRect(x, UIScaling.Snap(this, y), width - box.X * 0.5f, hairline));
                head.Arrange(new LayoutRect(x + width - box.X, y - box.Y * 0.5f, box.X, box.Y));
            }
        }

        private void ArrangeCaptions(float left, float top, uint shown)
        {
            FigureCaption[] all = note.captions;
            for (int i = 0; i < all.Length; i++)
            {
                ref readonly FigureCaption caption = ref all[i];
                if ((caption.options & shown) == 0) continue;

                Control label = captions.Next(new TextPart(caption.text, isBold: caption.isBold));
                Vector2 box = label.Measure(unbounded);
                float before = caption.alignment == TextAlignment.Center ? box.X * 0.5f : caption.alignment == TextAlignment.Right ? box.X : 0f;
                label.Arrange(new LayoutRect(left + caption.x * zoom - before, top + caption.y * zoom - box.Y * 0.5f, box.X, box.Y));
            }
        }
        #endregion
    }
}
