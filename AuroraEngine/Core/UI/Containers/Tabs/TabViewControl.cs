using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers.Tabs
{
    // What the strip shows for one tab.
    public readonly struct TabHeader : IListItem
    {
        internal readonly TabItemControl item;

        public readonly string text;
        public readonly PaletteRole ground;
        public readonly AccentRole accent;
        public readonly bool staysOpen;
        public readonly bool isNoList;

        public object Key => item;

        internal TabHeader(TabItemControl item, bool isActive, AccentRole bar)
        {
            this.item = item;
            text = item.header;
            ground = isActive ? PaletteRole.Ground : PaletteRole.Surface;
            accent = isActive ? bar : AccentRole.None;
            staysOpen = !item.closable;
            isNoList = !item.isList;
        }
    }

    // A strip of tabs over one page. Only the active item is measured and arranged; the rest are
    // hidden. Closing a tab destroys it.
    [A_XSDType("TabView", "UI")]
    public class TabViewControl : ContainerControl
    {
        #region properties
        // strip metrics
        [A_XSDElementProperty("TabHeight", "UI", "Height of the tab strip in pixels.")]
        public float tabHeight;
        [A_XSDElementProperty("TabWidth", "UI", "Width of a single tab in pixels.")]
        public float tabWidth;
        [A_XSDElementProperty("MinTabWidth", "UI", "Width a tab shrinks to before the strip clips, in pixels.")]
        public float minTabWidth;

        [A_XSDElementProperty("SplitBand", "UI", "Share of a side inside which a dropped tab splits the pane instead of moving in.")]
        public float splitBand;

        // tear-off
        [A_XSDElementProperty("TearOffDocument", "UI", "UI document a tab dragged out of every window opens in.")]
        public string tearOffDocument = "";

        [A_XSDElementProperty("StickyDocument", "UI", "UI document a tab pinned to the desktop opens in.")]
        public string stickyDocument = "";

        [A_XSDElementProperty("Bare", "UI", "Pane holds plain text views: pageless full-width editors.")]
        public bool bare;

        [A_XSDElementProperty("NewButton", "UI", "Whether the strip ends in a + button that asks the host for a new file.")]
        public bool newButton
        {
            get => !plus.hidden;
            set
            {
                if (value) plus.Show();
                else plus.Hide();
            }
        }
        #endregion

        // windows opened so far, for their names
        private static int _tornWindows;
        private static int _stickyWindows;

        private readonly StackPanelControl strip;
        private TabHeader[] headers = Array.Empty<TabHeader>();

        // tab row beside the strip: the + button
        private readonly Control plus;
        private float stripWidth;
        private float fittedTab;

        // Raised by the + button with the view and the button, for the host to make a file in.
        public static event Action<TabViewControl, Control>? newPressed;

        // The host's tab for a window's last pane once its last tab goes; null leaves the pane empty.
        public static Func<TabItemControl>? emptyTab;

        // drop hint — the wash and the edge it is showing, null when nothing is being dragged over us
        private readonly Control? hint;
        private SplitViewControl.SplitEdge? hintEdge;

        // drop area — what a dragged source would take: the edge under the pointer and the one it would split at
        private readonly Control drop;
        private readonly LabelControl dropWords;
        private bool isOffered;
        private SplitViewControl.SplitEdge? pointedEdge;
        private SplitViewControl.SplitEdge? dropEdge;

        public TabItemControl? activeItem { get; private set; }

        // Raised when any view's active tab changes.
        public static event Action<TabViewControl>? activeChanged;

        // Raised once a tab has closed, whether or not it was the active one.
        public static event Action? tabClosed;

        // the files whose tabs were closed, the last one last
        private const int closedKept = 20;
        private static readonly List<(string path, bool isXml, SessionTab state)> closed = new List<(string, bool, SessionTab)>(closedKept);

        // The view last worked in; only its active tab carries the accent.
        public static TabViewControl? focused { get; private set; }

        static TabViewControl()
        {
            Context.changed += OnContextChanged;
            ContextMenus.RegisterSource("tab-stickies", TabActions.StickyEntries);
        }

        public int ItemCount
        {
            get
            {
                int count = 0;
                foreach (TabItemControl _ in Items) count++;
                return count;
            }
        }

        public TabViewControl()
        {
            ControlParts.Build(this);
            strip = (StackPanelControl)FindByName("TabView.Strip");
            plus = FindByName("TabView.New");
            plus.RegisterOnRelease(e => { newPressed?.Invoke(this, plus); return true; });
            plus.RegisterOnEnter(e => { plus.PlayHoverAll(true); return true; });
            plus.RegisterOnExit(e => { plus.PlayHoverAll(false); return true; });
            plus.Hide();
            drop = FindByName("TabView.Drop");
            dropWords = (LabelControl)FindByName("TabView.DropWords");
            hint = FindByName("TabView.Hint");
        }

        public IEnumerable<TabItemControl> Items
        {
            get
            {
                foreach (Entity e in children)
                    if (e is TabItemControl item) yield return item;
            }
        }

        // Once its parts are in, it takes tabs only.
        public override void AddChild(Entity entity)
        {
            if (hint == null)
            {
                base.AddChild(entity);
                return;
            }
            if (entity is not TabItemControl item)
                throw new Exception("TabView children must be TabItem controls");

            base.AddChild(item);
            if (activeItem == null)
            {
                SetActive(item);
                return;
            }
            item.Hide();
            ShowTabs();
        }

        // A tab moved to another view takes its strip button's pending release with it, so an item
        // that is no longer ours is ignored rather than resurrected as the active one.
        public override void RemoveChild(Entity entity)
        {
            bool wasActive = ReferenceEquals(entity, activeItem);
            base.RemoveChild(entity);

            if (entity is not TabItemControl item) return;

            TabItemControl next = wasActive ? Neighbour(item) : activeItem;
            if (wasActive) activeItem = null;

            ShowTabs();
            if (activeItem == null && next != null) SetActive(next);
            if (wasActive && activeItem == null) activeChanged?.Invoke(this);
            SyncBare();
            InvalidateLayout();

            CloseIfEmptied();
        }

        public override void OnDestroy()
        {
            if (ReferenceEquals(focused, this)) focused = null;
            base.OnDestroy();
        }

        #region ---- drop ----
        // What a drop at this point would do — an edge to split on, or null to take the tab in.
        // The button comes back out so a caller can tell "no edge" from "not a tab drag at all".
        private SplitViewControl.SplitEdge? PendingEdge(Control dropped, Vector2 point, out TabStripButtonControl button)
        {
            button = dropped as TabStripButtonControl;
            if (button == null || !button.dragging) { button = null; return null; }

            // splitting off our own only tab would empty us and collapse the split straight back
            bool ownOnly = ReferenceEquals(button.item.parent, this) && ItemCount < 2;
            return ownOnly ? null : EdgeAt(point);
        }

        // Accepts a tab dragged out of any strip, including our own. A drop in the outer band of a
        // side splits this view instead of taking the tab in.
        public override bool FinishDrag(Control dragged, Vector2 point)
        {
            if (dragged is ITabSource source)
            {
                source.Drop(this, EdgeAt(point));
                return true;
            }

            SplitViewControl.SplitEdge? edge = PendingEdge(dragged, point, out TabStripButtonControl button);
            if (button == null) return false;

            if (edge != null)
            {
                TabViewControl pane = SplitViewControl.Split(this, edge.Value);
                if (pane != null)
                {
                    button.item.SetParent(pane);
                    pane.SetActive(button.item);
                    return true;
                }
            }

            if (ReferenceEquals(button.item.parent, this)) return true;

            button.item.SetParent(this);
            SetActive(button.item);
            return true;
        }

        // Claims the hint for any live tab drag over us, whether or not it is over an edge — the
        // middle is a drop we take too, it just splits nothing and so washes nothing.
        public override bool DraggingOverStart(Control dragged, Vector2 point) => ShowHint(dragged, point);

        public override bool DraggingOver(Control dragged, Vector2 point) => ShowHint(dragged, point);

        public override bool DraggingOverEnd(Control dragged)
        {
            SetHint(null);
            if (isOffered) drop.PlayHoverAll(false);
            isOffered = false;
            return false;
        }

        private bool ShowHint(Control dragged, Vector2 point)
        {
            if (dragged is ITabSource source)
            {
                ShowOffer(source, EdgeAt(point));
                return true;
            }

            SplitViewControl.SplitEdge? edge = PendingEdge(dragged, point, out TabStripButtonControl button);
            if (button == null) return false;

            SetHint(edge);
            return true;
        }

        // Shows the wash over an edge's half as the last child, or hides it.
        private void SetHint(SplitViewControl.SplitEdge? edge)
        {
            if (hintEdge == edge) return;
            hintEdge = edge;

            if (edge != null) BringToTop(hint!);
            InvalidateLayout();
        }

        // Lights up what a dragged source would take and says what dropping it there does.
        private void ShowOffer(ITabSource source, SplitViewControl.SplitEdge? edge)
        {
            if (isOffered && pointedEdge == edge) return;

            pointedEdge = edge;
            dropWords.text = source.Offer(this, ref edge);
            dropEdge = edge;
            if (!isOffered)
            {
                isOffered = true;
                BringToTop(drop);
                drop.Show();
                drop.PlayHoverAll(true);
            }
            InvalidateLayout();
        }

        private void BringToTop(Control part)
        {
            children.Remove(part);
            children.Add(part);
            MarkTreeOrderDirty();
        }

        // The half of an area at an edge, and nothing at all when there is no edge.
        private static LayoutRect HalfAt(LayoutRect area, SplitViewControl.SplitEdge? edge) => edge switch
        {
            SplitViewControl.SplitEdge.Left => new LayoutRect(area.x, area.y, area.width * 0.5f, area.height),
            SplitViewControl.SplitEdge.Right => new LayoutRect(area.x + area.width * 0.5f, area.y, area.width * 0.5f, area.height),
            SplitViewControl.SplitEdge.Top => new LayoutRect(area.x, area.y, area.width, area.height * 0.5f),
            SplitViewControl.SplitEdge.Bottom => new LayoutRect(area.x, area.y + area.height * 0.5f, area.width, area.height * 0.5f),
            _ => new LayoutRect(area.x, area.y, 0, 0)
        };

        // The outer band of a side, nearest side winning. Null in the middle and anywhere over the
        // strip, where a drop means "put the tab here".
        private SplitViewControl.SplitEdge? EdgeAt(Vector2 point)
        {
            LayoutRect rect = arrangedRect;
            if (rect.width <= 0f || rect.height <= 0f) return null;
            if (point.Y < rect.y + tabHeight) return null;

            float left = (point.X - rect.x) / rect.width;
            float top = (point.Y - rect.y) / rect.height;
            float right = 1f - left;
            float bottom = 1f - top;

            float nearest = MathF.Min(MathF.Min(left, right), MathF.Min(top, bottom));
            if (nearest > splitBand) return null;

            if (nearest == left) return SplitViewControl.SplitEdge.Left;
            if (nearest == right) return SplitViewControl.SplitEdge.Right;
            if (nearest == top) return SplitViewControl.SplitEdge.Top;
            return SplitViewControl.SplitEdge.Bottom;
        }
        #endregion

        // Moves a tab into a window of its own, built from tearOffDocument and placed at the pointer.
        internal unsafe void TearOff(TabItemControl item)
        {
            if (string.IsNullOrEmpty(tearOffDocument)) return;

            RenderWindow source = UIEngine.WindowOf(this);
            AGlfwWindow._glfw.GetWindowPos(source.os.handle, out int wx, out int wy);

            WindowRoot root = (WindowRoot)ParseXML(tearOffDocument);
            RenderWindow torn = Engine.OpenWindow($"tab-{++_tornWindows}",
                UIScaling.ToPixels(source, (uint)root.preferredWidth), UIScaling.ToPixels(source, (uint)root.preferredHeight),
                wx + (int)source.mousePos.X, wy + (int)source.mousePos.Y);
            torn.uiDocument = tearOffDocument;
            torn.sessionScope = source.sessionScope;
            torn.ui.uiRoot = root;
            WorkspaceControl.In(root)?.LoadDefault();

            TabViewControl view = FirstTabView(root);
            if (view == null) return;

            item.SetParent(view);
            view.SetActive(item);
        }

        // Puts a tab into a sticky window: the one given, or a new one built from stickyDocument at the pointer.
        internal void PinToSticky(TabItemControl item, RenderWindow? into)
        {
            if (into == null)
            {
                if (string.IsNullOrEmpty(stickyDocument)) return;

                OpenStickyAtPointer(item, stickyDocument, UIEngine.WindowOf(this));
                return;
            }

            TabViewControl view = FirstTabView(into.ui.uiRoot);
            if (view == null) return;

            item.SetParent(view);
            view.SetActive(item);
        }

        // A new sticky window from document at source's pointer holding item.
        public static unsafe RenderWindow? OpenStickyAtPointer(TabItemControl item, string document, RenderWindow source)
        {
            AGlfwWindow._glfw.GetWindowPos(source.os.handle, out int wx, out int wy);
            return OpenSticky(item, document, wx + (int)source.mousePos.X, wy + (int)source.mousePos.Y,
                string.IsNullOrEmpty(SessionLayout.freeScope) ? source.sessionScope : SessionLayout.freeScope);
        }

        // A new sticky window from document at x, y holding item.
        public static RenderWindow? OpenSticky(TabItemControl item, string document, int x, int y, string? sessionScope)
        {
            RenderWindow scaleFrom = Engine.primary;
            WindowRoot root = (WindowRoot)ParseXML(document);
            RenderWindow into = Engine.OpenWindow($"sticky-{++_stickyWindows}",
                UIScaling.ToPixels(scaleFrom, (uint)root.preferredWidth), UIScaling.ToPixels(scaleFrom, (uint)root.preferredHeight), x, y);
            into.uiDocument = document;
            into.sessionScope = sessionScope;
            into.ui.uiRoot = root;
            WorkspaceControl.In(root)?.LoadDefault();

            TabViewControl view = FirstTabView(into.ui.uiRoot);
            if (view == null) return into;

            item.SetParent(view);
            view.SetActive(item);
            return into;
        }

        private static TabViewControl FirstTabView(Control control)
        {
            if (control is TabViewControl view) return view;
            foreach (Entity child in control.children)
                if (child is Control childControl && FirstTabView(childControl) is TabViewControl found)
                    return found;
            return null;
        }

        public void SetActive(TabItemControl item)
        {
            if (item != null && !children.Contains(item)) return;
            if (ReferenceEquals(activeItem, item)) return;

            activeItem?.Hide();
            activeItem = item;
            activeItem?.Show();

            ShowTabs();
            SyncBare();
            InvalidateLayout();
            activeChanged?.Invoke(this);
        }

        // Shows the active editor as plain text when the pane holds plain text views.
        internal void SyncBare()
        {
            if (activeItem != null && EditorOf(activeItem) is DocumentEditorControl document) document.bare = bare;
        }

        // Writes an edited note, then tears the whole subtree down — the strip button with it.
        public void CloseTab(TabItemControl item) => CloseTab(item, null);

        // onClosed runs once the tab is gone.
        internal void CloseTab(TabItemControl item, Action onClosed)
        {
            if (item == null || !children.Contains(item)) { onClosed?.Invoke(); return; }

            IFileEditor file = FileEditorOf(item);
            if (file != null && file.isDirty) file.Save();
            if (file?.path is string path)
            {
                if (closed.Count == closedKept) closed.RemoveAt(0);
                closed.Add((path, file is XmlEditorControl, file.ViewState()));
            }

            FinishClose(item);
            onClosed?.Invoke();
        }

        // Shows the file whose tab was closed last, in a new tab here unless one shows it already; false with none left.
        internal bool ReopenClosed()
        {
            while (closed.Count > 0)
            {
                (string path, bool isXml, SessionTab state) = closed[^1];
                closed.RemoveAt(closed.Count - 1);
                if (!File.Exists(path)) continue;

                if (FindOpenDocument(path, out TabViewControl owner) is TabItemControl shown)
                {
                    owner.SetActive(shown);
                    return ReferenceEquals(owner, this);
                }
                if (SessionLayout.tabFactory?.Invoke(path, isXml) is not TabItemControl item) continue;

                AddChild(item);
                SetActive(item);
                FileEditorOf(item)?.RestoreView(state);
                return true;
            }
            return false;
        }

        // Snapshotted, because closing detaches the tab from children as it goes.
        public void CloseOthers(TabItemControl keep)
        {
            List<TabItemControl> queue = new List<TabItemControl>();
            foreach (TabItemControl item in Items)
                if (!ReferenceEquals(item, keep)) queue.Add(item);

            CloseNext(queue, 0);
        }

        public void CloseToTheRight(TabItemControl from)
        {
            List<TabItemControl> queue = new List<TabItemControl>();
            bool passed = false;
            foreach (TabItemControl item in Items)
            {
                if (ReferenceEquals(item, from)) { passed = true; continue; }
                if (passed) queue.Add(item);
            }

            CloseNext(queue, 0);
        }

        // One tab at a time, each opened from the previous one's completion — the naming prompt is a
        // single window and a second ask while one is up is refused.
        private void CloseNext(List<TabItemControl> queue, int index)
        {
            if (index >= queue.Count) return;

            CloseTab(queue[index], () => CloseNext(queue, index + 1));
        }

        // Moves one named tab into a new pane beside this view. Splitting off our own only tab would
        // empty us and collapse the split straight back, which is the same guard a drop applies.
        public void SplitOff(TabItemControl item, SplitViewControl.SplitEdge edge)
        {
            if (item == null) return;
            if (ReferenceEquals(item.parent, this) && ItemCount < 2) return;

            TabViewControl pane = SplitViewControl.Split(this, edge);
            if (pane == null) return;

            item.SetParent(pane);
            pane.SetActive(item);
        }

        // A view of this kind, for a split to fill.
        protected internal virtual TabViewControl NewOfSameKind() => new TabViewControl();

        // Also the discard path: a note deleted on disk closes through here, unwritten.
        public void FinishClose(TabItemControl item)
        {
            if (item == null || !children.Contains(item)) return;

            TabItemControl next = Neighbour(item);
            bool wasActive = ReferenceEquals(item, activeItem);
            if (wasActive) activeItem = null;
            item.Destroy();

            ShowTabs();
            if (activeItem == null && next != null) SetActive(next);
            if (wasActive && activeItem == null) activeChanged?.Invoke(this);
            SyncBare();
            InvalidateLayout();

            CloseIfEmptied();
            tabClosed?.Invoke();
        }

        // A pane that empties hands its split back to its neighbour. A window that exists to hold tabs
        // has nothing left to be once the last one goes. The main window stays — closing that is the
        // application closing.
        private void CloseIfEmptied()
        {
            if (activeItem != null) return;

            if (parent is SplitViewControl split)
            {
                SplitViewControl.Collapse(split, this);
                return;
            }

            RenderWindow window = UIEngine.WindowOf(this);
            if (window == null) return;
            if (window == Engine.primary || window.anchor)
            {
                if (emptyTab != null) AddChild(emptyTab());
                return;
            }

            Engine.CloseWindow(window);
        }

        // The tab after this one, or the one before it if it is last.
        private TabItemControl Neighbour(TabItemControl item)
        {
            TabItemControl previous = null;
            bool passed = false;
            foreach (TabItemControl candidate in Items)
            {
                if (ReferenceEquals(candidate, item)) { passed = true; continue; }
                if (passed) return candidate;
                previous = candidate;
            }
            return previous;
        }

        #region ---- open notes ----
        // Recaptions one tab and its strip caption.
        public void Retitle(TabItemControl item, string header)
        {
            if (item == null) return;

            item.header = header;
            ShowTabs();
        }

        public static DocumentEditorControl EditorOf(TabItemControl item) =>
            item.children.Count > 0 ? item.children[0] as DocumentEditorControl : null;

        public static IFileEditor FileEditorOf(TabItemControl item) =>
            item.children.Count > 0 ? item.children[0] as IFileEditor : null;

        // The tab showing this note, in whichever window it is open. Identity is the file the editor
        // loaded, not the tab's caption — a tab seeded from a UI document carries no name to match on.
        public static TabItemControl FindOpenDocument(string path, out TabViewControl owner)
        {
            foreach ((TabItemControl item, TabViewControl view) in FindOpenDocuments(path))
            {
                owner = view;
                return item;
            }

            owner = null;
            return null;
        }

        // Every tab showing this note. The tree is the register of what is open, so a rename that
        // walks it cannot be told about a view that has since been closed.
        public static IEnumerable<(TabItemControl item, TabViewControl view)> FindOpenDocuments(string path)
        {
            string target = Path.GetFullPath(path);

            foreach (RenderWindow window in Engine.windows.Values)
            {
                if (window.ui?.uiRoot == null) continue;

                foreach (TabViewControl view in TabViews(window.ui.uiRoot))
                    foreach (TabItemControl item in view.Items)
                    {
                        string open = FileEditorOf(item)?.path;
                        if (open != null && string.Equals(open, target, StringComparison.OrdinalIgnoreCase))
                            yield return (item, view);
                    }
            }
        }

        // Every tab view under a control, itself included.
        public static IEnumerable<TabViewControl> TabViews(Control control)
        {
            if (control == null) yield break;
            if (control is TabViewControl view) yield return view;

            foreach (Entity child in control.children)
                if (child is Control childControl)
                    foreach (TabViewControl found in TabViews(childControl))
                        yield return found;
        }
        #endregion

        #region ---- strip ----
        // Fills the strip with the tabs as they are now.
        internal void ShowTabs()
        {
            if (headers.Length < children.Count) headers = new TabHeader[children.Count + 4];

            AccentRole bar = focused == null || ReferenceEquals(focused, this) ? AccentRole.Tab : AccentRole.TabIdle;
            int count = 0;
            for (int i = 0; i < children.Count; i++)
                if (children[i] is TabItemControl item) headers[count++] = new TabHeader(item, ReferenceEquals(item, activeItem), bar);

            strip.Fill<TabHeader>(headers.AsSpan(0, count));
            for (int i = 0; i < count; i++)
            {
                TabStripButtonControl tab = (TabStripButtonControl)strip.children[i];
                tab.item = headers[i].item;
                tab.owner = this;
            }
            Array.Clear(headers, 0, count);
        }

        // The nearest view above the active control becomes the focused one; a control outside every view leaves it.
        private static void OnContextChanged(string name, object? value)
        {
            if (name != "ActiveControl") return;

            Entity? entity = value as Entity;
            while (entity != null && entity is not TabViewControl) entity = entity.parent;
            if (entity is not TabViewControl view || ReferenceEquals(view, focused)) return;

            focused = view;
            if (WorkspaceControl.Of(view) is WorkspaceControl workspace) workspace.lastFocused = view;
            foreach (RenderWindow window in Engine.windows.Values)
                foreach (TabViewControl each in TabViews(window.ui?.uiRoot))
                    each.ShowTabs();
        }

        // Shares the strip between the tabs, each between minTabWidth and tabWidth.
        private void FitTabs(float width)
        {
            int count = strip.children.Count;
            fittedTab = 0f;
            if (count == 0) return;

            fittedTab = MathF.Floor(MathF.Max(MathF.Min(tabWidth, width / count), MathF.Min(minTabWidth, tabWidth)));
            foreach (Entity e in strip.children)
                if (e is Control tab) tab.preferredWidth = fittedTab;
        }
        #endregion

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            float w = preferredWidth > 0 ? preferredWidth : MathF.Max(minWidth, availableSize.X);
            float h = preferredHeight > 0 ? preferredHeight : MathF.Max(minHeight, availableSize.Y);

            float innerW = MathF.Max(0, w - padding.totalHorizontal);
            float innerH = MathF.Max(0, h - padding.totalVertical);

            float plusW = plus.hidden ? 0f : plus.Measure(new Vector2(innerW, tabHeight)).X + plus.margin.totalHorizontal;
            stripWidth = MathF.Max(0, innerW - plusW);

            FitTabs(stripWidth);
            strip.Measure(new Vector2(stripWidth, tabHeight));
            activeItem?.Measure(new Vector2(innerW, MathF.Max(0, innerH - tabHeight)));
            hint!.Measure(new Vector2(innerW, innerH));
            if (!drop.hidden) drop.Measure(DropArea(new LayoutRect(0f, 0f, innerW, innerH)).size);

            arrange.desired = new Vector2(w, h);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);

            LayoutRect inner = finalRect.Shrink(padding);

            strip.Arrange(new LayoutRect(inner.x, inner.y, stripWidth, tabHeight));
            if (!plus.hidden)
            {
                Vector2 size = plus.DesiredSize;
                float height = MathF.Min(size.Y, tabHeight);
                plus.Arrange(new LayoutRect(inner.x + MathF.Min(fittedTab * strip.children.Count, stripWidth) + plus.margin.left,
                    inner.y + (tabHeight - height) * 0.5f, size.X, height));
            }

            activeItem?.Arrange(new LayoutRect(inner.x, inner.y + tabHeight, inner.width,
                MathF.Max(0, inner.height - tabHeight)));

            hint!.Arrange(HalfAt(inner, hintEdge));
            if (!drop.hidden) drop.Arrange(DropArea(inner));

            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }

        // The page under the strip, or the half of it at the edge the drop would split.
        private LayoutRect DropArea(LayoutRect inner)
        {
            LayoutRect page = new LayoutRect(inner.x, inner.y + tabHeight, inner.width, MathF.Max(0, inner.height - tabHeight));
            return (dropEdge == null ? page : HalfAt(page, dropEdge)).Shrink(drop.margin);
        }
        #endregion
    }
}
