using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;

namespace ArctisAurora.Core.UI.EditingBar
{
    // What a slot does with an editor that gives it more than one function.
    [A_XSDType("SlotMenu", "UI")]
    public enum SlotMenu
    {
        None, Whole, Beside
    }

    // One tool of the editing bar. It keeps its place and its size whatever it can do.
    [A_XSDType("BarSlot", "UI")]
    public sealed class BarSlotControl : OverlayControl
    {
        [A_XSDElementProperty("Slot", "UI", "The tool this is.")]
        public BarSlot slot;

        [A_XSDElementProperty("Menu", "UI", "None: the tool has one function. Whole: a press opens its functions. Beside: a press runs the first, its arrow opens them all.")]
        public SlotMenu menu
        {
            get => field;
            set
            {
                field = value;
                if (value == SlotMenu.None) room.Hide(); else room.Show();
                Reflect();
            }
        }

        [A_XSDElementProperty("Icon", "UI", "Name of the icon the tool shows.")]
        public string icon
        {
            get => ink.iconName;
            set
            {
                ink.iconName = value;
                ink.Show();
            }
        }

        [A_XSDElementProperty("Text", "UI", "The word the tool shows, or its name while it has no value to show.")]
        public string text
        {
            get => field;
            set
            {
                field = value;
                caption.text = value;
                caption.Show();
            }
        } = "";

        // its parts
        private readonly TabToolsControl.TabToolButton press;
        private readonly TabToolsControl.TabToolButton more;
        private readonly IconControl ink;
        private readonly LabelControl caption;
        private readonly IconControl arrow;
        private readonly Control room;
        private readonly Control held;
        private readonly Control outline;
        private readonly Control colour;
        private readonly Control lost;

        private bool isMenuOpen;

        internal SlotState shown { get; private set; }

        public override bool takesActiveControl => false;

        protected internal override bool canBeUsed => shown.use != SlotUse.None;

        public BarSlotControl()
        {
            ControlParts.Build(this);
            press = (TabToolsControl.TabToolButton)FindByName("BarSlot.Press");
            more = (TabToolsControl.TabToolButton)FindByName("BarSlot.More");
            ink = (IconControl)FindByName("BarSlot.Icon");
            caption = (LabelControl)FindByName("BarSlot.Caption");
            arrow = (IconControl)FindByName("BarSlot.Arrow");
            room = (Control)FindByName("BarSlot.Room");
            held = (Control)FindByName("BarSlot.Held");
            outline = (Control)FindByName("BarSlot.Outline");
            colour = (Control)FindByName("BarSlot.Colour");
            lost = (Control)FindByName("BarSlot.Lost");

            ink.Hide();
            caption.Hide();
            room.Hide();
            colour.Hide();
            Reflect();

            press.pressed = _ => EditingBarControl.Of(this)?.Press(this);
            more.pressed = _ => EditingBarControl.Of(this)?.OpenMenu(this);
        }

        // Shows what the focused editor makes of the tool; a state it already shows writes nothing.
        internal void Show(in SlotState state)
        {
            if (state.Equals(shown)) return;

            shown = state;
            Reflect();
        }

        internal void SetMenuOpen(bool open)
        {
            isMenuOpen = open;
            if (!destroyed) SetShown(held, shown.isOn || open);
        }

        private void Reflect()
        {
            bool usable = shown.use != SlotUse.None;
            PaletteRole role = !usable ? PaletteRole.Drained : shown.isLost ? PaletteRole.Lost : PaletteRole.Ink;
            ink.role = arrow.role = role;
            if (caption.role != role)
            {
                caption.role = role;
                caption.InvalidateLayout();
            }
            string value = shown.text ?? text;
            if (caption.text != value) caption.text = value;
            if (shown.colourHex != null) colour.colorHex = shown.colourHex;

            SetShown(press, usable);
            SetShown(outline, !usable);
            SetShown(held, shown.isOn || isMenuOpen);
            SetShown(colour, shown.colourHex != null);
            SetShown(lost, shown.isLost);
            SetShown(more, menu != SlotMenu.None && shown.use == SlotUse.Many);
            SetShown(arrow, menu != SlotMenu.None && shown.use != SlotUse.One);
        }

        private static void SetShown(Control part, bool isShown)
        {
            if (part.hidden != isShown) return;
            if (isShown) part.Show(); else part.Hide();
        }
    }
}
