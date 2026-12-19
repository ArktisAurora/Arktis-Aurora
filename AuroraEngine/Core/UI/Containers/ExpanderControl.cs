using ArctisAurora.Core.Animation;
using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Controls;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers
{
    // A rule with a round grip that splits in two, sliding its content open between the halves.
    [A_XSDType("Expander", "UI")]
    public sealed class ExpanderControl : StackPanelControl
    {
        private readonly RevealControl? content;
        private readonly Control upperArrow;
        private readonly Control lowerArrow;

        private bool open;

        // the clip sliding the content, and whether it runs forward
        private AnimationHandle[] slide = Array.Empty<AnimationHandle>();
        private bool isForward;

        [A_XSDElementProperty("Expanded", "UI", "Whether the content starts open.")]
        public bool expanded
        {
            get => open;
            set
            {
                open = value;
                Animations.StopAll(content!);
                content!.reveal = value ? 1f : 0f;
                if (value) content.Show();
                else content.Hide();
            }
        }

        public ExpanderControl()
        {
            ControlParts.Build(this);
            upperArrow = FindByName("Expander.UpperArrow");
            lowerArrow = FindByName("Expander.LowerArrow");
            ((Grip)FindByName("Expander.Upper")).pressed = Toggle;
            ((Grip)FindByName("Expander.Lower")).pressed = Toggle;

            content = (RevealControl)FindByName("Expander.Content");
            content.Hide();
        }

        // Once its parts are in, the one authored child is the content.
        public override void AddChild(Entity entity)
        {
            if (content == null) base.AddChild(entity);
            else content.AddChild(entity);
        }

        // Slides the content open or shut; a slide under way turns back.
        public void Toggle()
        {
            open = !open;
            if (content!.reveal == (open ? 1f : 0f))
            {
                expanded = open;
                return;
            }

            if (open) content.Show();
            if (content.reveal is > 0f and < 1f)
            {
                isForward = !isForward;
                Animations.Direct(slide, isForward);
                return;
            }
            isForward = true;
            slide = Animations.Play(content, open ? "expander-open" : "expander-close", false, Settle);
        }

        private void Settle()
        {
            if (!open) content!.Hide();
        }

        // The arrows turn over as the content opens.
        protected override void ArrangeCore(LayoutRect finalRect)
        {
            Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * Math.Clamp(content!.reveal, 0f, 1f));
            upperArrow.rotation = turn;
            lowerArrow.rotation = turn;
            base.ArrangeCore(finalRect);
        }

        // Half of the round grip. Acts on press and leaves the active control where it was, like the
        // format bar's buttons.
        [A_XSDType("ExpanderGrip", "UI")]
        public sealed class Grip : ButtonControl
        {
            internal Action? pressed;

            public override bool takesActiveControl => false;

            public override bool OnPointerPress(PointerEvent e)
            {
                base.OnPointerPress(e);
                if (e.button == PointerEvent.leftButton) pressed?.Invoke();
                return true;
            }
        }
    }
}
