using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.Menus
{
    // One option of a menu row of choices, or the row's name.
    public readonly struct MenuChoiceItem : IListItem
    {
        // its place among the options; -1 is the row's name
        internal readonly int index;

        public readonly string text;
        public readonly bool isPicked;

        public object Key => index;

        public bool isName => index < 0;

        internal MenuChoiceItem(int index, string text, bool isPicked)
        {
            this.index = index;
            this.text = text;
            this.isPicked = isPicked;
        }
    }

    // A menu row of a few choices side by side, the one the selection has marked.
    [A_XSDType("MenuChoices", "UI")]
    public sealed class MenuChoicesControl : StackPanelControl
    {
        private ContextMenuChoices entry = null!;

        // the option marked now
        private int shown = -2;

        public override bool takesActiveControl => false;

        public MenuChoicesControl() => ControlParts.Build(this);

        internal void Attach(ContextMenuChoices entry)
        {
            this.entry = entry;
            Reflect();
        }

        internal void Reflect()
        {
            int picked = entry.picked();
            if (destroyed || picked == shown) return;

            shown = picked;
            string[] options = entry.options;
            int first = entry.text.Length > 0 ? 1 : 0;
            MenuChoiceItem[] items = new MenuChoiceItem[options.Length + first];
            if (first > 0) items[0] = new MenuChoiceItem(-1, entry.text, false);
            for (int i = 0; i < options.Length; i++) items[i + first] = new MenuChoiceItem(i, options[i], i == picked);
            Fill<MenuChoiceItem>(items);
        }

        [A_XSDActionDependency("Menu.Choose", "UI", "Sets what the choice pressed in an open menu stands for")]
        private static void Choose()
        {
            if (!ItemList.TryItem(UIEngine.pressTarget, out MenuChoiceItem item)) return;

            ContextMenuControl? panel = ContextMenuControl.Of(UIEngine.pressTarget);
            for (Control? c = UIEngine.pressTarget; c != null; c = c.parent as Control)
                if (c is MenuChoicesControl row)
                {
                    row.entry.pick(item.index);
                    break;
                }
            Engine.Post(() => { if (panel?.destroyed == false) panel.Reflect(); });
        }
    }
}
