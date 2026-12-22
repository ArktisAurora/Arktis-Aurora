using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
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

        // the file a press opens; null when the link names none
        public readonly string? opens;

        // its place in the list, as one file can link to another more than once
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

    // A file's backlinks and outgoing links, read from the link index of its vault and of the vaults referencing it.
    [A_XSDType("LinksPanel", "UI")]
    public sealed class LinksPanelControl : StackPanelControl
    {
        private static readonly Action<TabToolsControl.TabToolButton> open = button =>
        {
            if (ItemList.TryItem(button, out LinkItem item) && item.opens != null) LinkIndex.openFile?.Invoke(item.opens);
        };

        public LinksPanelControl() => ControlParts.Build(this);

        // Refreshes the indexes the file's links live in and fills the rows.
        public void Show(string? path)
        {
            LinkItem[] items = Items(path);
            Fill<LinkItem>(items);
            for (int i = 0; i < items.Length; i++)
                if (!items[i].isHeading) ((TabToolsControl.TabToolButton)((Control)children[i]).FindByName("LinksPanel.Open")).pressed = open;
        }

        private static LinkItem[] Items(string? path)
        {
            if (path == null) return Array.Empty<LinkItem>();

            List<LinkIndex> indexes = new List<LinkIndex>();
            foreach (string home in new[] { path }.Concat(SheetBook.referencingVaults?.Invoke(path) ?? Enumerable.Empty<string>()))
                if (LinkIndex.indexOf?.Invoke(home) is LinkIndex index && !indexes.Contains(index))
                {
                    index.Refresh();
                    indexes.Add(index);
                }
            if (indexes.Count == 0) return Array.Empty<LinkItem>();

            List<LinkEdge> incoming = indexes.SelectMany(index => index.Incoming(path)).ToList();
            IReadOnlyList<LinkEdge> outgoing = indexes[0].Outgoing(path);

            LinkItem[] items = new LinkItem[incoming.Count + outgoing.Count + 2];
            int at = 0;
            items[at] = new LinkItem(at++, $"Backlinks ({incoming.Count})");
            for (int i = 0; i < incoming.Count; i++)
                items[at] = new LinkItem(at++, NameOf(incoming[i].source), incoming[i].kind, incoming[i].source);

            items[at] = new LinkItem(at++, $"Outgoing ({outgoing.Count})");
            for (int i = 0; i < outgoing.Count; i++)
                items[at] = new LinkItem(at++, outgoing[i].resolved is string target ? NameOf(target) : outgoing[i].target,
                    outgoing[i].kind, outgoing[i].resolved);
            return items;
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
