using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;
using System.Numerics;

namespace ArctisAurora.Core.UI.Menus
{
    // A menu row that shows a value: its name at the left end, then a text box or a check box at the right one.
    [A_XSDType("MenuField", "UI")]
    public sealed class MenuFieldControl : ContainerControl
    {
        [A_XSDElementProperty("Spacing", "UI", "Least space between the name and the box, in pixels.")]
        public float spacing;

        private ContextMenuEntry entry = null!;

        public override bool takesActiveControl => false;

        internal void Attach(ContextMenuEntry entry)
        {
            this.entry = entry;
            if (children[1] is TextBoxControl box)
            {
                box.onCommit = Commit;
                box.onCancel = ContextMenus.Close;
                box.onBlur = Reflect;
            }
            else if (children[1] is CheckBoxControl check) check.onChanged = isOn =>
            {
                ((ContextMenuCheck)this.entry).set(isOn);
                ContextMenuControl.Of(this)?.Reflect();
            };
            Reflect();
        }

        internal void Reflect()
        {
            if (destroyed) return;

            if (children[1] is CheckBoxControl check) check.isChecked = ((ContextMenuCheck)entry).isOn();
            else if (children[1] is TextBoxControl { isEditing: false } box)
            {
                string value = ((ContextMenuField)entry).value();
                if (box.text != value) box.text = value;
            }
        }

        // Sets the value and keeps the box, showing what the value became.
        private void Commit(string typed)
        {
            ContextMenuField field = (ContextMenuField)entry;
            if (typed != field.value()) field.set(typed);
            if (destroyed) return;

            ContextMenuControl.Of(this)?.Reflect();
            TextBoxControl box = (TextBoxControl)children[1];
            UIEngine.SetActiveControl(box);
            box.Focus();
        }

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            Vector2 name = ((Control)children[0]).Measure(availableSize);
            Vector2 box = ((Control)children[1]).Measure(availableSize);
            arrange.desired = new Vector2(name.X + spacing + box.X + padding.totalHorizontal, MathF.Max(name.Y, box.Y) + padding.totalVertical);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            LayoutRect inner = finalRect.Shrink(padding);

            Control name = (Control)children[0];
            Vector2 n = name.DesiredSize;
            name.Arrange(new LayoutRect(inner.x, inner.y + (inner.height - n.Y) * 0.5f, n.X, n.Y));

            Control box = (Control)children[1];
            Vector2 b = box.DesiredSize;
            box.Arrange(new LayoutRect(inner.Right - b.X, inner.y + (inner.height - b.Y) * 0.5f, b.X, b.Y));
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
        #endregion
    }
}
