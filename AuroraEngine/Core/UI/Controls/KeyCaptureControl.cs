using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.UI.Controls
{
    // Shows a bind's combo, and on release hands the next key press to whoever is listening instead
    // of to the keybinds.
    [A_XSDType("KeyCapture", "UI")]
    public sealed class KeyCaptureControl : ButtonControl
    {
        // what it shows at rest and while listening
        private readonly LabelControl combo;
        private readonly LabelControl prompt;

        public Action<Keys, List<Keys>>? onCaptured;

        public KeyCaptureControl()
        {
            ControlParts.Build(this);
            combo = (LabelControl)FindByName("KeyCapture.Combo");
            prompt = (LabelControl)FindByName("KeyCapture.Prompt");
            prompt.Hide();
        }

        public void SetCombo(Keys trigger, ReadOnlySpan<Keys> modifiers)
        {
            combo.text = Describe(trigger, modifiers);
            prompt.Hide();
            combo.Show();
        }

        public static string Describe(Keys trigger, ReadOnlySpan<Keys> modifiers)
        {
            string held = "";
            for (int i = 0; i < modifiers.Length; i++)
                held += ExplanationControl.NameOf(modifiers[i]) + "+";
            return held + ExplanationControl.NameOf(trigger);
        }

        public override void OnDestroy()
        {
            if (InputHandler.isCapturing) InputHandler.CancelCapture();
            base.OnDestroy();
        }

        public override bool OnPointerRelease(PointerEvent e)
        {
            base.OnPointerRelease(e);
            if (e.button != PointerEvent.leftButton || InputHandler.isCapturing) return true;

            combo.Hide();
            prompt.Show();
            InputHandler.Capture((trigger, modifiers) =>
            {
                SetCombo(trigger, CollectionsMarshal.AsSpan(modifiers));
                onCaptured?.Invoke(trigger, modifiers);
            }, () =>
            {
                prompt.Hide();
                combo.Show();
            });
            return true;
        }
    }
}
