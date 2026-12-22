using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Controls;
using System.Numerics;

namespace ArctisAurora.Core.UI.Menus
{
    // A menu bar entry: a left press drops the menu it names under it, and the active control stays
    // where it was so the entries act on it.
    [A_XSDType("MenuButton", "UI")]
    public class MenuButtonControl : ButtonControl
    {
        [A_XSDElementProperty("MenuWidth", "UI", "Width of the menu in pixels. 0 = as wide as its entries.")]
        public float menuWidth;
        [A_XSDElementProperty("MenuGap", "UI", "Space between the button and its menu, in pixels.")]
        public float menuGap;
        [A_XSDElementProperty("MenuPos", "UI", "Where along the button the menu sits, [0;1]: 0 is under its left edge, 1 under its right. Needs MenuWidth.")]
        public float menuPos;
        [A_XSDElementProperty("OpenAccent", "UI", "The palette accent bar the button draws while its menu is open.")]
        public AccentRole openAccent;

        private readonly Action closed;

        public override bool takesActiveControl => false;

        public MenuButtonControl()
        {
            closed = () =>
            {
                if (openAccent != AccentRole.None && UIEngine.WindowOf(this) != null) accentRole = AccentRole.None;
            };
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            base.OnPointerPress(e);
            if (e.button != PointerEvent.leftButton || contextMenu == null || ContextMenus.ClosedOn(this)) return true;

            ContextMenu? menu = ContextMenus.Get(contextMenu);
            if (menu == null) return true;

            float x = MathF.Max(0f, arrangedRect.x + (arrangedRect.width - menuWidth) * menuPos);
            ContextMenus.Open(menu.entries, this, new Vector2(x, arrangedRect.Bottom + menuGap), menuWidth, onClosed: closed);
            if (openAccent != AccentRole.None) accentRole = openAccent;
            return true;
        }
    }
}
