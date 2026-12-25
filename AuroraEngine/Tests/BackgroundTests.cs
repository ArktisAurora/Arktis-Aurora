using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using Silk.NET.GLFW;

namespace ArctisAurora.Tests
{
    internal static unsafe class BackgroundTests
    {
        [A_XSDActionDependency("Background.HideShow", "Test")]
        private static IEnumerator<int> HideShow(TestContext t)
        {
            t.Show(new StackPanelControl());
            yield return 2;

            Background.Hide();
            yield return 10;
            t.Check(Engine.primary.hidden && !Visible(Engine.primary), "hiding takes the main window off screen");

            Background.Show();
            yield return 2;
            t.Check(!Engine.primary.hidden && Visible(Engine.primary), "showing brings it back");
        }

        [A_XSDActionDependency("Background.MenuClamp", "Test")]
        private static IEnumerator<int> MenuClamp(TestContext t)
        {
            t.Show(new StackPanelControl());
            yield return 2;

            (int wx, int wy, _, _) = Bounds(Engine.primary);
            (int ax, int ay, int aw, int ah) = AGlfwWindow.WorkAreaAt(wx, wy);
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>
            {
                new ContextMenuButton("First", () => { }),
                new ContextMenuButton("Second", () => { })
            };
            ContextMenus.OpenAtScreen(entries, ax + aw - 1, ay + ah - 1, Engine.primary);
            yield return 20;

            RenderWindow? menu = Engine.windows.Values.FirstOrDefault(w => !w.closeRequested && w.ui?.uiRoot?.children.FirstOrDefault() is ContextMenuControl);
            t.Check(menu != null, "the menu opens in a window of its own");
            if (menu == null) yield break;

            (int mx, int my, int mw, int mh) = Bounds(menu);
            t.Check(mx >= ax && my >= ay && mx + mw <= ax + aw && my + mh <= ay + ah,
                $"a menu opened at the work area's corner stays inside it: {mx},{my} {mw}x{mh} in {ax},{ay} {aw}x{ah}");

            ContextMenus.Close();
            yield return 2;
        }

        [A_XSDActionDependency("Background.ClosePrompt", "Test")]
        private static IEnumerator<int> ClosePrompt(TestContext t)
        {
            ButtonControl close = ShowCloseButton(t);
            close.RegisterOnRelease(_ =>
            {
                WindowActions.Close(Engine.primary);
                return true;
            });
            yield return 4;

            TraySetting tray = SettingsRegistry.Get<GraphicsSettings>().tray;
            bool trayWas = tray.enabled;
            tray.enabled = true;
            WindowSetting setting = SettingsRegistry.Get<GraphicsSettings>().window;
            WindowSetting.CloseAction was = setting.onClose;
            setting.onClose = WindowSetting.CloseAction.Ask;

            yield return t.Click(close);
            yield return 30;
            t.Check(ContextMenus.IsOpen && Part("ClosePrompt.Quit") != null, "closing the last window asks under its X");

            yield return t.Click(close);
            yield return 4;
            t.Check(!ContextMenus.IsOpen, "the X shuts the open prompt");

            yield return t.Click(close);
            yield return 30;
            yield return t.Click((Control)close.parent, new System.Numerics.Vector2(20f, 300f));
            yield return 4;
            t.Check(!ContextMenus.IsOpen && !Engine.primary.hidden, "a press outside cancels");

            WindowActions.Close(Engine.primary);
            yield return 30;
            t.Check(ContextMenus.IsOpen, "a close without the X, as Alt+F4 is, asks after a cancel");
            ContextMenus.Close();
            yield return 4;

            Iconify(Engine.primary);
            yield return 10;
            WindowActions.Close(Engine.primary);
            yield return 30;
            t.Check(!Iconified(Engine.primary) && Part("ClosePrompt.Quit") != null,
                "closing a minimized window restores it and asks in it");

            if (Background.canTray && Part("ClosePrompt.Tray")?.children[0] is Control minimize)
            {
                yield return t.Click(minimize);
                yield return 10;
                t.Check(!ContextMenus.IsOpen && Engine.primary.hidden && !Visible(Engine.primary), "Minimize to tray hides the window");
                t.Check(setting.onClose == WindowSetting.CloseAction.Ask, "an unticked check leaves the setting asking");
                Background.Show();
            }

            ContextMenus.Close();
            setting.onClose = was;
            tray.enabled = trayWas;
            yield return 2;
        }

