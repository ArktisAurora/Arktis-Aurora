using ArctisAurora.Core.Registry;

namespace ArctisAurora.Core.UI.Controls
{
    // A box that fills when set.
    [A_XSDType("CheckBox", "UI")]
    public sealed class CheckBoxControl : ButtonControl
    {
        private readonly Control mark;

        // what its authored sizes are multiplied by
        private float scale = 1f;

        public Action<bool>? onChanged;

        [A_XSDElementProperty("Checked", "UI", "Whether the box shows its mark.")]
        public bool isChecked
        {
            get => !mark.hidden;
            set
            {
                if (value) mark.Show(); else mark.Hide();
            }
        }

        public CheckBoxControl()
        {
            ControlParts.Build(this);
            mark = FindByName("CheckBox.Mark");
            mark.Hide();
        }

        // Sizes the box and its mark; 1 is the authored size.
        public void SetScale(float scale)
        {
            ScaleBy(scale / this.scale);
            this.scale = scale;
        }

        public override bool OnPointerRelease(PointerEvent e)
        {
            base.OnPointerRelease(e);
            if (e.button != PointerEvent.leftButton) return true;

            isChecked = !isChecked;
            onChanged?.Invoke(isChecked);
            return true;
        }
    }
}
