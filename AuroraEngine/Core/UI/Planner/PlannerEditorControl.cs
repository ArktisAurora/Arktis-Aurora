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
using ArctisAurora.Core.UI.Windows;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.Users;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    public enum PlannerView { Gantt, Board, Calendar }

    // One open planner: the Gantt chart, the board or the calendar, and the file behind them.
    [A_XSDType("PlannerEditor", "UI")]
    public sealed class PlannerEditorControl : StackPanelControl, IFileEditor, IFindable
    {
        public PlannerDocument document { get; private set; } = null!;
        public string? path { get; private set; }
        public bool unsaved => note == null && document.unsaved;
        public UndoStack undo => document.undo;

        // the list note this is a view of, and its tasks; null for a planner's own editor
        internal DocumentEditorControl? note { get; private set; }
        private NoteTasks? tasks;
        public bool isNote => note != null;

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
            if (ticket.isDone == isDone) return;

            PlannerTicket after = ticket.Clone();
            if (!isDone && ticket.archived) after.order = document.NextOrder(document.CategoryOf(ticket));
            after.done = isDone ? Now : null;
            after.archived = isDone && document.archiveTime == ArchiveTime.Ticked;
            Record(isDone ? "Tick ticket" : "Untick ticket", new PlannerTicketEdit(document, ticket, ticket.Clone(), after));
        }

        public void ToggleSelectedDone()
        {
            if (selected != null) SetDone(selected, !selected.isDone);
        }

        public void SetArchiveTime(ArchiveTime time)
        {
            if (time != document.archiveTime) Record("Archive time", new PlannerArchiveTimeEdit(document, document.archiveTime, time));
        }

        // Adds a ticket with a name and no time last under a category.
        public void AddNamed(PlannerCategory category, string name)
        {
            if (note != null)
            {
                note.AddTask(tasks!.HeadingOf(category), name, default);
                return;
            }
            PlannerTicket ticket = new PlannerTicket
            {
                name = name,
                categoryId = category.id,
                creator = User.current,
                created = Now,
                order = document.NextOrder(category)
            };
            Record("Add ticket", new PlannerTicketAddEdit(document, ticket, document.tickets.Count, true));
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
            Record("Delete ticket", new PlannerTicketAddEdit(document, selected, document.tickets.IndexOf(selected), false));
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
            if (ticket == null)
            {
                Record("Add ticket", new PlannerTicketAddEdit(document, draft, document.tickets.Count, true));
                Select(draft);
                return;
            }
            Record("Edit ticket", new PlannerTicketEdit(document, WithFollowers(ticket, ticket.Clone(), draft)));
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
            Record(label, new PlannerTicketEdit(document, WithFollowers(ticket, before, ticket.Clone())));
        }

        // The ticket's edit, and every ticket downstream of it shifted by how far its end moved.
        private List<(PlannerTicket, PlannerTicket, PlannerTicket)> WithFollowers(PlannerTicket ticket, PlannerTicket before, PlannerTicket after)
        {
            List<(PlannerTicket, PlannerTicket, PlannerTicket)> edits = new List<(PlannerTicket, PlannerTicket, PlannerTicket)> { (ticket, before, after) };
            TimeSpan shift = after.hasTime && before.hasTime ? after.time.end - before.time.end : TimeSpan.Zero;
            if (shift == TimeSpan.Zero) return edits;

            HashSet<PlannerTicket> seen = new HashSet<PlannerTicket> { ticket };
            Queue<PlannerTicket> next = new Queue<PlannerTicket>(document.Followers(ticket));
            while (next.TryDequeue(out PlannerTicket? follower))
            {
                if (!seen.Add(follower)) continue;
                if (follower.hasTime)
                {
                    PlannerTicket moved = follower.Clone();
                    moved.time = follower.time with { start = follower.time.start + shift, end = follower.time.end + shift };
                    edits.Add((follower, follower.Clone(), moved));
                }
                foreach (PlannerTicket further in document.Followers(follower))
                    next.Enqueue(further);
            }
            return edits;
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
            ConfirmWindow.Ask(UIEngine.WindowOf(this), $"Delete \"{category.name}\" and its {count} ticket{(count == 1 ? "" : "s")}?",
                () => DeleteCategoryWithTickets(category), null);
        }

        // A planner is swept again after either, as its edits keep a ticket as it was before a sweep.
        public void Undo()
        {
            if (note != null)
            {
                note.Undo();
                return;
            }
            undo.Undo();
            document.Sweep(Now);
        }

        public void Redo()
        {
            if (note != null)
            {
                note.Redo();
                return;
            }
            undo.Redo();
            document.Sweep(Now);
        }

        private void Record(string label, IEditRecord edit)
        {
            using (undo.Begin(label))
            {
                edit.Redo();
                undo.Push(edit);
            }
        }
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

        // Each category's name, then its tickets in board order: a name at an even place, its description at the odd one after.
        FindPiece[] IFindable.Pieces()
        {
            if (piecesVersion == version) return pieces;

            piecesVersion = version;
            List<FindPiece> read = new List<FindPiece>(document.categories.Count + document.tickets.Count * 2);
            for (int c = 0; c < document.categories.Count; c++)
            {
                PlannerCategory category = document.categories[c];
                read.Add(new FindPiece(category.name, category, c, 0, FindPart.Heading));
                int place = 2;
                foreach (PlannerTicket ticket in document.TicketsIn(category))
                {
                    read.Add(new FindPiece(ticket.name, ticket, c, place));
                    read.Add(new FindPiece(ticket.description, ticket, c, place + 1));
                    place += 2;
                }
            }
            return pieces = read.ToArray();
        }

        string IFindable.WhereOf(in FindPiece piece) => piece.holder is PlannerTicket { hasTime: true } ticket ? DateFormats.DayMonth(ticket.time.start, false) : "";

        void IFindable.Mark(FindResult? result, int picked)
        {
            foundHolders.Clear();
            pickedHolder = null;
            if (result is { hits.Length: > 0 })
            {
                for (int i = 0; i < result.hits.Length; i++) foundHolders.Add(result.pieces[result.hits[i].piece].holder);
                pickedHolder = result.pieces[result.hits[picked].piece].holder;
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

        // The tickets are one edit and each category another, all of them one step. No category is left without a name.
        void IFindable.Replace(FindResult result, ReadOnlySpan<int> hits, string replacement)
        {
            List<(PlannerTicket ticket, PlannerTicket before, PlannerTicket after)> tickets = new List<(PlannerTicket, PlannerTicket, PlannerTicket)>();
            List<IEditRecord> edits = new List<IEditRecord>();
            for (int i = 0; i < hits.Length;)
            {
                int first = i;
                int index = result.hits[hits[i]].piece;
                while (i < hits.Length && result.hits[hits[i]].piece == index) i++;

                FindPiece piece = result.pieces[index];
                string changed = result.Replaced(hits[first..i], replacement);
                if (piece.holder is PlannerCategory category)
                {
                    if (!string.IsNullOrWhiteSpace(changed)) edits.Add(new PlannerCategoryEdit(document, category, (category.name, category.colorHex), (changed, category.colorHex)));
                    continue;
                }

                PlannerTicket ticket = (PlannerTicket)piece.holder;
                if (tickets.Count == 0 || !ReferenceEquals(tickets[^1].ticket, ticket)) tickets.Add((ticket, ticket.Clone(), ticket.Clone()));
                PlannerTicket after = tickets[^1].after;
                if ((piece.place & 1) == 1) after.description = changed;
                else after.name = changed;
            }
            if (tickets.Count > 0) edits.Add(new PlannerTicketEdit(document, tickets));
            if (edits.Count == 0) return;

            using (undo.Begin("Replace"))
                foreach (IEditRecord edit in edits)
                {
                    edit.Redo();
                    undo.Push(edit);
                }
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
