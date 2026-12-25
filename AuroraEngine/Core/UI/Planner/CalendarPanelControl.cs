using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Globalization;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    // The letter over one column of the calendar panel's month.
    public readonly record struct WeekdayItem(int column, string text) : IListItem
    {
        public object Key => column;
    }

    // One day of the calendar panel's month, with the colours of up to three of its tasks.
    public readonly struct MonthDayItem : IListItem
    {
        public readonly DateOnly day;
        public readonly bool isInMonth;
        public readonly bool isToday;
        public readonly bool isPicked;
        public readonly string text;

        // the dots; one that is hidden has any colour
        public string first { get; init; } = PlannerDocument.defaultColor;
        public string second { get; init; } = PlannerDocument.defaultColor;
        public string third { get; init; } = PlannerDocument.defaultColor;
        public int dots { get; init; }

        public object Key => day;

        public MonthDayItem(DateOnly day, bool isInMonth, bool isToday, bool isPicked)
        {
            this.day = day;
            this.isInMonth = isInMonth;
            this.isToday = isToday;
            this.isPicked = isPicked;
            text = day.Day.ToString(CultureInfo.InvariantCulture);
        }

        public bool isFirstHidden => dots < 1;
        public bool isSecondHidden => dots < 2;
        public bool isThirdHidden => dots < 3;

        public PaletteRole ground => isPicked ? PaletteRole.SubField : PaletteRole.Clear;
        public AccentRole accent => isPicked ? AccentRole.Under : AccentRole.None;
        public PaletteRole ink => isInMonth ? PaletteRole.Ink : PaletteRole.MutedInk;
    }

    // The left rail's calendar: a month, and what the ticked lists hold for the picked day.
    [A_XSDType("CalendarPanel", "UI")]
    public sealed class CalendarPanelControl : StackPanelControl, ISidePanel
    {
        private const int daysInWeek = 7;

        // its parts, in Controls.ui.axml
        private readonly LabelControl month;
        private readonly LabelControl dayTitle;
        private readonly LabelControl empty;
        private readonly ContainerControl weekdays;
        private readonly ContainerControl days;
        private readonly ContainerControl rows;

        private readonly WeekdayItem[] weekdayItems = new WeekdayItem[daysInWeek];
        private readonly MonthDayItem[] dayItems = new MonthDayItem[daysInWeek * 6];
        private readonly string[] colors = new string[3];
        private readonly DayList dayList = new DayList();

        private readonly Action refill;
        private readonly Action<TabToolsControl.TabToolButton> pickDay;
        private readonly Action<TabToolsControl.TabToolButton> tick;
        private static readonly Action<TabToolsControl.TabToolButton> openList = OpenList;

        // the first day of the month shown, the day whose tasks show, and the minute they were read at
        private DateOnly shownMonth;
        private DateOnly picked;
        private DateTime readAt;
        private Vector3 accent;
        private bool isOpen;

        // Shows the full calendar in the window a control is in; the host's.
        public static Action<Control>? openFull;

        public override bool takesActiveControl => false;

        public CalendarPanelControl()
        {
            ControlParts.Build(this);
            month = (LabelControl)FindByName("CalendarPanel.Month");
            dayTitle = (LabelControl)FindByName("CalendarPanel.DayTitle");
            empty = (LabelControl)FindByName("CalendarPanel.Empty");
            weekdays = (ContainerControl)FindByName("CalendarPanel.Weekdays");
            days = (ContainerControl)FindByName("CalendarPanel.Days");
            rows = (ContainerControl)FindByName("CalendarPanel.Rows");

            refill = Refill;
            pickDay = PickDay;
            tick = Tick;
            Tool(this, "CalendarPanel.Previous").pressed = _ => Step(-1);
            Tool(this, "CalendarPanel.Next").pressed = _ => Step(1);
            Tool(this, "CalendarPanel.Today").pressed = _ => Pick(DateOnly.FromDateTime(AppCalendar.clock()));
            Tool(this, "CalendarPanel.Expand").pressed = static button => openFull?.Invoke(button);
            Tool(this, "CalendarPanel.Full").pressed = static button => openFull?.Invoke(button);
        }

        private static TabToolsControl.TabToolButton Tool(Control root, string name) => (TabToolsControl.TabToolButton)root.FindByName(name);

        #region ---- opening ----
        public void Opened()
        {
            if (isOpen) return;

            isOpen = true;
            accent = Accent;
            AppCalendar.changed += refill;
            AppCalendar.Open(accent);
            picked = DateOnly.FromDateTime(AppCalendar.clock());
            shownMonth = MonthOf(picked);
            Refill();
            SetTicking(true);
        }

        public void Closed()
        {
            if (!isOpen) return;

            isOpen = false;
            SetTicking(false);
            AppCalendar.changed -= refill;
            AppCalendar.Close();
        }

        public override void OnDestroy()
        {
            Closed();
            base.OnDestroy();
        }

        private Vector3 Accent => Palettes.ColorOf(Palettes.Surface(palette ?? Palettes.Default, PaletteRole.Accent));

        // Follows the lists, the look and the minute, and asks for a frame at the next one.
        public override void OnTick()
        {
            base.OnTick();
            if (Accent != accent)
            {
                accent = Accent;
                AppCalendar.SetAccent(accent);
            }
            AppCalendar.Refresh();

            DateTime now = AppCalendar.clock();
            DateTime minute = MinuteOf(now);
            if (minute != readAt)
            {
                if (now.Date != readAt.Date && picked == DateOnly.FromDateTime(readAt))
                {
                    picked = DateOnly.FromDateTime(now);
                    shownMonth = MonthOf(picked);
                }
                Refill();
            }
            WorkScheduler.RequestFrameAt(Engine.totalTime + (minute.AddMinutes(1) - now).TotalSeconds);
        }

        private static DateTime MinuteOf(DateTime time) => new DateTime(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0);

        private static DateOnly MonthOf(DateOnly day) => new DateOnly(day.Year, day.Month, 1);
        #endregion

        #region ---- filling ----
        private void Refill()
        {
            if (!isOpen || destroyed) return;

            DateTime now = AppCalendar.clock();
            readAt = MinuteOf(now);
            AppCalendar.Want(shownMonth);
            AppCalendar.Want(picked);
            FillMonth(DateOnly.FromDateTime(now));
            FillDay(now);
        }

        // As many weeks as the month touches.
        private void FillMonth(DateOnly today)
        {
            month.text = shownMonth.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
            DateOnly first = DateFormats.WeekStart(shownMonth);
            for (int i = 0; i < daysInWeek; i++)
                weekdayItems[i] = new WeekdayItem(i, first.AddDays(i).ToString("ddd", CultureInfo.InvariantCulture)[..1]);
            weekdays.Fill<WeekdayItem>(weekdayItems);

            int before = shownMonth.DayNumber - first.DayNumber;
            int length = DateTime.DaysInMonth(shownMonth.Year, shownMonth.Month);
            int count = (before + length + daysInWeek - 1) / daysInWeek * daysInWeek;
            for (int i = 0; i < count; i++)
            {
                DateOnly day = first.AddDays(i);
                bool isInMonth = i >= before && i < before + length;
                int dots = isInMonth ? DayList.Colors(AppCalendar.shown, day, colors) : 0;
                dayItems[i] = new MonthDayItem(day, isInMonth, isInMonth && day == today, isInMonth && day == picked)
                {
                    dots = dots,
                    first = dots > 0 ? colors[0] : PlannerDocument.defaultColor,
                    second = dots > 1 ? colors[1] : PlannerDocument.defaultColor,
                    third = dots > 2 ? colors[2] : PlannerDocument.defaultColor
                };
            }
            days.Fill<MonthDayItem>(dayItems.AsSpan(0, count));
            for (int i = 0; i < count; i++) Tool((Control)days.children[i], "CalendarPanel.Day").pressed = pickDay;
        }

        private void FillDay(DateTime now)
        {
            string title = $"{picked.ToString("dddd", CultureInfo.InvariantCulture)} {DateFormats.DayMonth(picked.ToDateTime(TimeOnly.MinValue), picked.Year != now.Year)}";
            dayTitle.text = picked == DateOnly.FromDateTime(now) ? $"Today \u00B7 {title}" : title;

            dayList.Build(AppCalendar.shown, picked, now);
            ReadOnlySpan<DayItem> items = dayList.rows;
            rows.Fill<DayItem>(items);
            for (int i = 0; i < items.Length; i++)
                FillRow((Control)rows.children[i], items[i], "CalendarPanel.Tick", "CalendarPanel.Box", "CalendarPanel.Chip", "CalendarPanel.OpenList", tick);

            if (items.Length > 0)
            {
                empty.Hide();
                return;
            }
            empty.text = AppCalendar.shown.Length == 0 ? "No lists shown. Tick them in the full calendar." : "Nothing on this day";
            empty.Show();
        }

        // Fills the parts of a day's row that no template can: a task's tick and chip, and what a press does.
        internal static void FillRow(Control row, in DayItem item, string tickName, string boxName, string chipName, string entryName, Action<TabToolsControl.TabToolButton> tick)
        {
            if (item.isEntry) Tool(row, entryName).pressed = openList;
            if (!item.isTask) return;

            Tool(row, tickName).pressed = tick;
            ((TaskTickControl)row.FindByName(boxName)).Fill<TaskTick>(new[] { new TaskTick(item.isDone, item.color) });
            TaskChipControl chip = (TaskChipControl)row.FindByName(chipName);
            if (item.hasChip) chip.Fill<TaskChip>(new[] { new TaskChip(item.isLate ? TaskChipKind.Late : item.isToday ? TaskChipKind.Today : TaskChipKind.Later, item.chip) });
            else chip.Fill<TaskChip>(ReadOnlySpan<TaskChip>.Empty);
        }
        #endregion

        #region ---- pressing ----
        // Shows another month; the picked day stays.
        private void Step(int months)
        {
            shownMonth = shownMonth.AddMonths(months);
            Engine.Post(refill);
        }

        private void PickDay(TabToolsControl.TabToolButton button)
        {
            if (ItemList.TryItem(button, out MonthDayItem item) && item.isInMonth) Pick(item.day);
        }

        private void Pick(DateOnly day)
        {
            picked = day;
            shownMonth = MonthOf(day);
            Engine.Post(refill);
        }

        private static void Tick(TabToolsControl.TabToolButton button)
        {
            if (!ItemList.TryItem(button, out DayItem item) || item.list is not CalendarList list || item.ticket is not PlannerTicket ticket) return;

            Engine.Post(() => { if (AppCalendar.IsHeld(list)) list.tasks.SetDone(ticket, !item.isDone); });
        }

        private static void OpenList(TabToolsControl.TabToolButton button)
        {
            if (ItemList.TryItem(button, out DayItem item) && item.list != null) LinkIndex.openFile?.Invoke(item.list.path);
        }
        #endregion
    }
}
