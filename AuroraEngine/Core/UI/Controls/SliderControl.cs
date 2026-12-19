using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;

namespace ArctisAurora.Core.UI.Controls
{
    // A value from 0 to 1, picked by pressing or dragging along it. The last child is the thumb; the ones
    // before it are the track.
    [A_XSDType("Slider", "UI")]
    public sealed class SliderControl : OverlayControl
    {
        [A_XSDElementProperty("Value", "UI", "Position of the thumb, from 0 at the left end to 1 at the right.")]
        public float value
        {
            get => field;
            set
            {
                field = Math.Clamp(value, 0f, 1f);
                if (children.Count > 0) ((Control)children[^1]).horizontalPosition = field;
            }
        } = 0f;

        public Action<float>? onChanged;

        public override void AddChild(Entity entity)
        {
            base.AddChild(entity);
            ((Control)entity).horizontalPosition = value;
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            if (e.button != PointerEvent.leftButton) return base.OnPointerPress(e);

            Pick(e.point.X);
            StartDrag();
            return true;
        }

        public override void OnDrag(PointerEvent e)
        {
            Pick(e.point.X);
            base.OnDrag(e);
        }

        // Maps a pointer x onto the thumb's travel and reports the value if it moved.
        private void Pick(float x)
        {
            float thumbWidth = children.Count > 0 ? ((Control)children[^1]).arrangedRect.width : 0f;
            LayoutRect inner = arrangedRect.Shrink(padding);
            float travel = MathF.Max(1, inner.width - thumbWidth);
            float picked = Math.Clamp((x - inner.x - thumbWidth / 2) / travel, 0f, 1f);
            if (picked == value) return;

            value = picked;
            onChanged?.Invoke(value);
        }
    }
}
