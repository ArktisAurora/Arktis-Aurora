using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI.Windows
{
    // A wait message while a font bakes; shows the error and an OK when the bake fails.
    public static class FontImportWindow
    {
        private const string windowName = "font-import";
        private const string document = "font-import";

        private static RenderWindow _window = null!;
        private static RenderWindow? _source;
        private static LabelControl _text = null!;
        private static StackPanelControl _okRow = null!;
        private static StackPanelControl _column = null!;

        public static bool isOpen { get; private set; }

        public static void Show(RenderWindow source, string text)
        {
            if (source == null) return;

            Build();
            _source = source;
            _text.text = text;
            _okRow.Hide();
            Place();
            isOpen = true;
        }

        public static void Fail(string text)
        {
            if (!isOpen) return;

            _text.text = text;
            _okRow.Show();
            Place();
        }

        public static void Hide()
        {
            if (!isOpen) return;

            _window.os.Hide();
            isOpen = false;
            _source?.os.Focus();
            _source = null;
        }

        // Sizes to the content and centres over the source window.
        private static unsafe void Place()
        {
            RenderWindow source = _source!;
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
            _window.os.SeedIsInWindow();
        }

        private static void Build()
        {
            if (_window != null) return;

            WindowRoot root = (WindowRoot)Control.ParseXML(document);
            _window = Engine.OpenMenuWindow(windowName, (uint)root.preferredWidth, (uint)root.preferredHeight);
            _window.ui.uiRoot = root;

            _column = (StackPanelControl)root.FindByName("Column");
            _text = (LabelControl)root.FindByName("Text");
            _okRow = (StackPanelControl)root.FindByName("OkRow");
            root.FindByName("Ok").RegisterOnRelease(_ => { Hide(); return true; });
        }
    }
}
