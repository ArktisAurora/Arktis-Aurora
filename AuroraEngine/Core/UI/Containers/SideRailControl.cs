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

        // Whether it has anything to show for the focused pane's file. Asked every frame.
        bool CanShow(IFileEditor? editor) => true;
    }

    // The buttons down a window's side. The panels they name stand beside it, one at a time.
    [A_XSDType("SideRail", "UI")]
    public sealed class SideRailControl : StackPanelControl
    {
        // the window's panes, found the first time they are needed
        private WorkspaceControl? workspace;

        public SideRailControl()
        {
            SetTicking(true);
        }

        // Lights the buttons whose panel is open or whose tab is in front, and greys those with nothing to show.
        public override void OnTick()
        {
            base.OnTick();
            if (workspace == null || workspace.destroyed) workspace = WorkspaceControl.Beside(this);
            string front = workspace?.FocusedView()?.activeItem?.name ?? "";
            IFileEditor? editor = workspace?.FocusedEditor();
            for (int i = 0; i < children.Count; i++)
                if (children[i] is RailButtonControl button) button.Follow(front, editor);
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

        [A_XSDElementProperty("Holds", "UI", "Name of a container the button's panel lists from; the button cannot be used while that container is empty.")]
        public string holds = "";

        [A_XSDElementProperty("Icon", "UI", "Icon the button shows.")]
        public string icon
        {
            get => field;
            set
            {
                field = value;
                ink.iconName = value;
                litInk.iconName = value;
                drainedInk.iconName = value;
            }
        } = "";

        // its parts
        private readonly IconControl ink;
        private readonly IconControl litInk;
        private readonly IconControl drainedInk;
        private readonly Control lit;
        private readonly Control hover;
        private readonly Control outline;

        // the panel and the container it lists from, found the first time they are needed
        private RevealControl? reveal;
        private Control? held;

        // its tab is the one in front, and there is something for it to show
        private bool isFront;
        private bool isAvailable = true;

        internal bool isOpen => Panel() is RevealControl { isOpen: true };

        // an open panel can always be shut
        protected internal override bool canBeUsed => isAvailable || isOpen;

        public RailButtonControl()
        {
            ControlParts.Build(this);
            ink = (IconControl)FindByName("RailButton.Ink");
            litInk = (IconControl)FindByName("RailButton.LitInk");
            drainedInk = (IconControl)FindByName("RailButton.DrainedInk");
            lit = FindByName("RailButton.Lit");
            hover = FindByName("RailButton.Hover");
            outline = FindByName("RailButton.Outline");
            pressed = _ => { if (panel.Length > 0 && canBeUsed) (parent as SideRailControl)?.Toggle(panel); };
        }

        private RevealControl? Panel()
        {
            if (reveal != null || panel.Length == 0) return reveal;

            return reveal = Root().FindByName(panel) as RevealControl;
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

        // Takes the name of the tab in front and what that tab holds.
        internal void Follow(string front, IFileEditor? editor)
        {
            isFront = tab.Length > 0 && tab == front;
            isAvailable = HasContent(editor);
            Light();
        }

        private bool HasContent(IFileEditor? editor)
        {
            if (holds.Length > 0)
            {
                if (held == null) held = Root().FindByName(holds) as Control;
                return held != null && held.children.Count > 0;
            }
            return Panel() is not RevealControl shown || shown.children.Count == 0
                || shown.children[0] is not ISidePanel side || side.CanShow(editor);
        }

        private Control Root()
        {
            Control root = this;
            while (root.parent is Control up) root = up;
            return root;
        }

        // Shows whether its panel is open, its tab in front, or there is nothing for it to show.
        private void Light()
        {
            bool isLit = isOpen || isFront;
            SetShown(lit, isLit);
            SetShown(litInk, isLit && isAvailable);
            SetShown(ink, !isLit && isAvailable);
            SetShown(drainedInk, !isAvailable);
            SetShown(outline, !isAvailable);
            SetShown(hover, isAvailable);
        }

        private static void SetShown(Control part, bool shown)
        {
            if (shown) part.Show();
            else part.Hide();
        }
    }
}
