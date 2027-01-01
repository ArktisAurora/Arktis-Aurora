using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;

namespace ArctisAurora.Core.UI
{
    // Splitting a view and moving between its tabs from the keyboard. The drag-to-edge path lives in
    // TabViewControl; splitting here is the same operation under a name XML can bind.
    public static class ViewActions
    {
        // The new stack's view: the first above the menu's target, the active control or the hovered
        // one, in that order.
        private static TabViewControl? Acting() =>
            ViewAbove(ContextMenus.target) ?? ViewAbove(UIEngine.activeControl) ?? ViewAbove(UIEngine.hovering);

        private static TabViewControl? ViewAbove(Control? control)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (c is TabViewControl view) return view;

            return null;
        }

        [A_XSDActionDependency("View.SplitRight", "Any", "Moves the focused view's active tab into a new pane beside it")]
        public static void SplitRight() => Split(SplitViewControl.SplitEdge.Right);

        [A_XSDActionDependency("View.SplitDown", "Any", "Moves the focused view's active tab into a new pane below it")]
        public static void SplitDown() => Split(SplitViewControl.SplitEdge.Bottom);

        // The view's own menu and the keybinds have no tab under the pointer, so they act on the
        // active one; a right click on a tab goes through TabActions instead.
        private static void Split(SplitViewControl.SplitEdge nextEdge)
        {
            TabViewControl? next = Acting();
            next?.SplitOff(next.activeItem, nextEdge);
        }

        #region ---- tabs ----
        [A_XSDActionDependency("View.CloseTab", "Any", "Closes the active tab of the pane last worked in")]
        public static void CloseTab()
        {
            WorkspaceControl? workspace = Workspace();
            if (workspace?.FocusedView() is not TabViewControl { activeItem: { closable: true } item } view) return;

            view.CloseTab(item);
            if (!workspace.destroyed) FocusShown(workspace);
        }

        [A_XSDActionDependency("View.NextTab", "Any", "Shows the tab after the active one, the first after the last")]
        public static void NextTab() => Step(1);

        [A_XSDActionDependency("View.PreviousTab", "Any", "Shows the tab before the active one, the last before the first")]
        public static void PreviousTab() => Step(-1);

        [A_XSDActionDependency("View.ReopenTab", "Any", "Opens the file whose tab was closed last again, where its caret was")]
        public static void ReopenTab()
        {
            WorkspaceControl? workspace = Workspace();
            if (workspace?.FocusedView() is not TabViewControl view || !view.ReopenClosed()) return;

            FocusShown(workspace);
        }

        private static void Step(int by)
        {
            WorkspaceControl? workspace = Workspace();
            if (workspace?.FocusedView() is not TabViewControl { activeItem: TabItemControl active } view) return;

            int count = view.ItemCount;
            if (count < 2) return;

            int at = 0;
            foreach (TabItemControl item in view.Items)
            {
                if (ReferenceEquals(item, active)) break;
                at++;
            }

            int wanted = (at + by + count) % count;
            TabItemControl? next = null;
            foreach (TabItemControl item in view.Items)
                if (wanted-- == 0) { next = item; break; }

            view.SetActive(next);
            FocusShown(workspace);
        }

        private static WorkspaceControl? Workspace() => WorkspaceControl.In(UIActions.Invoking()?.ui?.uiRoot);

        // Moves the keys to the tab now shown; its pane takes them when it holds no editor.
        private static void FocusShown(WorkspaceControl workspace)
        {
            if (workspace.FocusEditor()) TextInputActions.Editor()?.EnsureCaret();
            else if (workspace.FocusedView() is TabViewControl { activeItem: not null } view) UIEngine.SetActiveControl(view);
        }
        #endregion
    }
}
