using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.Core.UI.Windows;
using ArctisAurora.EngineWork;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ArctisAurora.Core.UI.Planner
{
    // One of the full calendar's Day, Week and Month buttons.
    public readonly record struct SpanItem(CalendarSpan span, bool isPicked) : IListItem
    {
        public object Key => span;

        public string text => span.ToString();
        public PaletteRole ground => isPicked ? PaletteRole.SubField : PaletteRole.Clear;
        public AccentRole accent => isPicked ? AccentRole.Under : AccentRole.None;
        public PaletteRole ink => isPicked ? PaletteRole.Ink : PaletteRole.MutedInk;
    }

    // The full calendar: the lists of every known folder, the picked day's tasks, and the ticked lists' tasks on one grid.
    [A_XSDType("AppCalendar", "UI")]
    public sealed class AppCalendarControl : StackPanelControl, IFileEditor, ICalendarHost, ITicketHost
    {
        [A_XSDElementProperty("TopHour", "UI", "The hour at the top when the Day or Week grid is first shown.")]
        public float topHour;

        private static readonly int spanCount = Enum.GetValues<CalendarSpan>().Length;

        // Shows the calendar panel of the window a control is in; the host's.
        public static Action<Control>? openPanel;

        // its parts, in Controls.ui.axml
        private readonly LabelControl range;
        private readonly LabelControl target;
        private readonly LabelControl dayTitle;
        private readonly LabelControl dayHint;
        private readonly LabelControl empty;
        private readonly ContainerControl spans;
        private readonly ContainerControl rows;
        private readonly CalendarListsControl lists;
        private readonly Control dayColumn;
        private readonly ScrollableControl scroller;
        public CalendarControl calendar { get; }

        private readonly SpanItem[] spanItems = new SpanItem[spanCount];
        private readonly DayList dayList = new DayList();
        private readonly Dictionary<PlannerTicket, CalendarList> listOf = new Dictionary<PlannerTicket, CalendarList>(64, ReferenceEqualityComparer.Instance);

        private readonly Action refill;
        private readonly Action<TabToolsControl.TabToolButton> pickSpan;

        // the day shown, null for today, and the day picked
        private DateOnly? anchorDay;
        private DateOnly picked;

        private DateTime readAt;
        private Vector3 accent;
        private PaletteDefinition? look;
        private float? pendingTop;

        // the list last edited here, and the one the ticket popup writes to
        private string? editedPath;
        private CalendarList? popupList;

        // the ticket as it was when its popup opened
        private PlannerTicket? popupWas;

        // Runs the planner menu's conditions before the menu opens here.
        static AppCalendarControl() => RuntimeHelpers.RunClassConstructor(typeof(PlannerEditorControl).TypeHandle);

        internal static AppCalendarControl? Of(Control? control)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (c is AppCalendarControl found) return found;
            return null;
        }

        public AppCalendarControl()
        {
            ControlParts.Build(this);
            range = (LabelControl)FindByName("AppCalendar.Range");
            target = (LabelControl)FindByName("AppCalendar.Target");
            dayTitle = (LabelControl)FindByName("AppCalendar.DayTitle");
            dayHint = (LabelControl)FindByName("AppCalendar.DayHint");
            empty = (LabelControl)FindByName("AppCalendar.Empty");
            spans = (ContainerControl)FindByName("AppCalendar.Spans");
            rows = (ContainerControl)FindByName("AppCalendar.Rows");
            lists = (CalendarListsControl)FindByName("AppCalendar.Lists");
            scroller = (ScrollableControl)FindByName("AppCalendar.Scroll");
            dayColumn = (Control)FindByName("AppCalendar.Day");

            CalendarLists saved = SettingsRegistry.Get<CalendarLists>();
            lists.preferredWidth = saved.listsWidth;
            dayColumn.preferredWidth = saved.dayWidth;
            Action<bool> saveWidths = _ => AppCalendar.SetWidths(lists.preferredWidth, dayColumn.preferredWidth);
            ((SplitterControl)FindByName("AppCalendar.ListsGrip")).onDragStop += saveWidths;
            ((SplitterControl)FindByName("AppCalendar.DayGrip")).onDragStop += saveWidths;

            refill = Refill;
            pickSpan = PickSpan;
            Tool("AppCalendar.Previous").pressed = _ => Step(-1);
            Tool("AppCalendar.Next").pressed = _ => Step(1);
            Tool("AppCalendar.Today").pressed = _ => GoToday();
            Tool("AppCalendar.NewTasks").pressed = ShowTargets;
            Tool("AppCalendar.Panel").pressed = button => openPanel?.Invoke(button);

            span = AppCalendar.span;
            contentZoom = DocumentEditorControl.DocumentZoom;
            picked = DateOnly.FromDateTime(Now);
            calendar = new CalendarControl(this);
            scroller.AddChild(calendar);
            pendingTop = MorningTop;

            accent = Accent;
            AppCalendar.changed += refill;
            AppCalendar.Open(accent);
            Refill();
            SetTicking(true);
        }

        private TabToolsControl.TabToolButton Tool(string name) => (TabToolsControl.TabToolButton)FindByName(name);

        public override void OnDestroy()
        {
            SetTicking(false);
            AppCalendar.changed -= refill;
            AppCalendar.Close();
            base.OnDestroy();
        }

        private Vector3 Accent => Palettes.ColorOf(Palettes.Surface(palette ?? Palettes.Default, PaletteRole.Accent));

        private float MorningTop => topHour * calendar.hourHeight * contentZoom;

        // Follows the lists, the look, the zoom and the minute.
        public override void OnTick()
        {
            base.OnTick();
            if (Accent != accent)
            {
                accent = Accent;
                AppCalendar.SetAccent(accent);
            }
            AppCalendar.Refresh();
            if (contentZoom != DocumentEditorControl.DocumentZoom)
            {
                contentZoom = DocumentEditorControl.DocumentZoom;
                calendar.Rezoom();
            }

            DateTime now = Now;
            DateTime minute = MinuteOf(now);
            if (minute != readAt)
            {
                if (picked == DateOnly.FromDateTime(readAt)) picked = DateOnly.FromDateTime(now);
                Refill();
            }
            else if (look != (palette ?? Palettes.Default)) Refill();
            WorkScheduler.RequestFrameAt(Engine.totalTime + (minute.AddMinutes(1) - now).TotalSeconds);
        }

        private static DateTime MinuteOf(DateTime time) => new DateTime(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0);

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            if (pendingTop is float top && finalRect.height > 0f)
            {
                pendingTop = null;
                scroller.SetScrollOffset(new Vector2(0f, top));
            }
            base.ArrangeCore(finalRect);
        }

        #region ---- filling ----
        private void Refill()
        {
            if (destroyed) return;

            DateTime now = Now;
            readAt = MinuteOf(now);
            look = palette ?? Palettes.Default;
            AppCalendar.Want(anchor);
            AppCalendar.Want(picked);
            DayList.Timed(AppCalendar.shown, tickets, listOf);
            if (selected != null && !listOf.ContainsKey(selected)) selected = null;
            if (expanded != null && (!listOf.ContainsKey(expanded) || !CanExpand(expanded))) expanded = null;
            calendar.Changed();
            lists.Refill();
            FillHeader();
            FillDay(now);
        }

        private void FillHeader()
        {
            range.text = RangeText();
            target.text = AppCalendar.target?.name ?? "No list";
            for (int i = 0; i < spanCount; i++) spanItems[i] = new SpanItem((CalendarSpan)i, i == (int)span);
            spans.Fill<SpanItem>(spanItems);
            for (int i = 0; i < spanCount; i++) ((TabToolsControl.TabToolButton)spans.children[i]).pressed = pickSpan;
        }

        // The days shown, in the user's date order.
        private string RangeText()
        {
            if (span == CalendarSpan.Month) return anchor.ToString("MMMM yyyy", CultureInfo.InvariantCulture);

            DateTime first = calendar.first.ToDateTime(TimeOnly.MinValue);
            if (span == CalendarSpan.Day) return $"{first.ToString("dddd", CultureInfo.InvariantCulture)} {DateFormats.DayMonth(first, true)}";

            DateTime last = first.AddDays(6);
            return $"{DateFormats.DayMonth(first, first.Year != last.Year)} \u2013 {DateFormats.DayMonth(last, true)}";
        }

        private void FillDay(DateTime now)
        {
            string title = $"{picked.ToString("dddd", CultureInfo.InvariantCulture)} {DateFormats.DayMonth(picked.ToDateTime(TimeOnly.MinValue), picked.Year != now.Year)}";
            dayTitle.text = picked == DateOnly.FromDateTime(now) ? $"Today \u00B7 {title}" : title;
            dayHint.text = span == CalendarSpan.Month ? "Click a day to pick it" : "Click a day's name to pick it";

            dayList.BuildTasks(AppCalendar.shown, picked, now);
            ReadOnlySpan<DayItem> items = dayList.rows;
            rows.Fill<DayItem>(items);
            for (int i = 0; i < items.Length; i++)
                CalendarPanelControl.FillRow((Control)rows.children[i], items[i], "AppCalendar.Tick", "AppCalendar.Box", "AppCalendar.Chip", "AppCalendar.OpenList", TickRow);

            if (items.Length > 0)
            {
                empty.Hide();
                return;
            }
            empty.text = AppCalendar.shown.Length == 0 ? "No lists shown" : "No tasks without a time";
            empty.Show();
        }
        #endregion

        #region ---- header ----
        private void PickSpan(TabToolsControl.TabToolButton button)
        {
            if (!ItemList.TryItem(button, out SpanItem item) || item.span == span) return;

            if (span == CalendarSpan.Month) pendingTop = MorningTop;
            span = item.span;
            unsnapped = false;
            AppCalendar.span = span;
            Moved();
        }

        // Lays the grid out for other days now, and fills the rest once the press is over.
        private void Moved()
        {
            calendar.Changed();
            Engine.Post(refill);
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
            Moved();
        }

        public void GoToday()
        {
            anchorDay = null;
            unsnapped = false;
            picked = DateOnly.FromDateTime(Now);
            Moved();
        }

        // The shown lists a new task can go into.
        private void ShowTargets(TabToolsControl.TabToolButton button)
        {
            ReadOnlySpan<CalendarList> shown = AppCalendar.shown;
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(shown.Length + 1);
            for (int i = 0; i < shown.Length; i++)
            {
                CalendarList list = shown[i];
                if (!list.isShown || !list.tasks.isWritable) continue;
                entries.Add(new ContextMenuCheck(list.name, () => AppCalendar.target?.path == list.path, _ =>
                {
                    ContextMenus.Close();
                    AppCalendar.SetTarget(list.path);
                }));
            }
            if (entries.Count == 0) entries.Add(new ContextMenuTitle("No lists shown"));
            ContextMenus.Open(entries, button, new Vector2(button.arrangedRect.x, button.arrangedRect.Bottom));
        }
        #endregion

        #region ---- grid ----
        public List<PlannerTicket> tickets { get; } = new List<PlannerTicket>(64);
        public string ColorOf(PlannerTicket ticket) => listOf.TryGetValue(ticket, out CalendarList? list) ? list.tasks.document.ColorOf(ticket) : PlannerDocument.defaultColor;
        public DateTime Now => AppCalendar.clock();

        public CalendarSpan span { get; private set; }
        public DateOnly anchor => anchorDay ?? DateOnly.FromDateTime(Now);
        public bool unsnapped { get; private set; }
        public float contentZoom { get; private set; }

        public PlannerTicket? selected { get; private set; }
        public PlannerTicket? expanded { get; private set; }
        public DateOnly? pickedDay => picked;

        public bool hasFound => false;
        public bool IsFound(PlannerTicket ticket) => false;

        public void StepDays(int days)
        {
            anchorDay = anchor.AddDays(days);
            unsnapped = true;
            Moved();
        }

        public void PickDay(DateOnly day)
        {
            picked = day;
            Moved();
        }

        public void Select(PlannerTicket? ticket)
        {
            if (ReferenceEquals(selected, ticket)) return;

            selected = ticket;
            calendar.InvalidateArrange();
        }

        private static bool CanExpand(PlannerTicket ticket) => ticket.description.Length > 0 || ticket.subTasks != null;

        public void Expand(PlannerTicket? ticket)
        {
            if (ticket != null && !CanExpand(ticket)) ticket = null;
            if (ReferenceEquals(expanded, ticket)) return;

            expanded = ticket;
            calendar.Changed();
        }

        public void PressedOn(PlannerTicket? ticket, Control from, Vector2 point) => UIEngine.SetActiveControl(from);
        #endregion

        #region ---- editing ----
        // The open list a ticket is in; null once it is let go.
        private CalendarList? HeldListOf(PlannerTicket? ticket) =>
            ticket != null && listOf.TryGetValue(ticket, out CalendarList? list) ? Held(list) : null;

        // A list that is still open; an outside calendar's is opened again whenever its source changes.
        private static CalendarList? Held(CalendarList list)
        {
            if (AppCalendar.IsHeld(list)) return list;
            if (list.outside == null) return null;

            ReadOnlySpan<CalendarList> shown = AppCalendar.shown;
            for (int i = 0; i < shown.Length; i++)
                if (shown[i].outside == list.outside) return shown[i];
            return null;
        }

        public void EditSelected()
        {
            if (HeldListOf(selected) is not CalendarList list || !list.tasks.CanEdit(selected!) || calendar.BlockRect(selected!) is not LayoutRect block) return;

            popupList = list;
            popupWas = selected!.Clone();
            PlannerTicketPopup.Open(this, calendar, new Vector2(block.x, block.Bottom), selected);
        }

        public void NewAt(TimeRange time, Control from, Vector2 point)
        {
            if (AppCalendar.target is not CalendarList list) return;

            popupList = list;
            PlannerTicketPopup.Open(this, from, point, null, time);
        }

        public void CommitTime(PlannerTicket ticket, PlannerTicket before, string label)
        {
            if (ticket.time == before.time || HeldListOf(ticket) is not CalendarList list) return;
            TimeRange time = ticket.time;
            if (!list.tasks.CanEdit(ticket))
            {
                PutBack(ticket, time, before.time);
                return;
            }
            Engine.Post(() =>
            {
                if (list.outside?.IsRepeating(ticket) == true)
                    AskDays(ticket, list.outside.FitsEveryDay(ticket, in time), isEveryDay => Commit(list, ticket, before, time, label, isEveryDay), () => PutBack(ticket, time, before.time));
                else Commit(list, ticket, before, time, label, false);
            });
        }

        private void Commit(CalendarList list, PlannerTicket ticket, PlannerTicket before, TimeRange time, string label, bool isEveryDay)
        {
            if (destroyed || Held(list) is not CalendarList held) return;

            editedPath = held.path;
            ticket.time = time;
            held.tasks.CommitTime(ticket, before, label, isEveryDay);
            calendar.Changed();
        }

        // Undoes a drag nothing came of.
        private void PutBack(PlannerTicket ticket, TimeRange dragged, TimeRange was)
        {
            if (ticket.time == dragged) ticket.time = was;
            if (!destroyed) calendar.Changed();
        }

        // Asks whether a repeating event changes on its day alone or on every day.
        private void AskDays(PlannerTicket ticket, bool canEveryDay, Action<bool> change, Action? cancel)
        {
            if (ConfirmWindow.isOpen)
            {
                cancel?.Invoke();
                return;
            }

            (string, Action<bool>?) no = ("Cancel", _ => cancel?.Invoke());
            (string, Action<bool>?) one = ("This day", _ => change(false));
            string message = $"\"{ticket.name}\" repeats. ";
            if (canEveryDay) ConfirmWindow.Ask(UIEngine.WindowOf(this), message + "Change it on this day or on every day?", null, no, one, ("Every day", _ => change(true)));
            else ConfirmWindow.Ask(UIEngine.WindowOf(this), message + "Change it on this day only?", null, no, one);
        }

        public void ToggleSelectedDone()
        {
            if (HeldListOf(selected) is CalendarList list) SetDone(list, selected!, !selected!.isDone);
        }

        public void DeleteSelected()
        {
            if (HeldListOf(selected) is not CalendarList list) return;
            if (list.outside != null)
            {
                AskDelete(list, list.outside, selected!);
                return;
            }

            editedPath = list.path;
            list.tasks.Delete(selected!);
        }

        // An outside event can't be brought back, so it asks first.
        private void AskDelete(CalendarList list, OutsideCalendar outside, PlannerTicket ticket)
        {
            if (!outside.CanEdit(ticket) || ConfirmWindow.isOpen) return;

            Action<bool> delete = isEveryDay => Held(list)?.tasks.Delete(ticket, isEveryDay);
            (string, Action<bool>?) no = ("Cancel", static _ => { });
            string message = $"Delete \"{ticket.name}\" from {outside.name}? This can't be undone.";
            if (outside.IsRepeating(ticket)) ConfirmWindow.AskDelete(UIEngine.WindowOf(this), message, null, no, ("This day", _ => delete(false)), ("Every day", _ => delete(true)));
            else ConfirmWindow.AskDelete(UIEngine.WindowOf(this), message, null, no, ("Delete", _ => delete(false)));
        }

        private void SetDone(CalendarList list, PlannerTicket ticket, bool isDone)
        {
            if (!AppCalendar.IsHeld(list)) return;

            editedPath = list.path;
            list.tasks.SetDone(ticket, isDone);
        }

        private void TickRow(TabToolsControl.TabToolButton button)
        {
            if (!ItemList.TryItem(button, out DayItem item) || item.list is not CalendarList list || item.ticket is not PlannerTicket ticket) return;

            UIEngine.SetActiveControl(calendar);
            Engine.Post(() => SetDone(list, ticket, !item.isDone));
        }

        // The list last edited here, while it is shown.
        private TaskList? Edited
        {
            get
            {
                ReadOnlySpan<CalendarList> shown = AppCalendar.shown;
                for (int i = 0; i < shown.Length; i++)
                    if (string.Equals(shown[i].path, editedPath, StringComparison.OrdinalIgnoreCase)) return shown[i].tasks;
                return null;
            }
        }

        public void Undo()
        {
            Edited?.Undo();
            calendar.Changed();
        }

        public void Redo()
        {
            Edited?.Redo();
            calendar.Changed();
        }
        #endregion

        #region ---- ticket popup ----
        PlannerDocument ITicketHost.document => popupList!.tasks.document;
        PlannerTicket? ITicketHost.selected => null;
        bool ITicketHost.isNote => popupList!.tasks.isNote;
        bool ITicketHost.isWritable => popupList!.tasks.isWritable;
        bool ITicketHost.isOutside => popupList!.outside != null;

        void ITicketHost.Apply(PlannerTicket? ticket, PlannerTicket draft)
        {
            if (popupList == null || Held(popupList) is not CalendarList list) return;
            if (list.tasks.isNote && ticket != null && IsSameTask(ticket, draft)) return;

            if (list.outside != null && ticket != null)
            {
                TakeUntouched(ticket, draft);
                if (draft.name == ticket.name && draft.time == ticket.time) return;
                if (list.outside.IsRepeating(ticket))
                {
                    TimeRange time = TaskList.EventTime(draft.time, ticket.time);
                    Engine.Post(() => AskDays(ticket, list.outside.FitsEveryDay(ticket, in time), isEveryDay => ApplyTo(list, ticket, draft, isEveryDay), null));
                    return;
                }
            }
            ApplyTo(list, ticket, draft, false);
        }

        private void ApplyTo(CalendarList list, PlannerTicket? ticket, PlannerTicket draft, bool isEveryDay)
        {
            if (destroyed || Held(list) is not CalendarList held) return;

            editedPath = held.path;
            held.tasks.Apply(ticket, draft, isEveryDay);
            calendar.Changed();
        }

        // Boxes left as the popup opened with them take the event as it is now.
        private void TakeUntouched(PlannerTicket ticket, PlannerTicket draft)
        {
            TimeRange was = popupWas!.time;
            if (draft.name == popupWas.name || draft.name.Length == 0) draft.name = ticket.name;
            if (draft.time == PlannerTicketPopup.Parse(PlannerTicketPopup.Format(was, false), PlannerTicketPopup.Format(was, true), was)) draft.time = ticket.time;
        }

        // Whether a draft changes nothing a note keeps of a task; one with no name keeps the old one.
        private static bool IsSameTask(PlannerTicket ticket, PlannerTicket draft) =>
            (draft.name.Length == 0 || draft.name == ticket.name) && draft.time == ticket.time && draft.categoryId == ticket.categoryId;
        #endregion

        #region ---- tab ----
        public string? path => null;
        public bool isDirty => false;
        public bool hasBar => false;

        public void Save() { }

        public void Repath(string newPath, string name) { }

        public SessionTab ViewState() => new SessionTab();

        public void RestoreView(SessionTab view) { }
        #endregion
    }
}
