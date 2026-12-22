using ArctisAurora.Core.Filing;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI.Windows
{
    // Shows a recovery key once and goes on only after the user says it is saved. One window per process, hidden between shows.
    public static class RecoveryKeyWindow
    {
        private const string windowName = "recovery-key";
        private const string document = "recovery-key";

        private static RenderWindow _window = null!;
        private static RenderWindow? _source;
        private static LabelControl _key = null!;
        private static LabelControl _hint = null!;
        private static CheckBoxControl _saved = null!;
        private static StackPanelControl _column = null!;

        private static Action? _onConfirm;
        private static Action? _onCancel;

        public static bool isOpen { get; private set; }

        public static unsafe void Show(RenderWindow source, string recovery, Action onConfirm, Action? onCancel)
        {
            if (isOpen || source == null) return;

            Build();
            _source = source;
            _onConfirm = onConfirm;
            _onCancel = onCancel;
            _key.text = recovery;
            _saved.isChecked = false;
            _hint.Hide();

            float least = _window.ui.uiRoot.preferredWidth;
            Vector2 size = _column.Measure(new Vector2(least, float.MaxValue));
            uint width = UIScaling.ToPixels(source, Math.Max((uint)least, (uint)MathF.Ceiling(size.X)));
            uint height = UIScaling.ToPixels(source, (uint)MathF.Ceiling(size.Y));
            _window.os.Resize(width, height);
            UIScaling.Apply(_window);

            AGlfwWindow._glfw.GetWindowPos(source.os.handle, out int sx, out int sy);
            AGlfwWindow._glfw.GetWindowSize(source.os.handle, out int sw, out int sh);
            _window.os.SetPosition(sx + (sw - (int)width) / 2, sy + (sh - (int)height) / 2);

            _window.os.Show();
            _window.os.Focus();
            _window.os.SeedIsInWindow();
            isOpen = true;
        }

        private static void Confirm()
        {
            if (!_saved.isChecked)
            {
                _hint.Show();
                return;
            }

            Action? confirm = _onConfirm;
            Hide();
            confirm?.Invoke();
        }

        private static void Cancel()
        {
            Action? cancel = _onCancel;
            Hide();
            cancel?.Invoke();
        }

        private static void Hide()
        {
            if (!isOpen) return;

            _window.os.Hide();
            isOpen = false;
            _onConfirm = null;
            _onCancel = null;
            _key.text = string.Empty;
            _source?.os.Focus();
            _source = null;
        }

        private static void Build()
        {
            if (_window != null) return;

            WindowRoot root = (WindowRoot)Control.ParseXML(document);
            _window = Engine.OpenMenuWindow(windowName, (uint)root.preferredWidth, (uint)root.preferredHeight);
            _window.ui.uiRoot = root;

            _column = (StackPanelControl)root.FindByName("Column");
            _key = (LabelControl)root.FindByName("Key");
            _saved = (CheckBoxControl)root.FindByName("Saved");
            _hint = (LabelControl)root.FindByName("Hint");
            _hint.Hide();

            root.FindByName("Copy").RegisterOnRelease(_ => { ClipboardText.Set(_key.text); return true; });
            root.FindByName("Cancel").RegisterOnRelease(_ => { Cancel(); return true; });
            root.FindByName("Confirm").RegisterOnRelease(_ => { Confirm(); return true; });
        }
    }
}
