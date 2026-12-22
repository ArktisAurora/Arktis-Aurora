using ArctisAurora.Core.Registry;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers
{
    // Its first child at the left and its second at the right, or the second on a line below when they don't fit side by side.
    [A_XSDType("Ends", "UI")]
    public sealed class EndsControl : ContainerControl
    {
        [A_XSDElementProperty("Spacing", "UI", "Space between the two lines in pixels, when the second child goes below.")]
        public float Spacing
        {
            get => field;
            set
            {
                field = value;
                InvalidateLayout();
            }
        }

        private bool isBeside;

        internal override void ScaleBy(float factor)
        {
            base.ScaleBy(factor);
            Spacing *= factor;
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            Vector2 left = ((Control)children[0]).Measure(availableSize);
            Vector2 right = ((Control)children[1]).Measure(new Vector2(availableSize.X, float.MaxValue));
            isBeside = right.Y <= left.Y && left.X + right.X <= availableSize.X;
            arrange.desired = new Vector2(availableSize.X, isBeside ? left.Y : left.Y + Spacing + right.Y);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            Control first = (Control)children[0];
            Control second = (Control)children[1];
            Vector2 left = first.DesiredSize;
            Vector2 right = second.DesiredSize;
            first.Arrange(new LayoutRect(finalRect.x, finalRect.y, left.X, left.Y));
            second.Arrange(isBeside
                ? new LayoutRect(finalRect.Right - right.X, finalRect.y, right.X, right.Y)
                : new LayoutRect(finalRect.x, finalRect.y + left.Y + Spacing, finalRect.width, right.Y));
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
    }
}
