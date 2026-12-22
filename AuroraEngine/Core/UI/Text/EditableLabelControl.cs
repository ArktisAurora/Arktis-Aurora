using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using System.Numerics;

namespace ArctisAurora.Core.UI.Text
{
    // A <Label> that becomes a one-line field for the length of an edit and goes back to a label after
    // it. Both live here for the whole life of the control; only one of them is ever shown.
    [A_XSDType("EditableLabel", "UI", minChildren: 1, maxChildren: 1)]
    public sealed class EditableLabelControl : ContainerControl
    {
        // field sizing
        [A_XSDElementProperty("EditWidth", "UI", "The least width of the field, in pixels.")]
        public float editWidth = 120f;

        [A_XSDElementProperty("EditRoom", "UI", "How much wider than the label the field is, in pixels.")]
        public float editRoom = 24f;

        private readonly TextBoxControl box = new TextBoxControl();

        private Action<string>? commit;

        public bool isEditing { get; private set; }

        // the authored child
        public LabelControl label { get; private set; } = null!;

        public EditableLabelControl()
        {
            alpha = 0f;
            box.role = PaletteRole.SubField;

            base.AddChild(box);
            box.Hide();

            box.onCommit = Committed;
            box.onCancel = End;
            box.onBlur = () => { if (isEditing) box.Commit(); };
        }

        public override void AddChild(Entity entity)
        {
            if (label != null || entity is not LabelControl caption) throw new Exception("An <EditableLabel> holds one <Label>.");

            label = caption;
            base.AddChild(label);
        }

        // A decoration: whatever hosts it takes the context, so a press on the caption and a release
        // on the host's own padding are the same target.
        public override Control? ActiveContextTarget() => (parent as Control)?.ActiveContextTarget();

        // Swaps the field in, seeded from the label and with everything selected.
        public void BeginEdit(Action<string> onCommit)
        {
            if (isEditing) return;

            commit = onCommit;
            isEditing = true;

            box.WriteLike(label);
            box.text = label.text;
            box.preferredWidth = MathF.Max(editWidth, label.DesiredSize.X + editRoom);
            label.Hide();
            box.Show();
            InvalidateLayout();

            UIEngine.SetActiveControl(box);
            box.Focus();
        }

        // The edit ends before the callback, so a handler that rebuilds the list is not tearing down
        // a control that is still mid-commit.
        private void Committed(string value)
        {
            Action<string>? commit = this.commit;
            End();
            commit?.Invoke(value);
        }

        private void End()
        {
            if (!isEditing) return;

            isEditing = false;
            commit = null;
            box.Hide();
            label.Show();
            InvalidateLayout();
        }

        private Control Visible => isEditing ? box : label;

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            Vector2 desired = Visible.Measure(new Vector2(
                MathF.Max(0, availableSize.X - padding.totalHorizontal),
                MathF.Max(0, availableSize.Y - padding.totalVertical)));

            arrange.desired = new Vector2(
                preferredWidth > 0 ? preferredWidth : desired.X + padding.totalHorizontal,
                preferredHeight > 0 ? preferredHeight : desired.Y + padding.totalVertical);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        // Only the shown part is arranged; the hidden one keeps the collapsed clip Hide() gave it.
        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            Visible.Arrange(finalRect.Shrink(padding));
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
        #endregion
    }
}
