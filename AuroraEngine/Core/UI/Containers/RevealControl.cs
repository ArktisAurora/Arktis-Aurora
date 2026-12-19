using ArctisAurora.Core.Animation;
using ArctisAurora.Core.Registry;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers
{
    // Its child, shown from the lower edge up as far as Amount opens it; the rest is cut off.
    [A_XSDType("Reveal", "UI")]
    public sealed class RevealControl : PanelControl
    {
        [A_XSDElementProperty("Amount", "UI", "How much of the child's height shows, from 0 to 1.")]
        [A_Animatable(typeof(ArrangeData), nameof(ArrangeData.reveal), LayoutChange.Measure)]
        public float reveal
        {
            get => arrange.reveal;
            set
            {
                arrange.reveal = value;
                InvalidateLayout();
            }
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            Vector2 content = children.Count > 0 && children[0] is Control child
                ? child.Measure(new Vector2(availableSize.X, float.MaxValue))
                : Vector2.Zero;

            arrange.desired = new Vector2(content.X, content.Y * Math.Clamp(reveal, 0f, 1f));
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            if (children.Count > 0 && children[0] is Control child)
            {
                float height = child.DesiredSize.Y;
                child.Arrange(new LayoutRect(finalRect.x, finalRect.Bottom - height, finalRect.width, height));
            }
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
    }
}
