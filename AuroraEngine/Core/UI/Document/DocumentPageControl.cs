using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.Document
{
    // What a page shows: the view its file is drawn by, or what stands in for it.
    public enum PagePart
    {
        Note, Sheet, Planner, Loading, Failed, None
    }

    // One part of a page. A view stays once it is built, hidden while the page shows something else.
    public readonly struct PagePartItem : IListItem
    {
        public readonly PagePart part;
        public readonly string name;
        public readonly bool isHidden;

        public object Key { get; }
        public bool IsNote => part == PagePart.Note;
        public bool IsSheet => part == PagePart.Sheet;
        public bool IsPlanner => part == PagePart.Planner;
        public bool IsLoading => part == PagePart.Loading;

        public PagePartItem(object key, PagePart part, string name, bool isHidden)
        {
            Key = key;
            this.part = part;
            this.name = name;
            this.isHidden = isHidden;
        }
    }

    // A file's first page, read off the main thread and drawn read-only. A light sweeps across it while it is read; a
    // broken picture and the file's name stand there when it cannot be.
    [A_XSDType("DocumentPage", "UI")]
    public sealed class DocumentPageControl : OverlayControl
    {
        private static readonly LogChannel Log = LogChannel.For("UI");

        [A_XSDElementProperty("NoteZoom", "UI", "What a note's text is drawn at, 1 being its own size.")]
        public float noteZoom;

        [A_XSDElementProperty("Entries", "UI", "The most paragraphs, tables and other entries read of a note, and rows of a table in it.")]
        public int entries;

        // what the page shows now
        public PagePart shown { get; private set; } = PagePart.None;

        // when the note says it was created, ISO 8601; null for a file that does not say
        public string? created { get; private set; }

        // the parts built so far, in order
        private static readonly object[] keys = { PagePart.Note, PagePart.Sheet, PagePart.Planner, PagePart.Loading, PagePart.Failed };
        private readonly PagePartItem[] parts = new PagePartItem[keys.Length];
        private readonly bool[] isBuilt = new bool[keys.Length];

        // the last thing asked for, and the sheet read for it
        private int asked;
        private SheetDocument? visiting;

        public DocumentPageControl() => ControlParts.Build(this);

        public override void OnDestroy()
        {
            asked++;
            Leave();
            base.OnDestroy();
        }

        // Shows a file's first page as soon as it is read.
        public void Show(string path)
        {
            int ask = ++asked;
            Leave();
            if (SheetBook.Loaded(path) is SheetDocument loaded)
            {
                ((SheetEditorControl)Put(PagePart.Sheet, "")).Load(loaded);
                return;
            }

            Put(PagePart.Loading, "");
            byte[]? vaultKey = VaultLock.KeyFor(path);
            int most = entries;
            Task.Run(() =>
            {
                DocumentHead head = default;
                try
                {
                    head = DocumentHead.Read(path, vaultKey, most);
                }
                catch (Exception e)
                {
                    Log.Warn($"No first page of '{path}': {e.Message}");
                }
                Engine.Post(() =>
                {
                    if (ask == asked && !destroyed) Take(path, head);
                });
            });
        }

        // Shows nothing, and drops whatever is still being read.
        public void Clear()
        {
            asked++;
            Leave();
            Put(PagePart.None, "");
        }

        private void Take(string path, in DocumentHead head)
        {
            if (head.note != null)
            {
                DocumentEditorControl note = (DocumentEditorControl)Put(PagePart.Note, "");
                note.zoomOverride = noteZoom;
                note.LoadSession(new DocumentEditSession(head.note, path));
                created = head.note.created;
            }
            else if (head.sheet != null)
            {
                visiting = head.sheet;
                SheetBook.Visit(head.sheet);
                ((SheetEditorControl)Put(PagePart.Sheet, "")).Load(head.sheet);
            }
            else if (head.planner != null)
            {
                PlannerEditorControl planner = (PlannerEditorControl)Put(PagePart.Planner, "");
                planner.Load(head.planner);
                planner.ShowStart();
            }
            else Put(PagePart.Failed, Path.GetFileName(path));
        }

        private void Leave()
        {
            if (visiting != null) SheetBook.Leave(visiting);
            visiting = null;
        }

        // Shows one part and hides the views built before it.
        private Control? Put(PagePart part, string name)
        {
            shown = part;
            created = null;
            int at = -1;
            int n = 0;
            for (int i = 0; i < keys.Length; i++)
            {
                bool isShown = i == (int)part;
                if (isShown && i < (int)PagePart.Loading) isBuilt[i] = true;
                if (!isShown && !isBuilt[i]) continue;

                if (isShown) at = n;
                parts[n++] = new PagePartItem(keys[i], (PagePart)i, name, !isShown);
            }
            Fill<PagePartItem>(parts.AsSpan(0, n));
            return at < 0 ? null : (Control)children[children.Count - n + at];
        }
    }
}
