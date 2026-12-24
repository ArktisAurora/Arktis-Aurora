using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;

namespace ArctisAurora.Core.UI.EditingBar
{
    // One category's button.
    public readonly struct BarCategoryItem : IListItem
    {
        public readonly string name;
        public readonly bool isPicked;

        public object Key => name;

        public BarCategoryItem(string name, bool isPicked)
        {
            this.name = name;
            this.isPicked = isPicked;
        }
    }

    // One category's row of slots, built when it is first picked and hidden while another is.
    public readonly struct BarRowItem : IListItem
    {
        private readonly string name;
        public readonly bool isHidden;

        public object Key => name;

        public bool isFormat => name == "Format";
        public bool isInsert => name == "Insert";
        public bool isTable => name == "Table";
        public bool isObject => name == "Object";
        public bool isPage => name == "Page";
        public bool isData => name == "Data";
        public bool isReview => name == "Review";
        public bool isLatex => name == "LaTeX";
        public bool isPlanner => name == "Planner";

        public BarRowItem(string name, bool isHidden)
        {
            this.name = name;
            this.isHidden = isHidden;
        }
    }

    // The window's one editing bar: the tools always in view and the categories, over the picked category's tools,
    // acting on the focused pane's editor.
    [A_XSDType("EditingBar", "UI")]
    public sealed class EditingBarControl : StackPanelControl
    {
        internal static readonly string[] categories = { "Format", "Insert", "Table", "Object", "Page", "Data", "Review", "LaTeX", "Planner" };

        [A_XSDElementProperty("ConvertCsv", "UI", "Runs when a CSV is asked to become a sheet; the CSV tool offers it only when this is set.")]
        public Action? convertCsv;

        [A_XSDElementProperty("ShowsInspector", "UI", "Whether the bar has the button that shows and hides the window's inspector.")]
        public bool showsInspector
        {
            get => field;
            set
            {
                field = value;
                if (value) inspector.Show(); else inspector.Hide();
            }
        }

        private WorkspaceControl? workspace;
        private BarFunctions? functions;

        // its parts
        private readonly ContainerControl categoryButtons;
        private readonly ContainerControl rows;
        private readonly TabToolsControl.TabToolButton inspector;
        private readonly IconControl inspectorInk;
        private bool? shownInspector;

        // the picked category, and by category whether its row has been built
        private int picked = -1;
        private readonly bool[] isBuilt = new bool[categories.Length];

        // the slots in view: the ones always there, then the picked category's
        private readonly List<BarSlotControl> slots = new List<BarSlotControl>(40);
        private readonly int alwaysCount;

        public override bool takesActiveControl => false;

        public EditingBarControl()
        {
            ControlParts.Build(this);
            categoryButtons = (ContainerControl)FindByName("EditingBar.Categories");
            rows = (ContainerControl)FindByName("EditingBar.Rows");
            inspector = (TabToolsControl.TabToolButton)FindByName("EditingBar.Inspector");
            inspectorInk = (IconControl)FindByName("EditingBar.InspectorInk");
            inspector.pressed = _ => ToggleInspector();
            inspector.Hide();

            Gather((Control)FindByName("EditingBar.Always"));
            alwaysCount = slots.Count;
            Pick(0);
            SetTicking(true);
        }

        // The bar a control sits in.
        internal static EditingBarControl? Of(Control? control)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (c is EditingBarControl bar) return bar;

            return null;
        }

        public override void OnTick()
        {
            base.OnTick();

            WorkspaceControl? shell = Workspace();
            int wanted = Math.Max(0, Array.IndexOf(categories, shell?.ribbonCategory));
            if (wanted != picked) Pick(wanted);

            functions = shell?.FocusedEditor()?.bar;
            functions?.Refresh(this);
            for (int i = 0; i < slots.Count; i++)
                slots[i].Show(functions != null ? functions.StateOf(slots[i].slot) : default);

            if (showsInspector) TabToolsControl.Light(inspectorInk, shell?.inspectorShown == true, ref shownInspector);
        }

        // The workspace in this bar's window, found once.
        private WorkspaceControl? Workspace()
        {
            if (workspace != null && !workspace.destroyed) return workspace;

            Control root = this;
            while (root.parent is Control up) root = up;
            workspace = WorkspaceControl.In(root);
            return workspace;
        }

        private void ToggleInspector()
        {
            WorkspaceControl? shell = Workspace();
            if (shell != null) shell.inspectorShown = !shell.inspectorShown;
        }

        #region ---- categories ----
        [A_XSDActionDependency("EditingBar.Pick", "UI", "Shows the tools of the category pressed on the editing bar")]
        private static void PickPressed()
        {
            if (!ItemList.TryItem(UIEngine.pressTarget, out BarCategoryItem item)) return;

            WorkspaceControl? shell = Of(UIEngine.pressTarget)?.Workspace();
            if (shell != null) shell.ribbonCategory = item.name;
        }

        private void Pick(int category)
        {
            picked = category;
            isBuilt[category] = true;

            BarCategoryItem[] buttons = new BarCategoryItem[categories.Length];
            List<BarRowItem> built = new List<BarRowItem>(categories.Length);
            for (int i = 0; i < categories.Length; i++)
            {
                buttons[i] = new BarCategoryItem(categories[i], i == category);
                if (isBuilt[i]) built.Add(new BarRowItem(categories[i], i != category));
            }
            categoryButtons.Fill<BarCategoryItem>(buttons);
            rows.Fill<BarRowItem>(built.ToArray());

            slots.RemoveRange(alwaysCount, slots.Count - alwaysCount);
            foreach (Entity row in rows.children)
                if (row is Control { hidden: false } shown) Gather(shown);
        }

        private void Gather(Control row)
        {
            foreach (Entity child in row.children)
                if (child is BarSlotControl slot) slots.Add(slot);
        }
        #endregion

        #region ---- slots ----
        internal void Press(BarSlotControl slot)
        {
            if (slot.menu == SlotMenu.Whole && slot.shown.use == SlotUse.Many) OpenMenu(slot);
            else functions?.Run(slot.slot);
        }

        // Opens a slot's functions under it, or closes them when they are what is open.
        internal void OpenMenu(BarSlotControl slot)
        {
            if (functions == null || ContextMenus.ClosedOn(slot)) return;

            List<ContextMenuEntry> entries = functions.Menu(slot.slot);
            if (entries.Count == 0) return;

            ContextMenus.OpenUnder(entries, slot, slot.menuClosed);
            slot.SetMenuOpen(true);
        }
        #endregion
    }
}
