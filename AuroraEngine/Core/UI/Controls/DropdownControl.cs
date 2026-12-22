using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using System.Numerics;

namespace ArctisAurora.Core.UI.Controls
{
    // A caption that drops its options as a menu under it.
    [A_XSDType("Dropdown", "UI")]
    public sealed class DropdownControl : ButtonControl
    {
        private readonly LabelControl caption;

        public IReadOnlyList<string> options = Array.Empty<string>();
        public Action<string>? onPicked;

        [A_XSDElementProperty("Options", "UI", "The options' captions, comma separated, in order.")]
        public string optionList
        {
            get => string.Join(",", options);
            set => options = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }

        [A_XSDElementProperty("Selected", "UI", "The chosen option's caption.")]
        public string selected
        {
            get => caption.text;
            set => caption.text = value;
        }

        public DropdownControl()
        {
            ControlParts.Build(this);
            caption = (LabelControl)FindByName("Dropdown.Caption");
        }

        public override bool OnPointerRelease(PointerEvent e)
        {
            base.OnPointerRelease(e);
            if (e.button != PointerEvent.leftButton || ContextMenus.ClosedOn(this)) return true;

            List<ContextMenuEntry> entries = new List<ContextMenuEntry>();
            foreach (string option in options)
                entries.Add(new ContextMenuButton(option, () => Pick(option)));

            ContextMenus.OpenFrom(entries, this,
                new Vector2(arrangedRect.x, arrangedRect.y + arrangedRect.height), arrangedRect.width, centered: true);
            return true;
        }

        private void Pick(string option)
        {
            selected = option;
            onPicked?.Invoke(option);
        }
    }
}
