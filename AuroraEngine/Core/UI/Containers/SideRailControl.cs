using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Controls;

namespace ArctisAurora.Core.UI.Containers
{
    // A panel that is told when a rail opens and closes it.
    public interface ISidePanel
    {
        void Opened();

        void Closed();
    }

    // The buttons down a window's side. The panels they name stand beside it, one at a time.
    [A_XSDType("SideRail", "UI")]
    public sealed class SideRailControl : StackPanelControl
    {
        // the window's panes, found the first time they are needed
        private WorkspaceControl? workspace;

        public SideRailControl()
        {
            TabViewControl.activeChanged += OnActiveTabChanged;
            Context.changed += OnContextChanged;
            SetTicking(true);
        }

        public override void OnDestroy()
        {
            TabViewControl.activeChanged -= OnActiveTabChanged;
            Context.changed -= OnContextChanged;
            base.OnDestroy();
        }

        // Lights the buttons whose panel is open or whose tab is in front, once the change is settled.
        public override void OnTick()
        {
            base.OnTick();
            SetTicking(false);
            workspace ??= WorkspaceControl.Beside(this);
            string front = workspace?.FocusedView()?.activeItem?.name ?? "";
            for (int i = 0; i < children.Count; i++)
                if (children[i] is RailButtonControl button) button.Follow(front);
        }

        private void OnActiveTabChanged(TabViewControl view) => SetTicking(true);

        private void OnContextChanged(string name, object? value)
        {
            if (name == "ActiveControl") SetTicking(true);
        }

        // The rail in a window's tree; null for a window without one.
        public static SideRailControl? In(Control? control)
        {
            if (control == null) return null;
            if (control is SideRailControl rail) return rail;

            List<Entity> parts = control.children;
            for (int i = 0; i < parts.Count; i++)
                if (parts[i] is Control part && In(part) is SideRailControl found) return found;
            return null;
        }

        // Slides a panel open and whichever other is open shut.
        public void Open(string panel)
        {
            for (int i = 0; i < children.Count; i++)
                if (children[i] is RailButtonControl button) button.Slide(button.panel == panel);
        }

        // Opens a panel, or shuts it when it is the open one.
        public void Toggle(string panel) => Open(IsOpen(panel) ? "" : panel);

        public bool IsOpen(string panel)
        {
            for (int i = 0; i < children.Count; i++)
                if (children[i] is RailButtonControl button && button.panel == panel) return button.isOpen;
            return false;
        }
    }

    // One button of a rail: it opens the panel it names, or runs its own action when it names none.
    [A_XSDType("RailButton", "UI")]
    public sealed class RailButtonControl : TabToolsControl.TabToolButton
    {
        [A_XSDElementProperty("Panel", "UI", "Name of the horizontal Reveal that holds the panel this button opens.")]
        public string panel = "";

        [A_XSDElementProperty("Tab", "UI", "Name of the tab this button opens; the button is lit while that tab is in front in the pane last worked in.")]
        public string tab = "";

        [A_XSDElementProperty("Icon", "UI", "Icon the button shows.")]
        public string icon
        {
            get => field;
            set
            {
                field = value;
                ink.iconName = value;
                litInk.iconName = value;
            }
        } = "";

        // its parts
        private readonly IconControl ink;
        private readonly IconControl litInk;
        private readonly Control lit;

        // the panel, found the first time it is needed
        private RevealControl? reveal;

        // its tab is the one in front
        private bool isFront;

        internal bool isOpen => Panel() is RevealControl { isOpen: true };

        public RailButtonControl()
        {
            ControlParts.Build(this);
            ink = (IconControl)FindByName("RailButton.Ink");
            litInk = (IconControl)FindByName("RailButton.LitInk");
            lit = FindByName("RailButton.Lit");
            pressed = _ => { if (panel.Length > 0) (parent as SideRailControl)?.Toggle(panel); };
        }

        private RevealControl? Panel()
        {
            if (reveal != null || panel.Length == 0) return reveal;

            Control root = this;
            while (root.parent is Control up) root = up;
            return reveal = root.FindByName(panel) as RevealControl;
        }

        internal void Slide(bool open)
        {
            if (Panel() is not RevealControl shown || shown.isOpen == open) return;

            shown.Slide(open);
            Light();
            if (shown.children.Count == 0 || shown.children[0] is not ISidePanel side) return;
            if (open) side.Opened();
            else side.Closed();
        }

        // Takes the name of the tab in front.
        internal void Follow(string front)
        {
            isFront = tab.Length > 0 && tab == front;
            Light();
        }

        // Shows whether its panel is open or its tab in front.
        private void Light()
        {
            if (isOpen || isFront)
            {
                lit.Show();
                litInk.Show();
                ink.Hide();
                return;
            }
            lit.Hide();
            litInk.Hide();
            ink.Show();
        }
    }
}
