using ArctisAurora.Core.Animation;
using ArctisAurora.Core.Registry;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers
{
    // Its child, shown from the lower edge up, or from the right edge out, as far as Amount opens it; the rest is cut off.
    [A_XSDType("Reveal", "UI")]
    public sealed class RevealControl : PanelControl
    {
        [A_XSDElementProperty("Amount", "UI", "How much of the child shows along the orientation, from 0 to 1.")]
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

        [A_XSDElementProperty("Orientation", "UI", "Vertical slides the child down into view, Horizontal from the left.")]
        public StackPanelControl.Orientation orientation = StackPanelControl.Orientation.Vertical;

        private bool IsVertical => orientation == StackPanelControl.Orientation.Vertical;

        // which way the last slide went, null before the first, and the clip playing it
        private bool? slidOpen;
        private AnimationHandle[] slide = Array.Empty<AnimationHandle>();
        private bool isForward;

        // Open, or sliding open.
        public bool isOpen => slidOpen ?? !hidden;

        // Slides the child open or shut; a slide under way turns back.
        public void Slide(bool open)
        {
            if (open == isOpen) return;

            slidOpen = open;
            if (open) Show();
            if (reveal == (open ? 1f : 0f))
            {
                Animations.StopAll(this);
                Settle();
                return;
            }

            if (reveal is > 0f and < 1f)
            {
                isForward = !isForward;
                Animations.Direct(slide, isForward);
                return;
            }
            isForward = true;
            slide = Animations.Play(this, open ? "expander-open" : "expander-close", false, Settle);
        }

        private void Settle()
        {
            if (!isOpen) Hide();
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            Vector2 room = IsVertical ? new Vector2(availableSize.X, float.MaxValue) : new Vector2(float.MaxValue, availableSize.Y);
            Vector2 content = children.Count > 0 && children[0] is Control child ? child.Measure(room) : Vector2.Zero;

            float shown = Math.Clamp(reveal, 0f, 1f);
            arrange.desired = IsVertical ? new Vector2(content.X, content.Y * shown) : new Vector2(content.X * shown, content.Y);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            if (children.Count > 0 && children[0] is Control child)
            {
                Vector2 size = child.DesiredSize;
                child.Arrange(IsVertical
                    ? new LayoutRect(finalRect.x, finalRect.Bottom - size.Y, finalRect.width, size.Y)
                    : new LayoutRect(finalRect.Right - size.X, finalRect.y, size.X, finalRect.height));
            }
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
    }
}
