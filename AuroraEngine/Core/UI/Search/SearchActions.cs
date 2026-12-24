using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.Search
{
    // The search panel's buttons and keys.
    public static class SearchActions
    {
        private const string panelName = "Side.Search";

        [A_XSDActionDependency("Search.Open", "Any", "Opens the search panel with the caret in its query")]
        public static void Open() => Opened();

        [A_XSDActionDependency("Search.OpenReplace", "Any", "Opens the search panel with Replace showing")]
        public static void OpenReplace() => Opened()?.ShowReplace(true);

        [A_XSDActionDependency("Search.Next", "Any", "Goes to the next hit, opening the search panel when it is shut")]
        public static void Next() => Step(1);

        [A_XSDActionDependency("Search.Previous", "Any", "Goes to the hit before, opening the search panel when it is shut")]
        public static void Previous() => Step(-1);

        [A_XSDActionDependency("Search.ToggleReplace", "UI", "Shows or hides the search panel's Replace")]
        public static void ToggleReplace() => Pressed()?.ToggleReplace();

        [A_XSDActionDependency("Search.Switch", "UI", "Turns the pressed switch beside the query on or off")]
        public static void Switch()
        {
            if (Pressed() is SearchPanelControl panel && ItemList.TryItem(UIEngine.pressTarget, out SearchSwitchItem item))
                Engine.Post(() => panel.Toggle(item.which));
        }

        [A_XSDActionDependency("Search.Scope", "UI", "Looks in the pressed scope: the document, its vault or every open vault")]
        public static void Scope()
        {
            if (Pressed() is SearchPanelControl panel && ItemList.TryItem(UIEngine.pressTarget, out SearchScopeItem item))
                Engine.Post(() => panel.SetScope(item.which));
        }

        [A_XSDActionDependency("Search.Replace", "UI", "Replaces the picked hit and goes to the next")]
        public static void Replace()
        {
            SearchPanelControl? panel = Pressed();
            panel?.ReplacePicked();
            panel?.LeaveToDocument();
        }

        [A_XSDActionDependency("Search.ReplaceAll", "UI", "Replaces every hit in the scope as one undo step")]
        public static void ReplaceAll()
        {
            SearchPanelControl? panel = Pressed();
            panel?.ReplaceAll();
            panel?.LeaveToDocument();
        }

        // The window's panel, opened and with the caret in its query.
        private static SearchPanelControl? Opened()
        {
            Control? root = UIActions.Invoking()?.ui?.uiRoot;
            SearchPanelControl? panel = SearchPanelControl.In(root);
            SideRailControl? rail = SideRailControl.In(root);
            if (panel == null || rail == null) return null;

            if (rail.IsOpen(panelName)) panel.Focus();
            else rail.Open(panelName);
            return panel;
        }

        private static void Step(int by)
        {
            Control? root = UIActions.Invoking()?.ui?.uiRoot;
            if (SideRailControl.In(root)?.IsOpen(panelName) == true) SearchPanelControl.In(root)?.Step(by);
            else Opened();
        }

        // The panel the pressed button is in.
        private static SearchPanelControl? Pressed()
        {
            for (Control? control = UIEngine.pressTarget; control != null; control = control.parent as Control)
                if (control is SearchPanelControl panel) return panel;
            return null;
        }
    }
}
