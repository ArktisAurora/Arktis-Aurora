using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Graph
{
    // A link graph with its filters, search, zoom and the picked document's links: one vault's, kept in a graph file, or
    // the host's map over several, which has no file.
    [A_XSDType("GraphEditor", "UI")]
    public sealed class GraphEditorControl : StackPanelControl, IFileEditor
    {
        // what each chip is about
        private static readonly (GraphHidden which, string name, PaletteRole kind)[] filters =
        {
            (GraphHidden.Documents, "Documents", PaletteRole.Doc),
            (GraphHidden.Sheets, "Sheets", PaletteRole.Sheet),
            (GraphHidden.Papers, "LaTeX papers", PaletteRole.Tex),
            (GraphHidden.Planners, "Planners", PaletteRole.Planner),
            (GraphHidden.None, "", PaletteRole.None),
            (GraphHidden.Unlinked, "No links", PaletteRole.MutedInk),
            (GraphHidden.NotFound, "Not found", PaletteRole.Line)
        };

        // Set by the host: opens a file from a graph, in a pane beside it or in the graph's own.
        public static Action<GraphEditorControl, string, bool>? open;

        public GraphDocument document { get; private set; } = GraphDocument.Blank(null);
        public string? path { get; private set; }
        bool IFileEditor.isDirty => path != null && document.unsaved;
        bool IFileEditor.hasBar => false;

        // a file's vault; the map's vaults, and what keeps its settings
        private string? vault;
        private Func<LinkIndex[]>? gather;
        private Action<GraphDocument>? keep;

        // its parts, in Graph.ui.axml
        public GraphViewControl view { get; }
        private readonly LabelControl title;
        private readonly LabelControl zoom;
        private readonly ContainerControl chips;
        private readonly Control legend;
        private readonly ContainerControl legendRows;
        private readonly Control picked;
        private readonly ContainerControl head;
        private readonly ContainerControl links;

        // the rows being shown, reused from one pick to the next
        private readonly GraphFilterItem[] chipItems = new GraphFilterItem[filters.Length];
        private readonly GraphFilterItem[] legendItems = new GraphFilterItem[4];
        private readonly GraphPickItem[] headItem = new GraphPickItem[1];
        private readonly List<int> linked = new List<int>(16);
        private GraphLinkItem[] rows = Array.Empty<GraphLinkItem>();

        public GraphEditorControl()
        {
            ParseXML("graph", this);
            view = (GraphViewControl)FindByName("Graph.View");
            title = (LabelControl)FindByName("Graph.Title");
            zoom = (LabelControl)FindByName("Graph.Zoom");
            chips = (ContainerControl)FindByName("Graph.Filters");
            legend = FindByName("Graph.Legend");
            legendRows = (ContainerControl)FindByName("Graph.LegendRows");
            picked = FindByName("Graph.Picked");
            head = (ContainerControl)FindByName("Graph.Head");
            links = (ContainerControl)FindByName("Graph.Links");
            ((TextBoxControl)FindByName("Graph.Search")).onEdited = view.Find;

            view.Attach();
            Action showPicked = () => { if (!destroyed) ShowPicked(); };
            view.onPicked = () => Engine.Post(showPicked);
            view.onOpened = node => Open(node, false);
            view.onDropped = Dropped;
            view.onZoomed = ShowZoom;
            ShowZoom();
            TabViewControl.activeChanged += Activated;
        }

        public override void OnDestroy()
        {
            TabViewControl.activeChanged -= Activated;
            base.OnDestroy();
        }

        public void LoadPath(string graphPath)
        {
            path = Path.GetFullPath(graphPath);
            document = GraphDocument.Load(path);
            title.text = document.name ?? LinksPanelControl.NameOf(path);
            Rebuild();
        }

        // Shows a map with no file of its own: gather gives its vaults' indexes, keep saves its settings. It is built when
        // its tab comes to the front.
        public void ShowMap(string name, GraphDocument settings, Func<LinkIndex[]> gather, Action<GraphDocument> keep)
        {
            document = settings;
            title.text = name;
            this.gather = gather;
            this.keep = keep;
        }

        private void Activated(TabViewControl pane)
        {
            if (pane.activeItem != null && TabViewControl.FileEditorOf(pane.activeItem) == this) Rebuild();
        }

        // Refreshes the link indexes and builds the graph from them.
        public void Rebuild()
        {
            view.Build(Indexes(), path == null);
            ShowSettings();
            ShowPicked();
        }

        // Shows what the settings hide and pin, without building the graph again.
        public void ShowSettings()
        {
            view.Filter(document.hidden);
            for (int i = 0; i < view.nodeCount; i++)
                if (document.pins.TryGetValue(PinKey(i), out Vector2 pin)) view.layout.Pin(i, pin);
            ShowFilters();
        }

        private LinkIndex[] Indexes()
        {
            if (gather != null) return gather();

            LinkIndex? index = path == null ? null : LinkIndex.indexOf?.Invoke(path);
            vault = index?.vault;
            return index == null ? Array.Empty<LinkIndex>() : new[] { index };
        }

        #region ---- settings ----
        // A file's pins go by the path inside its vault, the map's by the whole one.
        private string PinKey(int node) =>
            vault == null || view.IsMissing(node) ? view.KeyOf(node) : Path.GetRelativePath(vault, view.KeyOf(node));

        private void Dropped(int node)
        {
            document.pins[PinKey(node)] = view.layout.position[node];
            Changed();
        }

        private void Changed()
        {
            document.unsaved = true;
            if (path == null) Save();
        }

        private void Toggle(GraphHidden which)
        {
            document.hidden ^= which;
            view.Filter(document.hidden);
            ShowFilters();
            Changed();
        }
        #endregion

        #region ---- showing ----
        private void ShowZoom() => zoom.text = $"{MathF.Round(view.scale * 100f)}%";

        private void ShowFilters()
        {
            for (int i = 0; i < filters.Length; i++)
            {
                (GraphHidden which, string name, PaletteRole kind) = filters[i];
                int held = view.CountOf(which);
                chipItems[i] = new GraphFilterItem(which, name, held, kind, (document.hidden & which) == 0);
                if (i < legendItems.Length) legendItems[i] = new GraphFilterItem(which, name, held, kind, true);
            }
            chips.Fill<GraphFilterItem>(chipItems);
            legendRows.Fill<GraphFilterItem>(legendItems);
        }

        // Shows the picked document and its links, or the legend.
        private void ShowPicked()
        {
            int node = view.picked;
            if (node < 0)
            {
                picked.Hide();
                legend.Show();
                return;
            }

            int count = view.DegreeOf(node);
            string word = view.WordOf(node);
            string held = count == 1 ? "1 link" : $"{count} links";
            bool isMissing = view.IsMissing(node);
            string meta = isMissing ? $"{word} · {held}" : $"{word} · {Path.GetFileName(Path.GetDirectoryName(view.KeyOf(node)))} · {held}";
            headItem[0] = new GraphPickItem(view.KeyOf(node), view.LabelOf(node), meta, view.RoleAt(node), isMissing);
            head.Fill<GraphPickItem>(headItem);

            if (rows.Length < count * 2 + 4) rows = new GraphLinkItem[count * 2 + 4];
            int at = 0;
            AddRows("Links to", node, true, ref at);
            AddRows("Linked from", node, false, ref at);
            links.Fill<GraphLinkItem>(rows.AsSpan(0, at));
            legend.Hide();
            picked.Show();
        }

        private void AddRows(string heading, int node, bool outgoing, ref int at)
        {
            view.Collect(node, outgoing, linked);
            rows[at] = new GraphLinkItem(at++, $"{heading} · {linked.Count}", true);
            if (linked.Count == 0) rows[at] = new GraphLinkItem(at++, "None", false);
            for (int i = 0; i < linked.Count; i++)
                rows[at] = new GraphLinkItem(at++, linked[i], view.LabelOf(linked[i]), view.WordOf(linked[i]), view.RoleAt(linked[i]));
        }
        #endregion

        #region ---- actions ----
        [A_XSDActionDependency("Graph.Filter", "UI", "Shows or hides what the clicked chip of a graph is about")]
        public static void Filter()
        {
            if (Pressed() is not GraphEditorControl graph || !ItemList.TryItem(UIEngine.pressTarget, out GraphFilterItem item)) return;

            Engine.Post(() => graph.Toggle(item.which));
        }

        [A_XSDActionDependency("Graph.ZoomOut", "UI", "Makes a graph smaller")]
        public static void ZoomOut() => Pressed()?.view.ZoomOut();

        [A_XSDActionDependency("Graph.ZoomIn", "UI", "Makes a graph larger")]
        public static void ZoomIn() => Pressed()?.view.ZoomIn();

        [A_XSDActionDependency("Graph.Fit", "UI", "Brings the whole graph into view")]
        public static void Fit() => Pressed()?.view.Fit();

        [A_XSDActionDependency("Graph.PickRow", "UI", "Picks the document of the clicked row on its graph")]
        public static void PickRow()
        {
            if (Pressed() is not GraphEditorControl graph || !ItemList.TryItem(UIEngine.pressTarget, out GraphLinkItem item)) return;

            string key = graph.view.KeyOf(item.node);
            Engine.Post(() =>
            {
                if (item.node < graph.view.nodeCount && graph.view.KeyOf(item.node) == key) graph.view.Pick(item.node);
            });
        }

        [A_XSDActionDependency("Graph.Open", "UI", "Opens the document picked on a graph")]
        public static void OpenPicked()
        {
            if (Pressed() is GraphEditorControl graph) graph.Open(graph.view.picked, false);
        }

        [A_XSDActionDependency("Graph.OpenBeside", "UI", "Opens the document picked on a graph in a pane beside it")]
        public static void OpenBeside()
        {
            if (Pressed() is GraphEditorControl graph) graph.Open(graph.view.picked, true);
        }

        // Opened once the click is done with, as that can close this graph's tab.
        private void Open(int node, bool beside)
        {
            if (node < 0 || view.IsMissing(node)) return;

            string file = view.KeyOf(node);
            Engine.Post(() => open?.Invoke(this, file, beside));
        }

        private static GraphEditorControl? Pressed()
        {
            for (Control? c = UIEngine.pressTarget; c != null; c = c.parent as Control)
                if (c is GraphEditorControl graph) return graph;
            return null;
        }
        #endregion

        #region ---- file ----
        public void Save()
        {
            if (path != null) document.Save(path);
            else keep?.Invoke(document);
            document.unsaved = false;
        }

        public void Repath(string newPath, string name)
        {
            path = newPath;
            document.name = name;
            title.text = name;
        }

        public SessionTab ViewState() => new SessionTab();

        public void RestoreView(SessionTab view) { }
        #endregion
    }
}
