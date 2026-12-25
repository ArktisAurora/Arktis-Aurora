using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.EngineWork;
using System.Numerics;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.UI.Graph
{
    // Files as nodes and their links as edges, laid out by force, panned, zoomed and picked by pointer.
    [A_XSDType("GraphView", "UI")]
    public sealed class GraphViewControl : ContainerControl
    {
        // One edge, node or name of the graph.
        private readonly struct GraphPart
        {
            public readonly string text;
            public readonly PaletteRole role;

            public GraphPart(PaletteRole role, string text = "")
            {
                this.role = role;
                this.text = text;
            }
        }

        private enum NodeKind { File, Boundary, Ghost, Sealed }

        private readonly record struct Node(string key, string label, NodeKind kind, PaletteRole role);

        // the pair a link joins, for drawing, and which of its ends holds a link to the other
        private struct Edge
        {
            public int a;
            public int b;
            public bool strong;
            public bool fromA;
            public bool fromB;
        }

        #region ---- written sizes ----
        [A_XSDElementProperty("NodeSize", "UI", "Size of a node with no links in pixels.")]
        public float nodeSize;
        [A_XSDElementProperty("NodeGrowth", "UI", "How much each link adds to its node's size, in pixels.")]
        public float nodeGrowth;
        [A_XSDElementProperty("MaxNodeSize", "UI", "Largest a node gets in pixels.")]
        public float maxNodeSize;
        [A_XSDElementProperty("MinShownSize", "UI", "Smallest a node is drawn, however far out the view is, in pixels.")]
        public float minShownSize;
        [A_XSDElementProperty("EdgeWidth", "UI", "Width of a link's line in pixels.")]
        public float edgeWidth;
        [A_XSDElementProperty("LitEdgeWidth", "UI", "Width of the line of a link of the lit node in pixels.")]
        public float litEdgeWidth;
        [A_XSDElementProperty("LabelGap", "UI", "Space between a node and its name in pixels.")]
        public float labelGap;
        [A_XSDElementProperty("RingReach", "UI", "How far outside a node its ring ends, in pixels.")]
        public float ringReach;

        // pointer
        [A_XSDElementProperty("GripSize", "UI", "How far outside a node a press still takes it, in pixels.")]
        public float gripSize;
        [A_XSDElementProperty("DragDistance", "UI", "How far a press moves before it drags, in pixels.")]
        public float dragDistance;

        // view
        [A_XSDElementProperty("LabelZoom", "UI", "The scale names are shown from.")]
        public float labelZoom;
        [A_XSDElementProperty("MinZoom", "UI", "Smallest scale of the view.")]
        public float minZoom;
        [A_XSDElementProperty("MaxZoom", "UI", "Largest scale of the view.")]
        public float maxZoom;
        [A_XSDElementProperty("ZoomStep", "UI", "What one tick of the wheel multiplies the scale by.")]
        public float zoomStep;
        [A_XSDElementProperty("ButtonStep", "UI", "What one press of a zoom button adds to the scale.")]
        public float buttonStep;
        [A_XSDElementProperty("ZoomTime", "UI", "How long a zoom button's change takes, in seconds.")]
        public float zoomTime;
        [A_XSDElementProperty("FitMargin", "UI", "Space Fit leaves around the graph in pixels.")]
        public float fitMargin;
        #endregion

        private static readonly Vector2 unbounded = new Vector2(float.MaxValue, float.MaxValue);

        // the graph built from the link indexes
        private readonly List<Node> nodes = new List<Node>(64);
        private readonly List<Edge> edges = new List<Edge>(64);
        private int[] degree = Array.Empty<int>();
        private bool[] shown = Array.Empty<bool>();
        private bool[] near = Array.Empty<bool>();
        private bool[] matches = Array.Empty<bool>();
        public GraphLayout layout { get; private set; } = new GraphLayout(0, Array.Empty<(int, int)>());

        // what is left out, and what is looked for
        private GraphHidden hiding;
        private string query = "";

        // the layout point at the view's centre and the scale, and what they are on their way from and to
        private Vector2 pan;
        private float zoom = 1f;
        private Vector2 fromPan;
        private Vector2 toPan;
        private float fromZoom = 1f;
        private float toZoom = 1f;
        private float eased = 1f;

        // pointer
        private int hovered = -1;
        private int dragged = -1;
        private bool panning;
        private bool moved;
        private bool repeats;
        private Vector2 pressPoint;
        private Vector2 pressPan;

        // what it draws, in Graph.ui.axml
        private PartsControl dimEdgeParts = null!;
        private PartsControl edgeParts = null!;
        private PartsControl litEdgeParts = null!;
        private PartsControl dimNodeParts = null!;
        private PartsControl nodeParts = null!;
        private PartsControl ringParts = null!;
        private PartsControl dimLabelParts = null!;
        private PartsControl labelParts = null!;

        // told of a pick, a node opened by a double click, a node dropped and a new scale
        internal Action? onPicked;
        internal Action<int>? onOpened;
        internal Action<int>? onDropped;
        internal Action? onZoomed;

        public int picked { get; private set; } = -1;

        public int nodeCount => nodes.Count;

        // what is on screen
        public int shownNodes { get; private set; }
        public int shownDocuments { get; private set; }
        public int shownLinks { get; private set; }

        // the scale it has or is on its way to
        public float scale => toZoom;

        // Finds its parts once they are read.
        internal void Attach()
        {
            dimEdgeParts = (PartsControl)FindByName("Graph.DimEdges");
            edgeParts = (PartsControl)FindByName("Graph.Edges");
            litEdgeParts = (PartsControl)FindByName("Graph.LitEdges");
            dimNodeParts = (PartsControl)FindByName("Graph.DimNodes");
            nodeParts = (PartsControl)FindByName("Graph.Nodes");
            ringParts = (PartsControl)FindByName("Graph.Rings");
            dimLabelParts = (PartsControl)FindByName("Graph.DimLabels");
            labelParts = (PartsControl)FindByName("Graph.Labels");
        }

        #region ---- queries ----
        public string KeyOf(int node) => nodes[node].key;

        public string LabelOf(int node) => nodes[node].label;

        public int DegreeOf(int node) => degree[node];

        public bool IsShown(int node) => shown[node];

        public bool IsMissing(int node) => nodes[node].kind == NodeKind.Ghost;

        // The palette role a node is drawn in.
        public PaletteRole RoleAt(int node) => nodes[node].kind switch
        {
            NodeKind.Boundary or NodeKind.Sealed => PaletteRole.MutedInk,
            NodeKind.Ghost => PaletteRole.Line,
            _ => nodes[node].role
        };

        // What kind of document a node is.
        public string WordOf(int node) => nodes[node].kind == NodeKind.Ghost ? "Not found" : nodes[node].role switch
        {
            PaletteRole.Sheet => "Sheet",
            PaletteRole.Tex => "LaTeX paper",
            PaletteRole.Planner => "Planner",
            PaletteRole.Graph => "Graph",
            _ => "Document"
        };

        // How many nodes one of the filters is about.
        public int CountOf(GraphHidden which)
        {
            int count = 0;
            for (int i = 0; i < degree.Length; i++)
                if ((FiltersOf(i) & which) != 0) count++;
            return count;
        }

        // The nodes a node links to, or those linking to it.
        internal void Collect(int node, bool outgoing, List<int> found)
        {
            found.Clear();
            ReadOnlySpan<Edge> edgeSpan = CollectionsMarshal.AsSpan(edges);
            for (int e = 0; e < edgeSpan.Length; e++)
            {
                ref readonly Edge edge = ref edgeSpan[e];
                if (edge.a == node && (outgoing ? edge.fromA : edge.fromB)) found.Add(edge.b);
                else if (edge.b == node && (outgoing ? edge.fromB : edge.fromA)) found.Add(edge.a);
            }
        }

        internal static PaletteRole RoleOf(string file) => FileTypes.KindOf(file) switch
        {
            FileKind.Sheet => PaletteRole.Sheet,
            FileKind.Planner => PaletteRole.Planner,
            FileKind.Tex => PaletteRole.Tex,
            FileKind.Graph => PaletteRole.Graph,
            _ => SheetCsv.IsCsv(file) ? PaletteRole.Sheet : PaletteRole.Doc
        };

        private GraphHidden FiltersOf(int node)
        {
            if (nodes[node].kind == NodeKind.Ghost) return GraphHidden.NotFound;

            GraphHidden kind = nodes[node].role switch
            {
                PaletteRole.Doc => GraphHidden.Documents,
                PaletteRole.Sheet => GraphHidden.Sheets,
                PaletteRole.Tex => GraphHidden.Papers,
                PaletteRole.Planner => GraphHidden.Planners,
                _ => GraphHidden.None
            };
            return degree[node] == 0 ? kind | GraphHidden.Unlinked : kind;
        }
        #endregion

        #region ---- graph ----
        // The key of a link's target that isn't there; spansVaults tells the same name in two vaults apart.
        internal static string MissingKey(string vault, string target, bool spansVaults) =>
            spansVaults ? "?" + vault + "|" + target : "?" + target;

        // Refreshes the indexes and builds the nodes, edges and layout from them.
        internal void Build(LinkIndex[] indexes, bool spansVaults)
        {
            string? keptKey = picked >= 0 ? nodes[picked].key : null;
            nodes.Clear();
            edges.Clear();
            Dictionary<string, int> nodeOfKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<(int, int), int> edgeAt = new Dictionary<(int, int), int>();

            for (int i = 0; i < indexes.Length; i++)
            {
                LinkIndex index = indexes[i];
                index.Refresh();
                foreach (string file in index.Files())
                    NodeFor(nodeOfKey, file, LinksPanelControl.NameOf(file), index.IsSealed(file) ? NodeKind.Sealed : NodeKind.File, RoleOf(file));
            }

            for (int i = 0; i < indexes.Length; i++)
            {
                LinkIndex index = indexes[i];
                string inside = Path.TrimEndingDirectorySeparator(index.vault) + Path.DirectorySeparatorChar;
                foreach (string file in index.Files())
                {
                    int from = nodeOfKey[file];
                    IReadOnlyList<LinkEdge> links = index.Outgoing(file);
                    for (int k = 0; k < links.Count; k++)
                    {
                        LinkEdge link = links[k];
                        int to;
                        if (link.resolved is string target)
                        {
                            bool isInside = target.StartsWith(inside, StringComparison.OrdinalIgnoreCase);
                            to = NodeFor(nodeOfKey, target, LinksPanelControl.NameOf(target), isInside ? NodeKind.File : NodeKind.Boundary, RoleOf(target));
                        }
                        else to = NodeFor(nodeOfKey, MissingKey(index.vault, link.target, spansVaults), link.target, NodeKind.Ghost, PaletteRole.Line);
                        if (to != from) Join(edgeAt, from, to, link.kind != LinkKind.Link);
                    }
                }
            }

            degree = new int[nodes.Count];
            (int a, int b)[] pairs = new (int, int)[edges.Count];
            for (int e = 0; e < pairs.Length; e++)
            {
                pairs[e] = (edges[e].a, edges[e].b);
                degree[pairs[e].a]++;
                degree[pairs[e].b]++;
            }
            layout = new GraphLayout(nodes.Count, pairs);
            shown = new bool[nodes.Count];
            near = new bool[nodes.Count];
            matches = new bool[nodes.Count];
            hovered = -1;
            dragged = -1;
            picked = keptKey != null && nodeOfKey.TryGetValue(keptKey, out int kept) ? kept : -1;
            Filter(hiding);
            Find(query);
            Light();
            SetTicking(true);
            InvalidateLayout();
        }

        private int NodeFor(Dictionary<string, int> nodeOfKey, string key, string label, NodeKind kind, PaletteRole role)
        {
            if (nodeOfKey.TryGetValue(key, out int found)) return found;

            nodeOfKey[key] = nodes.Count;
            nodes.Add(new Node(key, label, kind, role));
            return nodes.Count - 1;
        }

        private void Join(Dictionary<(int, int), int> edgeAt, int from, int to, bool strong)
        {
            (int, int) pair = (Math.Min(from, to), Math.Max(from, to));
            if (!edgeAt.TryGetValue(pair, out int at))
            {
                edgeAt[pair] = at = edges.Count;
                edges.Add(new Edge { a = pair.Item1, b = pair.Item2 });
            }

            ref Edge edge = ref CollectionsMarshal.AsSpan(edges)[at];
            edge.strong |= strong;
            if (from == edge.a) edge.fromA = true;
            else edge.fromB = true;
        }

        // Leaves out what the filters hide; nothing else moves.
        internal void Filter(GraphHidden hiding)
        {
            this.hiding = hiding;
            shownNodes = 0;
            shownDocuments = 0;
            shownLinks = 0;
            for (int i = 0; i < shown.Length; i++)
            {
                shown[i] = (FiltersOf(i) & hiding) == 0;
                if (!shown[i]) continue;

                shownNodes++;
                if (nodes[i].kind != NodeKind.Ghost) shownDocuments++;
            }
            for (int e = 0; e < edges.Count; e++)
                if (shown[edges[e].a] && shown[edges[e].b]) shownLinks++;
            InvalidateArrange();
        }

        // Lights the nodes whose names hold the text.
        internal void Find(string text)
        {
            query = text.Trim();
            for (int i = 0; i < matches.Length; i++)
                matches[i] = query.Length > 0 && nodes[i].label.Contains(query, StringComparison.OrdinalIgnoreCase);
            InvalidateArrange();
        }

        // Picks a node; -1 for none.
        public void Pick(int node)
        {
            if (node == picked) return;

            picked = node;
            Light();
            onPicked?.Invoke();
        }

        // Marks the node under the pointer, else the picked one, and those it is linked with.
        private void Light()
        {
            bool[] near = this.near;
            Array.Clear(near);
            int focus = Focus;
            if (focus >= 0)
            {
                near[focus] = true;
                ReadOnlySpan<Edge> edgeSpan = CollectionsMarshal.AsSpan(edges);
                for (int e = 0; e < edgeSpan.Length; e++)
                {
                    ref readonly Edge edge = ref edgeSpan[e];
                    if (edge.a == focus) near[edge.b] = true;
                    else if (edge.b == focus) near[edge.a] = true;
                }
            }
            InvalidateArrange();
        }

        private int Focus => hovered >= 0 ? hovered : picked >= 0 && shown[picked] ? picked : -1;
        #endregion

        #region ---- view ----
        internal void ZoomIn() => Ease(pan, MathF.Round((toZoom + buttonStep) * 10f) * 0.1f);

        internal void ZoomOut() => Ease(pan, MathF.Round((toZoom - buttonStep) * 10f) * 0.1f);

        // Brings everything shown into view, never larger than written.
        internal void Fit()
        {
            Vector2 min = unbounded, max = -unbounded;
            Vector2[] position = layout.position;
            for (int i = 0; i < position.Length; i++)
            {
                if (!shown[i]) continue;

                min = Vector2.Min(min, position[i]);
                max = Vector2.Max(max, position[i]);
            }
            if (min.X > max.X) return;

            Vector2 size = Vector2.Max(max - min, Vector2.One);
            float room = MathF.Min((arrangedRect.width - fitMargin * 2f) / size.X, (arrangedRect.height - fitMargin * 2f) / size.Y);
            Ease((min + max) * 0.5f, MathF.Min(1f, room));
        }

        private void Ease(Vector2 pan, float zoom)
        {
            fromPan = this.pan;
            fromZoom = this.zoom;
            toPan = pan;
            toZoom = Math.Clamp(zoom, minZoom, maxZoom);
            eased = 0f;
            SetTicking(true);
            onZoomed?.Invoke();
        }

        // Stops a change on its way, where it is.
        private void Hold()
        {
            eased = 1f;
            toZoom = zoom;
        }

        public override void OnTick()
        {
            base.OnTick();
            if (layout.settled && dragged < 0 && eased >= 1f)
            {
                SetTicking(false);
                return;
            }

            if (!layout.settled) layout.Step();
            if (eased < 1f)
            {
                eased = MathF.Min(1f, eased + (float)Engine.deltaTime.TotalSeconds / zoomTime);
                float left = 1f - eased;
                float share = 1f - left * left * left;
                pan = Vector2.Lerp(fromPan, toPan, share);
                zoom = eased < 1f ? fromZoom + (toZoom - fromZoom) * share : toZoom;
            }
            WorkScheduler.RequestFrameAt(Engine.totalTime + 0.001);
            InvalidateArrange();
        }
        #endregion

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            for (int i = 0; i < children.Count; i++)
                if (children[i] is Control control) control.Measure(unbounded);
            arrange.desired = availableSize;
            return availableSize;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Arrange(finalRect);

            PartsControl dimEdgeParts = this.dimEdgeParts;
            PartsControl edgeParts = this.edgeParts;
            PartsControl litEdgeParts = this.litEdgeParts;
            PartsControl dimNodeParts = this.dimNodeParts;
            PartsControl nodeParts = this.nodeParts;
            PartsControl ringParts = this.ringParts;
            PartsControl dimLabelParts = this.dimLabelParts;
            PartsControl labelParts = this.labelParts;
            Vector2 centre = Centre;
            Vector2 pan = this.pan;
            float zoom = this.zoom;
            int focus = Focus;
            int picked = this.picked;
            bool isFinding = query.Length > 0;
            bool[] shown = this.shown;
            bool[] near = this.near;
            bool[] matches = this.matches;
            Vector2[] position = layout.position;
            ReadOnlySpan<Edge> edgeSpan = CollectionsMarshal.AsSpan(edges);
            ReadOnlySpan<Node> nodeSpan = CollectionsMarshal.AsSpan(nodes);

            float hairline = UIScaling.Hairline(this, edgeWidth);
            float litLine = UIScaling.Hairline(this, litEdgeWidth);
            for (int e = 0; e < edgeSpan.Length; e++)
            {
                ref readonly Edge edge = ref edgeSpan[e];
                int a = edge.a, b = edge.b;
                if (!shown[a] || !shown[b]) continue;

                bool isLit = focus >= 0 && (a == focus || b == focus);
                PaletteRole role = isLit ? PaletteRole.Accent : edge.strong ? PaletteRole.MutedInk : PaletteRole.Line;
                PartsControl layer = isLit ? litEdgeParts : focus >= 0 || isFinding ? dimEdgeParts : edgeParts;
                Control part = layer.Next(new GraphPart(role));
                float thick = isLit ? litLine : hairline;
                Vector2 from = centre + (position[a] - pan) * zoom;
                Vector2 d = (position[b] - position[a]) * zoom;
                float length = d.Length();
                part.rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(d.Y, d.X));
                Vector2 mid = from + d * 0.5f;
                part.Arrange(new LayoutRect(mid.X - length * 0.5f, mid.Y - thick * 0.5f, length, thick));
            }

            for (int i = 0; i < nodeSpan.Length; i++)
            {
                if (!shown[i]) continue;

                ref readonly Node node = ref nodeSpan[i];
                float size = Size(i);
                Vector2 at = centre + (position[i] - pan) * zoom;
                bool isLit = focus >= 0 ? near[i] : !isFinding || matches[i];
                (isLit ? nodeParts : dimNodeParts).Next(new GraphPart(RoleAt(i))).Arrange(new LayoutRect(at.X - size * 0.5f, at.Y - size * 0.5f, size, size));

                if (i == picked || matches[i])
                {
                    float ring = size + ringReach * 2f;
                    ringParts.Next(new GraphPart(i == picked ? PaletteRole.Accent : PaletteRole.Ink)).Arrange(new LayoutRect(at.X - ring * 0.5f, at.Y - ring * 0.5f, ring, ring));
                }

                if (zoom < labelZoom && !(isLit && (focus >= 0 || isFinding))) continue;
                Control text = (isLit ? labelParts : dimLabelParts).Next(new GraphPart(node.kind == NodeKind.File ? PaletteRole.Ink : PaletteRole.MutedInk, node.label));
                text.Measure(unbounded);
                Vector2 extent = text.DesiredSize;
                text.Arrange(new LayoutRect(at.X - extent.X * 0.5f, at.Y + size * 0.5f + labelGap, extent.X, extent.Y));
            }

            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Settle(finalRect);
        }

        private Vector2 Centre => new Vector2(arrangedRect.x + arrangedRect.width * 0.5f, arrangedRect.y + arrangedRect.height * 0.5f);

        private float Size(int node) => MathF.Max(minShownSize, MathF.Min(maxNodeSize, nodeSize + nodeGrowth * degree[node]) * zoom);

        // A node's position on screen, and a screen point's in the layout.
        public Vector2 Screen(int node) => Centre + (layout.position[node] - pan) * zoom;

        private Vector2 ToLayout(in Vector2 point) => pan + (point - Centre) / zoom;
        #endregion

        #region ---- pointer ----
        // The topmost node under a point; -1 for none.
        public int NodeAt(in Vector2 point)
        {
            Vector2 at = ToLayout(in point);
            float toLayout = 1f / zoom;
            Vector2[] position = layout.position;
            for (int i = position.Length - 1; i >= 0; i--)
                if (shown[i] && Vector2.Distance(at, position[i]) <= (Size(i) * 0.5f + gripSize) * toLayout) return i;
            return -1;
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            base.OnPointerPress(e);
            if (e.button != PointerEvent.leftButton) return false;

            Hold();
            pressPoint = e.point;
            pressPan = pan;
            moved = false;
            dragged = NodeAt(e.point);
            panning = dragged < 0;
            StartDrag();
            return true;
        }

        // Drags a node, pinning it, or pans the view.
        public override void OnDrag(PointerEvent e)
        {
            base.OnDrag(e);
            moved |= Vector2.Distance(e.point, pressPoint) > dragDistance;
            if (!moved) return;

            if (dragged >= 0)
            {
                layout.Pin(dragged, ToLayout(e.point));
                layout.Reheat();
                SetTicking(true);
            }
            else if (panning) pan = pressPan - (e.point - pressPoint) / zoom;
            InvalidateArrange();
        }

        public override void OnDragStop(bool accepted)
        {
            base.OnDragStop(accepted);
            if (dragged >= 0 && moved) onDropped?.Invoke(dragged);
            dragged = -1;
            panning = false;
        }

        // A click picks a node, or nothing where there is none.
        public override bool OnPointerRelease(PointerEvent e)
        {
            if (e.button != PointerEvent.leftButton || moved) return base.OnPointerRelease(e);

            int node = NodeAt(e.point);
            repeats = node >= 0 && node == picked;
            Pick(node);
            return true;
        }

        // A second click on a node opens its file.
        public override bool OnPointerTap(PointerEvent e)
        {
            if (!repeats || moved) return base.OnPointerTap(e);

            repeats = false;
            if (!IsMissing(picked)) onOpened?.Invoke(picked);
            return true;
        }

        public override bool OnPointerMove(PointerEvent e)
        {
            bool handled = base.OnPointerMove(e);
            Hover(dragged >= 0 ? dragged : NodeAt(e.point));
            return handled;
        }

        public override bool OnPointerExit(PointerEvent e)
        {
            if (dragged < 0) Hover(-1);
            return base.OnPointerExit(e);
        }

        // Zooms about the pointer.
        public override bool OnPointerScroll(PointerEvent e)
        {
            if (e.delta.Y == 0f) return base.OnPointerScroll(e);

            Vector2 anchor = ToLayout(e.point);
            zoom = Math.Clamp(zoom * MathF.Pow(zoomStep, e.delta.Y), minZoom, maxZoom);
            pan = anchor - (e.point - Centre) / zoom;
            Hold();
            onZoomed?.Invoke();
            InvalidateArrange();
            return true;
        }

        private void Hover(int node)
        {
            if (node == hovered) return;

            hovered = node;
            Light();
        }
        #endregion
    }
}
