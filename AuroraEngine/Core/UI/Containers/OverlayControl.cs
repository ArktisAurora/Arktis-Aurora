using ArctisAurora.Core.Registry;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers
{
    // Its children on top of one another, a later one over an earlier. One that stretches fills it; any
    // other keeps the size it asks for and sits at its HorizontalPos and VerticalPos.
    [A_XSDType("Overlay", "UI")]
    public class OverlayControl : ContainerControl
    {
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            ref ArrangeData a = ref arrange;
            float roomX = MathF.Max(0f, (a.preferredWidth > 0f ? a.preferredWidth : availableSize.X) - a.padding.totalHorizontal);
            float roomY = MathF.Max(0f, (a.preferredHeight > 0f ? a.preferredHeight : availableSize.Y) - a.padding.totalVertical);

            Vector2 content = Vector2.Zero;
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] is not Control child) continue;
                ref ArrangeData box = ref child.arrange;
                if (((ArrangeFlags)box.flags & ArrangeFlags.Hidden) != 0) continue;

                float marginX = box.margin.totalHorizontal;
                float marginY = box.margin.totalVertical;
                Vector2 desired = child.Measure(new Vector2(MathF.Max(0f, roomX - marginX), MathF.Max(0f, roomY - marginY)));
                if (desired.X < float.MaxValue) content.X = MathF.Max(content.X, desired.X + marginX);
                if (desired.Y < float.MaxValue) content.Y = MathF.Max(content.Y, desired.Y + marginY);
            }

            a = ref arrange;
            a.desired = new Vector2(
                Side(a.preferredWidth, availableSize.X, (HorizontalAlignment)a.horizontalAlignment == HorizontalAlignment.Stretch, content.X + a.padding.totalHorizontal),
                Side(a.preferredHeight, availableSize.Y, (VerticalAlignment)a.verticalAlignment == VerticalAlignment.Stretch, content.Y + a.padding.totalVertical));
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return a.desired;
        }

        // Its own size, else all of a bounded offer when it stretches, else what its children ask for.
        private static float Side(float own, float offer, bool stretches, float content) =>
            own > 0f ? own : stretches && offer < float.MaxValue ? offer : content;

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            LayoutRect inner = finalRect.Shrink(padding);
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] is not Control child) continue;
                ref ArrangeData box = ref child.arrange;
                if (((ArrangeFlags)box.flags & ArrangeFlags.Hidden) != 0) continue;

                LayoutRect room = inner.Shrink(box.margin);
                float width = (HorizontalAlignment)box.horizontalAlignment == HorizontalAlignment.Stretch ? room.width : box.desired.X;
                float height = (VerticalAlignment)box.verticalAlignment == VerticalAlignment.Stretch ? room.height : box.desired.Y;
                child.Arrange(new LayoutRect(
                    room.x + (room.width - width) * box.horizontalPosition,
                    room.y + (room.height - height) * box.verticalPosition, width, height));
            }
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
    }
}
