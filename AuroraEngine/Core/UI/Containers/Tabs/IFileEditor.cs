using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.EditingBar;

namespace ArctisAurora.Core.UI.Containers.Tabs
{
    // An editor a tab holds, as the tab, session and rename code see it.
    public interface IFileEditor
    {
        string? path { get; }

        bool isDirty { get; }

        void Save();

        // Follows a rename on disk.
        void Repath(string newPath, string name);

        SessionTab ViewState();

        void RestoreView(SessionTab view);

        // The tool group shown on the pane's tab row while this editor's tab is active.
        Control? tools => null;

        // What the editing bar's tools do with this editor; null for one that uses none of them.
        BarFunctions? bar => null;

        // What search looks through while this editor is focused; null for one it cannot.
        IFindable? findable => null;
    }
}
