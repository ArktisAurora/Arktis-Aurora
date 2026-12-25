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

        // What the editing bar's tools do with this editor; null for one that uses none of them.
        BarFunctions? bar => null;

        // Whether the window has its editing bar while this editor is focused.
        bool hasBar => true;

        // What search looks through while this editor is focused; null for one it cannot.
        IFindable? findable => null;

        // Where the caret is, for the status bar; asked every frame.
        CaretPlace place => default;
    }
}