        [A_XSDActionDependency("Background.ClosePromptRows", "Test")]
        private static IEnumerator<int> ClosePromptRows(TestContext t)
        {
            ButtonControl close = ShowCloseButton(t);
            yield return 4;

            WindowSetting.CloseAction? chosen = null;
            bool isAlways = false;
            Action<WindowSetting.CloseAction, bool> answer = (action, always) =>
            {
                chosen = action;
                isAlways = always;
            };

            Core.UI.Windows.ClosePrompt.Open(Engine.primary, true, answer);
            ((LabelControl)Part("ClosePrompt.QuitText")!).text = "Quit Thorium";
            yield return 40;
            yield return t.Golden("Rows", Panel());
            yield return t.MoveTo(Part("ClosePrompt.Quit")!);
            yield return 30;
            yield return t.Golden("QuitHovered", Panel());

            yield return t.Click(Part("ClosePrompt.Always")!);
            yield return 4;
            yield return t.Click(Part("ClosePrompt.Quit")!);
            yield return 4;
            t.Check(chosen == WindowSetting.CloseAction.Quit && isAlways && !ContextMenus.IsOpen, "Quit answers with the ticked check");

            chosen = null;
            Core.UI.Windows.ClosePrompt.Open(Engine.primary, true, answer);
            yield return 30;
            yield return t.Click((Control)Part("ClosePrompt.Tray")!.children[0]);
            yield return 4;
            t.Check(chosen == WindowSetting.CloseAction.Tray && !isAlways, "the tray row answers with the check unticked");

            chosen = null;
            Core.UI.Windows.ClosePrompt.Open(Engine.primary, false, answer);
            ((LabelControl)Part("ClosePrompt.QuitText")!).text = "Quit Thorium";
            yield return 40;
            yield return t.Golden("NoTray", Panel());
            yield return t.Click((Control)Part("ClosePrompt.Tray")!.children[0]);
            yield return 4;
            t.Check(chosen == null && ContextMenus.IsOpen, "without a tray, its row ignores the click");

            ContextMenus.Close();
            yield return 2;
        }

        // An empty window with an X at its top right.
        private static ButtonControl ShowCloseButton(TestContext t)
        {
            StackPanelControl ground = new StackPanelControl
            {
                horizontalAlignment = HorizontalAlignment.Stretch,
                verticalAlignment = VerticalAlignment.Stretch
            };
            ButtonControl close = new ButtonControl
            {
                name = "CloseButton",
                preferredWidth = 40,
                preferredHeight = 26,
                horizontalAlignment = HorizontalAlignment.Right
            };
            ground.AddChild(close);
            t.Show(ground).paletteName = "default";
            return close;
        }

        private static Control? Part(string name) => Engine.primary.ui.uiRoot.FindByName(name);

        private static Control Panel()
        {
            Control panel = Part("ClosePrompt.Quit")!;
            while (panel is not ContextMenuControl) panel = (Control)panel.parent;
            return panel;
        }

        private static void Iconify(RenderWindow window) => AGlfwWindow._glfw.IconifyWindow(window.os.handle);

        private static bool Iconified(RenderWindow window) =>
            AGlfwWindow._glfw.GetWindowAttrib(window.os.handle, WindowAttributeGetter.Iconified);

        private static bool Visible(RenderWindow window) =>
            AGlfwWindow._glfw.GetWindowAttrib(window.os.handle, WindowAttributeGetter.Visible);

        private static (int x, int y, int width, int height) Bounds(RenderWindow window)
        {
            AGlfwWindow._glfw.GetWindowPos(window.os.handle, out int x, out int y);
            AGlfwWindow._glfw.GetWindowSize(window.os.handle, out int width, out int height);
            return (x, y, width, height);
        }
    }
}
