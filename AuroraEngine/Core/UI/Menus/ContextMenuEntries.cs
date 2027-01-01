using ArctisAurora.Core.Registry;

namespace ArctisAurora.Core.UI.Menus
{
    // A menu document's root: what a control naming it offers on right click.
    [A_XSDType("ContextMenu", "UI", AllowedChildren = typeof(ContextMenuEntry))]
    public class ContextMenu
    {
        public readonly List<ContextMenuEntry> entries = new List<ContextMenuEntry>();
    }

    [A_XSDType("ContextEntry", "UI", isAbstract: true)]
    public abstract class ContextMenuEntry
    {
        [A_XSDElementProperty("When", "UI", "A condition registered with ContextMenus.RegisterCondition; the entry shows only while it holds for the control the menu opened on.")]
        public string? when;
    }

    [A_XSDType("ContextButton", "UI")]
    public class ContextMenuButton : ContextMenuEntry
    {
        [A_XSDElementProperty("Text", "UI", "The caption shown on the row.")]
        public string text = string.Empty;

        [A_XSDElementProperty("Action", "UI", "Runs when the row is clicked.")]
        public Action? action;

        public ContextMenuButton() { }

        public ContextMenuButton(string text, Action action)
        {
            this.text = text;
            this.action = action;
        }
    }

    [A_XSDType("ContextLine", "UI")]
    public class ContextMenuLine : ContextMenuEntry { }

    // A control shown as itself among a menu's rows; built in code, never authored.
    public class ContextMenuContent : ContextMenuEntry
    {
        public readonly Control content;

        // whether the menu's keys walk what is in it, for content that is neither typed in nor walks itself
        public readonly bool isWalked;

        public ContextMenuContent(Control content, bool isWalked = false)
        {
            this.content = content;
            this.isWalked = isWalked;
        }
    }

    // A name and a box with its value; built in code. Enter in the box sets it and the menu stays open.
    public sealed class ContextMenuField : ContextMenuEntry
    {
        public readonly string text;
        public readonly Func<string> value;
        public readonly Action<string> set;

        public ContextMenuField(string text, Func<string> value, Action<string> set)
        {
            this.text = text;
            this.value = value;
            this.set = set;
        }
    }

    // A name and a check box; built in code. The menu stays open.
    public sealed class ContextMenuCheck : ContextMenuEntry
    {
        public readonly string text;
        public readonly Func<bool> isOn;
        public readonly Action<bool> set;

        public ContextMenuCheck(string text, Func<bool> isOn, Action<bool> set)
        {
            this.text = text;
            this.isOn = isOn;
            this.set = set;
        }
    }

    // A few choices of one kind side by side, after a name when there is one; built in code. The menu stays open.
    public sealed class ContextMenuChoices : ContextMenuEntry
    {
        public readonly string text;
        public readonly string[] options;
        public readonly Func<int> picked;
        public readonly Action<int> pick;

        // picked is -1 while none of the options is what the selection has
        public ContextMenuChoices(string text, string[] options, Func<int> picked, Action<int> pick)
        {
            this.text = text;
            this.options = options;
            this.picked = picked;
            this.pick = pick;
        }
    }

    // A heading over the rows under it; built in code.
    public sealed class ContextMenuTitle : ContextMenuEntry
    {
        public readonly string text;

        public ContextMenuTitle(string text) => this.text = text;
    }

    [A_XSDType("ContextSubmenu", "UI", AllowedChildren = typeof(ContextMenuEntry))]
    public class ContextMenuSubmenu : ContextMenuEntry
    {
        [A_XSDElementProperty("Text", "UI", "The caption shown on the row.")]
        public string text = string.Empty;

        [A_XSDElementProperty("Source", "UI", "A builder registered with ContextMenus.RegisterSource; its entries are built each time the submenu opens, in place of the authored ones.")]
        public string? source;

        public readonly List<ContextMenuEntry> entries = new List<ContextMenuEntry>();
    }
}
