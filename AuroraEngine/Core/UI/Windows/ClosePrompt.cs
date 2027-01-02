using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI.Windows
{
    // The tray row of the close menu.
    public readonly struct TrayChoice : IListItem
    {
        public readonly bool canUse;

        public object Key => "tray";

        public TrayChoice(bool canUse) => this.canUse = canUse;
    }

    // Asks what closing the last window does, in a menu under the window's X button.
    public static class ClosePrompt
    {
        private const string document = "close-prompt";
        private const string closeButton = "CloseButton";

        // The answer is handed the choice and whether to always do it; a press outside the menu answers nothing.
        public static void Open(RenderWindow window, bool canTray, Action<WindowSetting.CloseAction, bool> answer)
        {
            WindowRoot root = window.ui.uiRoot;
            Control? button = root.FindByName(closeButton);
            if (button != null && ReferenceEquals(UIEngine.pressTarget, button) && ContextMenus.ClosedOn(button)) return;

            Control content = Control.ParseXML(document);
            CheckBoxControl always = (CheckBoxControl)content.FindByName("ClosePrompt.Always");
            ((LabelControl)content.FindByName("ClosePrompt.QuitText")).text = $"Quit {Background.HostName()}";

            ContainerControl tray = (ContainerControl)content.FindByName("ClosePrompt.Tray");
            tray.Fill<TrayChoice>([new TrayChoice(canTray)]);
            if (canTray) Answers((Control)tray.children[0], WindowSetting.CloseAction.Tray);
            Answers(content.FindByName("ClosePrompt.Quit"), WindowSetting.CloseAction.Quit);

            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(1) { new ContextMenuContent(content, true) };
            if (button != null) ContextMenus.OpenUnder(entries, button);
            else ContextMenus.Open(entries, root, new Vector2(root.arrangedRect.Right - content.preferredWidth, 0f));

            void Answers(Control row, WindowSetting.CloseAction action) => row.RegisterOnRelease(e =>
            {
                if (e.button != PointerEvent.leftButton) return true;

                bool isAlways = always.isChecked;
                ContextMenus.Close();
                answer(action, isAlways);
                return true;
            });
        }
    }
}
