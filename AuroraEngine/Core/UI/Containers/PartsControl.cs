using ArctisAurora.Core.Registry;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers
{
    // A part painted in a colour that comes from the user's file.
    public readonly struct ColorPart
    {
        public readonly string color;

        public ColorPart(string color)
        {
            this.color = color;
        }
    }

    // A part that shows a line of text.
    public readonly struct TextPart
    {
        public readonly string text;
        public readonly PaletteRole ink;
        public readonly bool isBold;

        // the user's font and size, from their file
        public readonly string fontName;
        public readonly float fontSize;

        public TextPart(string text, PaletteRole ink = PaletteRole.Ink, bool isBold = false, string fontName = "default", float fontSize = 0f)
        {
            this.text = text;
            this.ink = ink;
            this.isBold = isBold;
            this.fontName = fontName;
            this.fontSize = fontSize;
        }
    }

    // Parts its <Template>s make, handed out one by one to the control it is in, which places them. What a pass
    // does not take is hidden, and taken again by a later one.
    [A_XSDType("Parts", "UI")]
    public sealed class PartsControl : ContainerControl
    {
        // one template's parts and the controls in them its items fill
        private struct Pool
        {
            public Control[] roots;
            public Control[] bound;
            public int count;
            public int taken;
        }

        private static readonly Vector2 unbounded = new Vector2(float.MaxValue, float.MaxValue);

        // by template
        private Pool[] pools = Array.Empty<Pool>();

        public PartsControl() => hitTestable = false;

        #region ---- handing out ----
        // The next part of a list whose template takes nothing from an item.
        public Control Next() => Take(0, out _);

        // The next part of the first template that takes the item, filled with it.
        public Control Next<T>(in T item) where T : struct
        {
            ItemTemplate[] templates = items!.templates;
            for (int i = 0; i < templates.Length; i++)
            {
                if (templates[i].Test<T>(name) is ItemTest<T> takes && !takes(in item)) continue;

                Control part = Take(i, out int first);
                templates[i].Writer<T>(name)(pools[i].bound, first, in item);
                return part;
            }
            throw new Exception($"No <Template> in '{name}' takes the {typeof(T).Name}.");
        }

        // Hands out from the first part again.
        public void Restart()
        {
            Pool[] pools = this.pools;
            for (int i = 0; i < pools.Length; i++)
                pools[i].taken = 0;
        }

        // Hides the parts this pass did not take and ends it.
        public void Settle(LayoutRect rect)
        {
            LayoutRect nowhere = new LayoutRect(rect.x, rect.y, 0f, 0f);
            Pool[] pools = this.pools;
            for (int i = 0; i < pools.Length; i++)
            {
                for (int k = pools[i].taken; k < pools[i].count; k++)
                    pools[i].roots[k].Arrange(nowhere);
                pools[i].taken = 0;
            }
            SetFlag(ArrangeFlags.ArrangeDirty, true);
            Arrange(rect);
        }

        // A template's next part, made when every one it has is taken; its bound controls start at first.
        private Control Take(int template, out int first)
        {
            ItemList list = items!;
            if (pools.Length == 0) pools = new Pool[list.templates.Length];

            ItemTemplate made = list.templates[template];
            ref Pool pool = ref pools[template];
            first = pool.taken * made.BoundCount;
            if (pool.taken < pool.count) return pool.roots[pool.taken++];

            if (pool.roots == null)
            {
                pool.roots = new Control[4];
                pool.bound = new Control[4 * made.BoundCount];
            }
            else if (pool.count == pool.roots.Length)
            {
                Array.Resize(ref pool.roots, pool.count * 2);
                Array.Resize(ref pool.bound, pool.count * 2 * made.BoundCount);
            }

            Control part = made.Build(pool.bound, first);
            if (list.scale != 1f) part.ScaleBy(list.scale);
            pool.roots[pool.count++] = part;
            pool.taken++;
            part.parent = this;
            children.Add(part);
            MarkTreeOrderDirty();
            part.Measure(unbounded);
            return part;
        }
        #endregion

        #region ---- placing ----
        // Text at the start of a cell inside its own margin, centred down it and cut to it.
        internal static void PlaceStart(Control label, LayoutRect cell)
        {
            label.Measure(unbounded);
            Vector2 size = label.DesiredSize;
            Thickness margin = label.margin;
            float room = MathF.Max(0f, cell.width - margin.totalHorizontal);
            label.Arrange(new LayoutRect(cell.x + margin.left, cell.y + (cell.height - size.Y) * 0.5f, MathF.Min(size.X, room), size.Y));
        }

        // Text at the top of a cell inside its own margin and cut to the cell's width.
        public static void PlaceTop(Control label, LayoutRect cell)
        {
            label.Measure(unbounded);
            Thickness margin = label.margin;
            label.Arrange(new LayoutRect(cell.x + margin.left, cell.y + margin.top, MathF.Max(0f, cell.width - margin.totalHorizontal), label.DesiredSize.Y));
        }

        // Text in the middle of a cell and cut to it.
        internal static void PlaceCentred(Control label, LayoutRect cell)
        {
            label.Measure(unbounded);
            Vector2 size = label.DesiredSize;
            float width = MathF.Min(size.X, cell.width);
            label.Arrange(new LayoutRect(cell.x + (cell.width - width) * 0.5f, cell.y + (cell.height - size.Y) * 0.5f, width, size.Y));
        }

        // A box with text in it, along a cell from 0 to 1 inside its own margin, never too small for its text to be drawn.
        internal static void PlaceBox(Control box, LayoutRect cell, float along)
        {
            box.Measure(unbounded);
            Vector2 size = Vector2.Max(box.DesiredSize, new Vector2(UIEngine.detailCullSize));
            Thickness margin = box.margin;
            float room = cell.width - margin.totalHorizontal;
            size.X = MathF.Min(size.X, MathF.Max(room, UIEngine.detailCullSize));
            box.Arrange(new LayoutRect(cell.x + margin.left + (room - size.X) * along, cell.y + (cell.height - size.Y) * 0.5f, size.X, size.Y));
        }

        // Four parts along the inside of a rect's sides.
        internal void PlaceOutline(LayoutRect ring, float thickness)
        {
            Next().Arrange(new LayoutRect(ring.x, ring.y, ring.width, thickness));
            Next().Arrange(new LayoutRect(ring.x, ring.Bottom - thickness, ring.width, thickness));
            Next().Arrange(new LayoutRect(ring.x, ring.y, thickness, ring.height));
            Next().Arrange(new LayoutRect(ring.Right - thickness, ring.y, thickness, ring.height));
        }
        #endregion

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            for (int i = 0; i < children.Count; i++)
                ((Control)children[i]).Measure(unbounded);
            arrange.desired = availableSize;
            return availableSize;
        }

        protected override void ArrangeCore(LayoutRect finalRect) => WriteArranged(finalRect);
        #endregion
    }
}
