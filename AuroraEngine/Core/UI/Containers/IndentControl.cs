using ArctisAurora.Core.Registry;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers
{
    // Its children under one another, moved right by a step per level of depth.
    [A_XSDType("Indent", "UI")]
    public sealed class IndentControl : ContainerControl
    {
        [A_XSDElementProperty("Step", "UI", "How far right one level moves the children, in pixels.")]
        public float Step
        {
            get => field;
            set
            {
                field = value;
                InvalidateLayout();
            }
        }

        [A_XSDElementProperty("Depth", "UI", "How many levels deep the children are.")]
        public int Depth
        {
            get => field;
            set
            {
                field = value;
                InvalidateLayout();
            }
        }

        internal override void ScaleBy(float factor)
        {
            base.ScaleBy(factor);
            Step *= factor;
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            float left = Step * Depth;
            float room = MathF.Max(0f, availableSize.X - left);
            Vector2 size = Vector2.Zero;
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] is not Control { hidden: false } child) continue;

                Thickness margin = child.margin;
                Vector2 box = child.Measure(new Vector2(MathF.Max(0f, room - margin.totalHorizontal), availableSize.Y));
                size.X = MathF.Max(size.X, left + box.X + margin.totalHorizontal);
                size.Y += box.Y + margin.totalVertical;
            }

            arrange.desired = size;
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return size;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            float left = finalRect.x + Step * Depth;
            float room = MathF.Max(0f, finalRect.Right - left);
            float top = finalRect.y;
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] is not Control { hidden: false } child) continue;

                Thickness margin = child.margin;
                float height = child.DesiredSize.Y;
                child.Arrange(new LayoutRect(left + margin.left, top + margin.top, MathF.Max(0f, room - margin.totalHorizontal), height));
                top += height + margin.totalVertical;
            }
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
    }
}
