using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.EditingBar;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Search;
using ArctisAurora.Core.UI.Windows;
using ArctisAurora.Core.Threading;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    public enum PlannerView { Gantt, Board, Calendar }

    // One open planner: the Gantt chart, the board or the calendar, and the file behind them.
    [A_XSDType("PlannerEditor", "UI")]
    public sealed class PlannerEditorControl : StackPanelControl, IFileEditor, IFindable, ICalendarHost, ITicketHost
    {
        public PlannerDocument document { get; private set; } = null!;

        // the edits of a planner's own editor; a list note's go to the note
        private TaskList list = null!;
        public string? path { get; private set; }
        public bool unsaved => note == null && document.unsaved;
        public UndoStack undo => document.undo;

        // the list note this is a view of, and its tasks; null for a planner's own editor
        internal DocumentEditorControl? note { get; private set; }
        private NoteTasks? tasks;
        public bool isNote => note != null;
        bool ITicketHost.isWritable => note?.IsWritable != false;

        List<PlannerTicket> ICalendarHost.tickets => document.tickets;
        string ICalendarHost.ColorOf(PlannerTicket ticket) => document.ColorOf(ticket);
        bool ICalendarHost.hasFound => hasFound;
        bool ICalendarHost.IsFound(PlannerTicket ticket) => IsFound(ticket, out _);
        void ICalendarHost.PressedOn(PlannerTicket? ticket, Control from, Vector2 point) => PickCategory(ticket != null ? document.CategoryOf(ticket) : null, from, point);
        void ICalendarHost.CommitTime(PlannerTicket ticket, PlannerTicket before, string label) => CommitTime(ticket, before, label);

        bool IFileEditor.isDirty => unsaved;

        public PlannerView view { get; private set; }
        public PlannerZoom zoom { get; private set; } = PlannerZoom.Day;
        public float contentZoom { get; private set; } = DocumentEditorControl.DocumentZoom;
        public PlannerTicket? selected { get; private set; }
        public PlannerTicket? expanded { get; private set; }

        // the calendar's span and the day it shows; no anchor means today
        public CalendarSpan span { get; private set; } = CalendarSpan.Week;
        private DateOnly? anchorDay;
        public DateOnly anchor => anchorDay ?? DateOnly.FromDateTime(Now);
        public bool unsnapped { get; private set; }

        // the category last pressed on, and where, for the category popup
        public PlannerCategory? pickedCategory { get; private set; }
        private Control? pickedFrom;
        private Vector2 pickedAt;

        // the time the today line and new tickets use
        public Func<DateTime> clock = () => DateTime.Now;
        public DateTime Now => clock();

        // the day the archive was last swept for
        private DateTime sweptDay;

        public readonly ScrollableControl scroller;
        private readonly ViewSwitchControl viewSwitch;
        public GanttChartControl? chart { get; private set; }
        public PlannerBoardControl? board { get; private set; }
        public CalendarControl? calendar { get; private set; }

        public BarFunctions? bar => field ??= new PlannerBar(this);

        // how many views, zooms and spans there are, against a stored one out of range
        private static readonly int viewCount = Enum.GetValues<PlannerView>().Length;
        private static readonly int zoomCount = Enum.GetValues<PlannerZoom>().Length;
        private static readonly int spanCount = Enum.GetValues<CalendarSpan>().Length;

        // honoured at the end of the scroller's Arrange
        private SessionTab? pendingView;
        private DateTime? pendingLeft;
        private float? pendingTop;
        private object? pendingShown;

        // Context menu conditions on the view a menu opened over.
        static PlannerEditorControl()
        {
            ContextMenus.RegisterCondition("planner-file", static c => Of(c)?.isNote == false);
            ContextMenus.RegisterCondition("planner-note", static c => Of(c)?.isNote == true);
            ContextMenus.RegisterCondition("full-calendar", static c => AppCalendarControl.Of(c)?.selected != null);
        }

        private static PlannerEditorControl? Of(Control control)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (c is PlannerEditorControl editor) return editor;
            return null;
        }

        public PlannerEditorControl()
        {
            ParseXML("planner-editor", this);
            PlannerScroller viewport = (PlannerScroller)FindByName("PlannerEditor.Scroll");
            viewport.editor = this;
            scroller = viewport;
            viewSwitch = (ViewSwitchControl)FindByName("PlannerEditor.Switch");
            SetTicking(true);
        }

        // A view of a list note, whose edits go to the note.
        internal PlannerEditorControl(DocumentEditorControl note, NoteTasks tasks, PlannerView view) : this()
        {
            this.note = note;
            this.tasks = tasks;
            this.view = view;
            clock = static () => NoteList.clock();
            Load(tasks.planner);
        }

        public void LoadPath(string nameOrPath)
        {
            string full = Path.GetFullPath(Path.IsPathRooted(nameOrPath) ? nameOrPath : Paths.Doc(nameOrPath));
            Load(PlannerBook.Open(full));
            path = full;
        }

        public void Load(PlannerDocument loaded)
        {
            Release();
            document = loaded;
            list = new TaskList(loaded) { clock = () => Now };
            document.changed += DocumentChanged;
            version++;
            selected = null;
            expanded = null;
            Build();
        }

        public override void OnDestroy()
        {
            Release();
            base.OnDestroy();
        }

        // Once a day, at midnight: the tickets done before it move to the archive. A planner that is only previewed keeps its.
        public override void OnTick()
        {
            base.OnTick();
            DateTime now = Now;
            if (document != null && now.Date != sweptDay)
            {
                sweptDay = now.Date;
                if (document.views > 0) document.Sweep(now);
                board?.RebuildSoon();
            }
            WorkScheduler.RequestFrameAt(Engine.totalTime + (now.Date.AddDays(1) - now).TotalSeconds);
        }

        // Lets go of the shown document, and of its PlannerBook copy when one was opened by path.
        private void Release()
        {
            if (document == null) return;
            document.changed -= DocumentChanged;
            if (path != null) PlannerBook.Close(path, document);
            path = null;
        }

        // An edit or its undo: the file is unsaved and the shown view redraws.
        private void DocumentChanged()
        {
            document.unsaved = true;
            version++;
            if (selected != null && !document.tickets.Contains(selected)) selected = null;
            if (expanded != null && (!document.tickets.Contains(expanded) || !CanExpand(expanded))) expanded = null;
            chart?.RowsChanged();
            board?.RebuildSoon();
            calendar?.Changed();
        }

        // The shown view, fresh, at the top left.
        private void Build()
        {
            chart?.Destroy();
            board?.Destroy();
            calendar?.Destroy();
            chart = null;
            board = null;
            calendar = null;

            if (view == PlannerView.Gantt)
            {
                chart = new GanttChartControl(this);
                scroller.AddChild(chart);
            }
            else if (view == PlannerView.Board)
            {
                board = new PlannerBoardControl(this);
                scroller.AddChild(board);
            }
            else
            {
                calendar = new CalendarControl(this);
                scroller.AddChild(calendar);
                pendingTop = MorningTop();
            }
            scroller.SetScrollOffset(Vector2.Zero);
        }

        // The day grid's scroll that shows 07:00 at the top.
        private float? MorningTop() => 7f * calendar?.hourHeight * contentZoom;

        // Re-lays the shown view at a content zoom.
        internal void SetContentZoom(float value)
        {
            if (value == contentZoom) return;
            contentZoom = value;
            chart?.Rezoom();
            board?.Rezoom();
            calendar?.Rezoom();
            scroller.InvalidateArrange();
        }

        public void ShowView(PlannerView shown)
        {
            if (shown == view) return;
            view = shown;
            Build();
            if (expanded != null && !CanExpand(expanded)) expanded = null;
        }

        // Eases to another view.
        public void TurnTo(PlannerView shown)
        {
            if (note != null)
            {
                note.TurnTo(shown);
                return;
            }
            viewSwitch.Finish();
            if (shown != view) viewSwitch.Run(ShownTasks, document.ColorOf, () => ShowView(shown));
        }

        // Where the shown view has the tasks that are in view.
        internal void ShownTasks(List<ShownTask> into)
        {
            chart?.ShownTasks(into);
            board?.ShownTasks(into);
            calendar?.ShownTasks(into);
        }

        // Shows the chart by months from its first ticket's on, at 100% and with the names as narrow as they go.
        public void ShowStart()
        {
            ShowView(PlannerView.Gantt);
            SetZoom(PlannerZoom.Month);
            SetContentZoom(1f);
            document.nameWidth = chart!.minNameWidth;

            List<PlannerTicket> tickets = document.tickets;
            DateTime first = DateTime.MaxValue;
            for (int i = 0; i < tickets.Count; i++)
                if (tickets[i].hasTime && tickets[i].OuterStart < first) first = tickets[i].OuterStart;
            pendingLeft = first != DateTime.MaxValue ? new DateTime(first.Year, first.Month, 1) : null;
            chart.RowsChanged();
            scroller.InvalidateArrange();
        }

        // Keeps the time at the viewport's left edge where it was.
        public void SetZoom(PlannerZoom level)
        {
            if (level == zoom) return;
            if (chart != null) pendingLeft = chart.TimeAt(chart.arrangedRect.x + scroller.GetScrollOffset().X + chart.nameWidth);
            zoom = level;
            chart?.RowsChanged();
            scroller.InvalidateArrange();
        }

        // Day and Week open the grid at 07:00 when they follow Month.
        public void ShowSpan(CalendarSpan shown)
        {
            if (shown == span) return;
            if (span == CalendarSpan.Month) pendingTop = MorningTop();
            span = shown;
            unsnapped = false;
            calendar?.Changed();
            scroller.InvalidateArrange();
        }

        // A day, a week or a month back or forward.
        public void Step(int direction)
        {
            anchorDay = span switch
            {
                CalendarSpan.Day => anchor.AddDays(direction),
                CalendarSpan.Week => anchor.AddDays(7 * direction),
                _ => anchor.AddMonths(direction)
            };
            unsnapped = false;
            calendar?.Changed();
        }

        // Moves by days whatever the span, starting the view at the anchor.
        public void StepDays(int days)
        {
            anchorDay = anchor.AddDays(days);
            unsnapped = true;
            calendar?.Changed();
        }

        public void GoToday()
        {
            anchorDay = null;
            unsnapped = false;
            calendar?.Changed();
        }

        #region ---- editing ----
        public void Select(PlannerTicket? ticket)
        {
            if (ReferenceEquals(selected, ticket)) return;
            selected = ticket;
            chart?.InvalidateLayout();
        }

        // A card opens for its dates and creator too; a bar or a block only for a description or sub-tasks.
        private bool CanExpand(PlannerTicket ticket) => board != null || ticket.description.Length > 0 || ticket.subTasks != null;

        // Opens a ticket in every view; null, or a ticket with nothing more to show, folds it away.
        public void Expand(PlannerTicket? ticket)
        {
            if (ticket != null && !CanExpand(ticket)) ticket = null;
            if (ReferenceEquals(expanded, ticket)) return;
            expanded = ticket;
            chart?.RowsChanged();
            board?.RebuildSoon();
            calendar?.Changed();
        }

        // Opens the ticket popup for a new ticket at the planner's top left.
        public void AddTicket() =>
            PlannerTicketPopup.Open(this, this, new Vector2(arrangedRect.x, arrangedRect.y), null);

        // Opens the ticket popup on the selected ticket, under its bar or block.
        public void EditSelected()
        {
            if (selected == null) return;
            if (chart != null && chart.RowOf(selected) >= 0)
            {
                LayoutRect bar = chart.BarRect(selected);
                PlannerTicketPopup.Open(this, chart, new Vector2(bar.x, bar.Bottom), selected);
            }
            else if (calendar?.BlockRect(selected) is LayoutRect block)
                PlannerTicketPopup.Open(this, calendar, new Vector2(block.x, block.Bottom), selected);
            else if (board?.CardOf(selected) is PlannerBoardControl.TicketCard card)
                PlannerTicketPopup.Open(this, card, new Vector2(card.arrangedRect.x, card.arrangedRect.Bottom), selected);
        }

        // Opens the ticket popup for a new ticket over a time.
        public void NewAt(TimeRange time, Control from, Vector2 point) =>
            PlannerTicketPopup.Open(this, from, point, null, time);

        // Files the selected ticket last under another category.
        public void MoveSelected(PlannerCategory category)
        {
            if (selected == null || ReferenceEquals(document.CategoryOf(selected), category)) return;
            if (note != null)
            {
                if (tasks!.BlockOf(selected) is NoteBlock task) note.MoveTask(task, tasks.HeadingOf(category), null);
                return;
            }
            PlannerTicket draft = selected.Clone();
            draft.categoryId = category.id;
            draft.order = document.NextOrder(category);
            Record("Move to category", new PlannerTicketEdit(document, selected, selected.Clone(), draft));
        }

        // Ticks a ticket done now, or unticks it; one from the archive goes back last in its category.
        public void SetDone(PlannerTicket ticket, bool isDone)
        {
            if (note != null)
            {
                if (tasks!.BlockOf(ticket) is not NoteBlock task) return;

                // a checklist that sorts itself puts another task in this one's block
                if (task.listKind == ListKind.SortedTask) (selected, expanded) = (null, null);
                note.SetDone(task, isDone);
                return;
            }
            list.SetDone(ticket, isDone);
        }

        public void ToggleSelectedDone()
        {
            if (selected != null) SetDone(selected, !selected.isDone);
        }

        public void SetArchiveTime(ArchiveTime time)
        {
            if (time != document.archiveTime) Record("Archive time", new PlannerArchiveTimeEdit(document, document.archiveTime, time));
        }

        // Changes how the planner shows in the app calendar.
        public void SetList(NoteListSettings settings)
        {
            if (settings != document.list) Record("List setting", new PlannerListEdit(document, document.list, settings));
        }

        // Adds a ticket with a name and no time last under a category.
        public void AddNamed(PlannerCategory category, string name)
        {
            if (note != null) note.AddTask(tasks!.HeadingOf(category), name, default);
            else list.AddNamed(category, name);
        }

        // Files a ticket, not done from now on, under a category at a place in its column; the column is renumbered in one step.
        public void MoveTicket(PlannerTicket ticket, PlannerCategory category, int index)
        {
            List<PlannerTicket> column = document.OpenIn(category);
            if (note != null)
            {
                int was = column.IndexOf(ticket);
                if (was == index || tasks!.BlockOf(ticket) is not NoteBlock task) return;
                if (was >= 0) column.RemoveAt(was);
                note.MoveTask(task, tasks.HeadingOf(category), index < column.Count ? tasks.BlockOf(column[index]) : null);
                return;
            }
            column.Remove(ticket);
            column.Insert(Math.Clamp(index, 0, column.Count), ticket);

            List<(PlannerTicket, PlannerTicket, PlannerTicket)> changed = new List<(PlannerTicket, PlannerTicket, PlannerTicket)>();
            for (int i = 0; i < column.Count; i++)
            {
                PlannerTicket filed = column[i];
                if (filed.order == i && filed.categoryId == category.id && !filed.isDone) continue;
                PlannerTicket after = filed.Clone();
                after.order = i;
                after.categoryId = category.id;
                after.done = null;
                after.archived = false;
                changed.Add((filed, filed.Clone(), after));
            }
            if (changed.Count > 0) Record("Move ticket", new PlannerTicketEdit(document, changed));
        }

        public void DeleteSelected()
        {
            if (selected == null) return;
            if (note != null)
            {
                if (tasks!.BlockOf(selected) is NoteBlock task) note.DeleteTask(task);
                return;
            }
            list.Delete(selected);
        }

        // A popup's draft: written over its ticket, or added when the ticket is new.
        public void Apply(PlannerTicket? ticket, PlannerTicket draft)
        {
            if (note != null)
            {
                PlannerCategory category = document.CategoryOf(draft);
                if (ticket == null) note.AddTask(tasks!.HeadingOf(category), draft.name, draft.time);
                else if (tasks!.BlockOf(ticket) is NoteBlock task)
                    note.ChangeTask("Edit task", task, draft.name, draft.time, !ReferenceEquals(document.CategoryOf(ticket), category), tasks.HeadingOf(category));
                return;
            }
            list.Apply(ticket, draft);
            if (ticket == null) Select(draft);
        }

        // A drag that already moved the ticket, recorded as one step.
        internal void CommitTime(PlannerTicket ticket, PlannerTicket before, string label)
        {
            if (ticket.time == before.time) return;
            if (note != null)
            {
                TimeRange time = ticket.time;
                Engine.Post(() =>
                {
                    if (!destroyed && tasks!.BlockOf(ticket) is NoteBlock task) note.ChangeTask(label, task, ticket.name, time);
                });
                return;
            }
            list.CommitTime(ticket, before, label);
        }

        public void PickCategory(PlannerCategory? category, Control from, Vector2 point)
        {
            pickedCategory = category;
            pickedFrom = from;
            pickedAt = point;
            UIEngine.SetActiveControl(from);
        }

        // Opens the category popup for a new category at the planner's top left. A note's headings are edited in the note.
        public void AddCategory()
        {
            if (note == null) PlannerCategoryPopup.Open(this, this, new Vector2(arrangedRect.x, arrangedRect.y), null);
        }

        // Opens the category popup on the category last pressed on, where it was pressed.
        public void EditPickedCategory()
        {
            if (note != null || pickedCategory == null || pickedFrom == null || !document.categories.Contains(pickedCategory)) return;
            PlannerCategoryPopup.Open(this, pickedFrom, pickedAt, pickedCategory);
        }

        // Opens the ticket popup for a new ticket in the category last pressed on, where it was pressed.
        public void AddTicketToPickedCategory()
        {
            if (pickedCategory == null || pickedFrom == null || !document.categories.Contains(pickedCategory)) return;
            PlannerTicketPopup.Open(this, pickedFrom, pickedAt, null, category: pickedCategory);
        }

        // A popup's name and colour: written over its category, or a new category when it is null.
        public void ApplyCategory(PlannerCategory? category, string name, string colorHex)
        {
            if (category == null)
            {
                Record("Add category", new PlannerCategoryAddEdit(document, new PlannerCategory { name = name, colorHex = colorHex }, document.categories.Count, true));
                return;
            }
            if (category.name == name && category.colorHex == colorHex) return;
            Record("Edit category", new PlannerCategoryEdit(document, category, (category.name, category.colorHex), (name, colorHex)));
        }

        // Removes a category, never the last one.
        public void DeleteCategory(PlannerCategory category)
        {
            if (document.categories.Count <= 1 || !document.categories.Contains(category)) return;
            Record("Delete category", new PlannerCategoryAddEdit(document, category, document.categories.IndexOf(category), false));
        }

        // Removes a category and every ticket filed under it as one step, never the last category.
        public void DeleteCategoryWithTickets(PlannerCategory category)
        {
            if (document.categories.Count <= 1 || !document.categories.Contains(category)) return;
            using (undo.Begin("Delete category"))
            {
                foreach (PlannerTicket ticket in document.tickets.Where(t => ReferenceEquals(document.CategoryOf(t), category)).ToList())
                {
                    IEditRecord edit = new PlannerTicketAddEdit(document, ticket, document.tickets.IndexOf(ticket), false);
                    edit.Redo();
                    undo.Push(edit);
                }
                IEditRecord removal = new PlannerCategoryAddEdit(document, category, document.categories.IndexOf(category), false);
                removal.Redo();
                undo.Push(removal);
            }
        }

        // Asks before deleting the category last pressed on and its tickets.
        public void ConfirmDeletePickedCategory()
        {
            if (note != null || pickedCategory is not PlannerCategory category || document.categories.Count <= 1 || !document.categories.Contains(category)) return;
            int count = document.TicketsIn(category).Count();
            ConfirmWindow.AskDelete(UIEngine.WindowOf(this), $"Delete \"{category.name}\" and its {count} ticket{(count == 1 ? "" : "s")}?", null,
                ("Cancel", static _ => { }), ("Delete", _ => DeleteCategoryWithTickets(category)));
        }

        public void Undo()
        {
            if (note != null) note.Undo();
            else list.Undo();
        }

        public void Redo()
        {
            if (note != null) note.Redo();
            else list.Redo();
        }

        private void Record(string label, IEditRecord edit) => list.Record(label, edit);
        #endregion

        #region ---- search ----
        IFindable? IFileEditor.findable => document != null ? this : null;

        // goes up with every change to the planner
        private int version;

        int IFindable.version => version;

        bool IFindable.canReplace => note == null;

        // the planner's text as search reads it, and the version it is of
        private FindPiece[] pieces = Array.Empty<FindPiece>();
        private int piecesVersion = -1;

        // the tickets and categories search found something in, and the picked hit's
        private readonly HashSet<object> foundHolders = new HashSet<object>(ReferenceEqualityComparer.Instance);
        private object? pickedHolder;

        internal bool hasFound => foundHolders.Count > 0;

        internal bool IsFound(object holder, out bool isPicked)
        {
            isPicked = ReferenceEquals(holder, pickedHolder);
            return foundHolders.Contains(holder);
        }

        FindPiece[] IFindable.Pieces()
        {
            if (piecesVersion == version) return pieces;

            piecesVersion = version;
            return pieces = DocumentPieces.Of(document);
        }

        string IFindable.WhereOf(in FindPiece piece) => piece.holder is PlannerTicket { hasTime: true } ticket ? DateFormats.DayMonth(ticket.time.start, false) : "";

        void IFindable.Mark(FindResult? result, int picked)
        {
            foundHolders.Clear();
            pickedHolder = null;
            if (result is { hits.Length: > 0 })
            {
                for (int i = 0; i < result.hits.Length; i++) foundHolders.Add(result.pieces[result.hits[i].piece].holder);
                if (picked >= 0) pickedHolder = result.pieces[result.hits[picked].piece].holder;
            }
            chart?.InvalidateArrange();
            calendar?.InvalidateArrange();
            board?.ShowFound();
        }

        // Selects the hit's ticket, opened when the hit is in its description; the calendar turns to its day when it is not in view.
        void IFindable.Show(FindResult result, int hit)
        {
            FindPiece piece = result.pieces[result.hits[hit].piece];
            if (piece.holder is PlannerTicket ticket)
            {
                Select(ticket);
                Expand((piece.place & 1) == 1 ? ticket : null);
                if (ticket.archived) board?.OpenArchive();
                if (calendar != null && ticket.hasTime && calendar.BlockRect(ticket) == null)
                {
                    anchorDay = DateOnly.FromDateTime(ticket.time.start);
                    unsnapped = false;
                    calendar.Changed();
                }
            }
            pendingShown = piece.holder;
            scroller.InvalidateArrange();
        }

        // Where a ticket or a category sits in the shown view, with room for what is pinned over it.
        private LayoutRect? ScrollRect(object holder) =>
            chart != null ? chart.ScrollRect(holder)
            : board != null ? board.ScrollRect(holder)
            : holder is PlannerTicket ticket ? calendar?.ScrollRect(ticket) : null;

        void IFindable.Replace(FindResult result, ReadOnlySpan<int> hits, string replacement)
        {
            using (undo.Begin("Replace")) DocumentPieces.Replace(document, undo, result, hits, replacement);
        }

        void IFindable.TakeFocus() => UIEngine.SetActiveControl(this);
        #endregion

        #region ---- file ----
        public void Save()
        {
            note?.Save();
            if (path == null) return;
            document.Save(path);
            document.unsaved = false;
        }

        public void Repath(string newPath, string name)
        {
            path = newPath;
            document.name = name;
        }
        #endregion

        #region ---- view ----
        // View, zoom, span, day, scroll: TopBlock, CaretBlock, AnchorBlock, TopOffset, ScrollX/TopDelta.
        public SessionTab ViewState()
        {
            if (pendingView != null) return pendingView;

            Vector2 scroll = scroller.GetScrollOffset();
            return new SessionTab
            {
                topBlock = (int)view,
                caretBlock = (int)zoom,
                anchorBlock = (int)span,
                topOffset = anchorDay?.DayNumber ?? 0,
                scrollX = scroll.X,
                topDelta = scroll.Y
            };
        }

        public void RestoreView(SessionTab restored)
        {
            if (restored.caretBlock >= 0 && restored.caretBlock < zoomCount) zoom = (PlannerZoom)restored.caretBlock;
            if (restored.anchorBlock >= 0 && restored.anchorBlock < spanCount) span = (CalendarSpan)restored.anchorBlock;
            anchorDay = restored.topOffset > 0 ? DateOnly.FromDayNumber(restored.topOffset) : null;
            if (restored.topBlock >= 0 && restored.topBlock < viewCount) view = (PlannerView)restored.topBlock;
            if (document != null) Build();

            pendingView = restored;
            scroller.InvalidateArrange();
        }

        // A list note's tab keeps its view's state beside the note's own.
        internal void SaveTo(SessionTab tab)
        {
            SessionTab state = ViewState();
            tab.listView = view.ToString();
            tab.listZoom = state.caretBlock;
            tab.listSpan = state.anchorBlock;
            tab.listDay = state.topOffset;
            tab.listScrollX = state.scrollX;
            tab.listScrollY = state.topDelta;
        }

        internal void RestoreFrom(SessionTab tab) => RestoreView(new SessionTab
        {
            topBlock = (int)view,
            caretBlock = tab.listZoom,
            anchorBlock = tab.listSpan,
            topOffset = tab.listDay,
            scrollX = tab.listScrollX,
            topDelta = tab.listScrollY
        });

        // The view's viewport; applies a restored scroll or keeps the left edge's time across a zoom.
        [A_XSDType("PlannerScroll", "UI")]
        public sealed class PlannerScroller : ScrollableControl
        {
            internal PlannerEditorControl editor = null!;

            protected override void ArrangeCore(LayoutRect finalRect)
            {
                base.ArrangeCore(finalRect);

                Vector2 before = GetScrollOffset();
                if (editor.pendingView != null)
                {
                    SessionTab view = editor.pendingView;
                    editor.pendingView = null;
                    editor.pendingLeft = null;
                    editor.pendingTop = null;
                    SetScrollOffset(new Vector2(view.scrollX, view.topDelta));
                }
                else if (editor.pendingLeft is DateTime left && editor.chart != null)
                {
                    editor.pendingLeft = null;
                    SetScrollOffset(new Vector2(editor.chart.Offset(left), before.Y));
                }
                else if (editor.pendingTop is float top)
                {
                    editor.pendingTop = null;
                    SetScrollOffset(new Vector2(0f, top));
                }
                else if (editor.pendingShown is object holder)
                {
                    editor.pendingShown = null;
                    if (editor.ScrollRect(holder) is LayoutRect rect) ScrollIntoView(rect);
                }

                if (GetScrollOffset() != before) base.ArrangeCore(finalRect);
                else SetFlag(ArrangeFlags.ArrangeDirty, false);
            }
        }
        #endregion
    }
}
