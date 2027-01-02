using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Sheets;

namespace ArctisAurora.Core.UI.Notes
{
    // One row of the links panel: a file and what kind of link names it, or the heading over a group of them.
    public readonly struct LinkItem : IListItem
    {
        public readonly string text;
        public readonly string kind;
        public readonly PaletteRole ink;
        public readonly bool isHeading;

        // stands in for the links of a file that can have none
        public bool isNone { get; init; }

        // the file a press opens; null when the link names none
        public readonly string? opens;

        // its place in the list
        public object Key { get; }

        public LinkItem(int place, string heading)
        {
            Key = place;
            text = heading;
            kind = string.Empty;
            isHeading = true;
        }

        public LinkItem(int place, string text, LinkKind kind, string? opens)
        {
            Key = place;
            this.text = text;
            this.kind = kind.ToString().ToLowerInvariant();
            this.opens = opens;
            ink = opens != null && kind != LinkKind.Link ? PaletteRole.Ink : PaletteRole.MutedInk;
        }
    }

    // The backlinks and outgoing links of the focused pane's file, read from the link index of its vault and of the
    // vaults referencing it.
    [A_XSDType("LinksPanel", "UI")]
    public sealed class LinksPanelControl : StackPanelControl, ISidePanel
    {
        private static readonly LinkItem[] none = { new LinkItem(0, "No links") { isNone = true } };

        private static readonly Action<TabToolsControl.TabToolButton> open = button =>
        {
            if (ItemList.TryItem(button, out LinkItem item) && item.opens != null) LinkIndex.openFile?.Invoke(item.opens);
        };

        // the rows being shown, reused from one file to the next
        private LinkItem[] links = Array.Empty<LinkItem>();

        private readonly ContainerControl rows;
        private WorkspaceControl? workspace;

        // the file whose links show, and whether it had edits not on disk yet
        private string? shownPath;
        private bool wasUnsaved;

        // the editor last asked about, its file and unsaved state then, and whether the file had a link
        private IFileEditor? askedEditor;
        private string? askedPath;
        private bool askedUnsaved;
        private bool hasLinks;

        public override bool takesActiveControl => false;

        public LinksPanelControl()
        {
            ControlParts.Build(this);
            rows = (ContainerControl)FindByName("LinksPanel.Rows");
        }

        public void Opened()
        {
            SetTicking(true);
            Follow(Focused());
        }

        public void Closed() => SetTicking(false);

        // Whether a link goes to or from the file; read again for another file and after a save.
        public bool CanShow(IFileEditor? editor)
        {
            string? path = editor?.path;
            bool isUnsaved = IsUnsaved(editor);
            if (ReferenceEquals(editor, askedEditor) && path == askedPath && !(askedUnsaved && !isUnsaved))
            {
                askedUnsaved = isUnsaved;
                return hasLinks;
            }

            askedEditor = editor;
            askedPath = path;
            askedUnsaved = isUnsaved;
            // the headings count as two rows
            return hasLinks = Collect(path) > 2;
        }

        // Follows the focused pane's file and its saves.
        public override void OnTick()
        {
            base.OnTick();
            IFileEditor? editor = Focused();
            bool isUnsaved = IsUnsaved(editor);
            if (editor?.path != shownPath || wasUnsaved && !isUnsaved) Follow(editor);
            else wasUnsaved = isUnsaved;
        }

        // Edited since its last save, or that save is still being written.
        private static bool IsUnsaved(IFileEditor? editor) =>
            editor?.isDirty == true || editor is DocumentEditorControl { session.sync.isWriting: true };

        private IFileEditor? Focused()
        {
            if (workspace == null || workspace.destroyed) workspace = WorkspaceControl.Beside(this);
            return workspace?.FocusedEditor();
        }

        private void Follow(IFileEditor? editor)
        {
            shownPath = editor?.path;
            wasUnsaved = IsUnsaved(editor);
            Show(shownPath);
        }

        // Refreshes the indexes the file's links live in and fills the rows.
        public void Show(string? path)
        {
            int count = Collect(path);
            if (count == 0)
            {
                rows.Fill<LinkItem>(none);
                return;
            }
            rows.Fill<LinkItem>(links.AsSpan(0, count));
            for (int i = 0; i < count; i++)
                if (!links[i].isHeading) ((TabToolsControl.TabToolButton)((Control)rows.children[i]).FindByName("LinksPanel.Open")).pressed = open;
        }

        // Puts a file's rows in links and says how many there are.
        private int Collect(string? path)
        {
            if (path == null) return 0;

            List<LinkIndex> indexes = new List<LinkIndex>(4);
            AddIndex(path, indexes);
            if (SheetBook.referencingVaults?.Invoke(path) is IEnumerable<string> homes)
                foreach (string home in homes) AddIndex(home, indexes);
            if (indexes.Count == 0) return 0;

            List<LinkEdge> incoming = new List<LinkEdge>(16);
            for (int i = 0; i < indexes.Count; i++) incoming.AddRange(indexes[i].Incoming(path));
            IReadOnlyList<LinkEdge> outgoing = indexes[0].Outgoing(path);

            int count = incoming.Count + outgoing.Count + 2;
            if (links.Length < count) links = new LinkItem[count];
            int at = 0;
            links[at] = new LinkItem(at++, $"Backlinks ({incoming.Count})");
            for (int i = 0; i < incoming.Count; i++)
                links[at] = new LinkItem(at++, NameOf(incoming[i].source), incoming[i].kind, incoming[i].source);

            links[at] = new LinkItem(at++, $"Outgoing ({outgoing.Count})");
            for (int i = 0; i < outgoing.Count; i++)
                links[at] = new LinkItem(at++, outgoing[i].resolved is string target ? NameOf(target) : outgoing[i].target,
                    outgoing[i].kind, outgoing[i].resolved);
            return count;
        }

        // Refreshes the index of a file or vault and adds it, once.
        private static void AddIndex(string home, List<LinkIndex> indexes)
        {
            if (LinkIndex.indexOf?.Invoke(home) is not LinkIndex index || indexes.Contains(index)) return;

            index.Refresh();
            indexes.Add(index);
        }

        // A file's name without its type's suffix.
        public static string NameOf(string path)
        {
            string name = Path.GetFileName(path);
            string suffix = FileTypes.Of(path)?.suffix ?? Path.GetExtension(path);
            return name.Length > suffix.Length ? name[..^suffix.Length] : name;
        }
    }
}
