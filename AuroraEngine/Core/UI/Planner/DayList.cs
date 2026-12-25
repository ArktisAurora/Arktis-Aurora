using ArctisAurora.Core.UI.Notes;

namespace ArctisAurora.Core.UI.Planner
{
    public enum DaySection : byte { Overdue, AllDay, Schedule, Due, List }

    public enum DayRow : byte { Heading, Block, Due, Task, Entry }

    // One row of a day: a section's heading, a task with a time, a deadline, a task to tick, or a list shown as one entry.
    public readonly struct DayItem : IListItem
    {
        public readonly DaySection section;
        public readonly DayRow row;
        public readonly string text;

        // what tells it apart in its section
        public object Key { get; }

        public CalendarList? list { get; init; }
        public PlannerTicket? ticket { get; init; }

        public string color { get; init; } = PlannerDocument.defaultColor;

        // a block's times, a deadline's list or an entry's count
        public string detail { get; init; } = string.Empty;

        // a task's deadline chip and how many tasks it is nested in
        public string chip { get; init; } = string.Empty;
        public bool isLate { get; init; }
        public bool isToday { get; init; }
        public int depth { get; init; }

        public bool isDone { get; init; }

        // a heading over what is overdue
        public bool isAlert { get; init; }

        // a heading or an entry of a list that is on top that day
        public bool isPinned { get; init; }

        public DayItem(DaySection section, DayRow row, string text, object? who)
        {
            this.section = section;
            this.row = row;
            this.text = text;
            Key = (section, who);
        }

        public bool isHeading => row == DayRow.Heading;
        public bool isBlock => row == DayRow.Block;
        public bool isDue => row == DayRow.Due;
        public bool isTask => row == DayRow.Task;
        public bool isEntry => row == DayRow.Entry;
        public bool hasChip => chip.Length > 0;

        // what picks its look
        public bool isAlertHeading => isHeading && isAlert;
        public bool isBlockDone => isBlock && isDone;
        public bool isDueDone => isDue && isDone;
        public bool isDueLate => isDue && isLate;
        public bool isSubTask => isTask && depth > 0;
        public int guideDepth => Math.Max(0, depth - 1);
        public bool isNotPinned => !isPinned;
        public PaletteRole ink => isDone ? PaletteRole.MutedInk : PaletteRole.Ink;
        public float struck => isDone ? 1f : 0f;
    }

    // What the shown lists hold for one day, as rows.
    public sealed class DayList
    {
        // the steps of a list's Depth setting that are no number of levels
        private const int asEntry = 0;
        private static readonly int everyLevel = NoteListSettings.depths.Length - 1;

        private readonly record struct Placed(CalendarList list, PlannerTicket ticket, int group, int at);

        private DayItem[] items = new DayItem[32];
        private int count;

        // the lists in the day's order and their tasks within each one's depth, reused from one day to the next
        private readonly List<CalendarList> ordered = new List<CalendarList>(8);
        private readonly List<Placed> tasks = new List<Placed>(64);
        private readonly List<Placed> picked = new List<Placed>(16);

        public ReadOnlySpan<DayItem> rows => items.AsSpan(0, count);

        // Reads a day. Overdue tasks and tasks without a time are today's only.
        public void Build(ReadOnlySpan<CalendarList> lists, DateOnly day, DateTime now)
        {
            Begin(lists, day);
            DateTime start = day.ToDateTime(TimeOnly.MinValue);
            bool isToday = start == now.Date;
            if (isToday) AddOverdue(now);
            AddBlocks(DaySection.AllDay, "All day", start);
            AddBlocks(DaySection.Schedule, "Schedule", start);
            AddDue(start, now);
            if (isToday)
                for (int i = 0; i < ordered.Count; i++) AddList(ordered[i], day, now);
            End();
        }

        // Reads what stands beside a calendar's grid for a day: its tasks without a time, and on today what is overdue.
        public void BuildTasks(ReadOnlySpan<CalendarList> lists, DateOnly day, DateTime now)
        {
            Begin(lists, day);
            if (day == DateOnly.FromDateTime(now)) AddOverdue(now);
            for (int i = 0; i < ordered.Count; i++) AddList(ordered[i], day, now);
            End();
        }

        private void Begin(ReadOnlySpan<CalendarList> lists, DateOnly day)
        {
            Array.Clear(items, 0, count);
            count = 0;
            Order(lists, day);
            ReadTasks();
        }

        private void End()
        {
            ordered.Clear();
            tasks.Clear();
            picked.Clear();
        }

        #region ---- reading ----
        // The lists on top that weekday first, then the rest, each in rank order.
        private void Order(ReadOnlySpan<CalendarList> lists, DateOnly day)
        {
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < lists.Length; i++)
                    if (lists[i].isShown && IsOnTop(lists[i], day) == (pass == 0)) ordered.Add(lists[i]);
        }

        private static bool IsOnTop(CalendarList list, DateOnly day) => list.settings.IsOnTop(((int)day.DayOfWeek + 6) % 7);

        // Every list's tasks by group and place.
        private void ReadTasks()
        {
            for (int l = 0; l < ordered.Count; l++)
            {
                CalendarList list = ordered[l];
                PlannerDocument document = list.tasks.document;
                int step = list.settings.depthStep;
                int first = tasks.Count;
                for (int i = 0; i < document.tickets.Count; i++)
                {
                    PlannerTicket ticket = document.tickets[i];
                    if (Reaches(ticket, step)) tasks.Add(new Placed(list, ticket, list.tasks.isNote ? 0 : GroupOf(document, ticket), i));
                }
                tasks.Sort(first, tasks.Count - first, byPlace);
            }
        }

        private static readonly Comparer<Placed> byPlace = Comparer<Placed>.Create(static (a, b) =>
        {
            int order = a.group.CompareTo(b.group);
            if (order == 0) order = a.ticket.order.CompareTo(b.ticket.order);
            if (order == 0) order = a.ticket.time.start.CompareTo(b.ticket.time.start);
            return order != 0 ? order : a.at.CompareTo(b.at);
        });

        private static int GroupOf(PlannerDocument document, PlannerTicket ticket)
        {
            for (int i = 0; i < document.categories.Count; i++)
                if (document.categories[i].id == ticket.categoryId) return i;
            return 0;
        }

        private static bool Reaches(PlannerTicket ticket, int step) => step == everyLevel || ticket.level < step;

        // Puts every shown list's tasks that have a time and are within its depth in a calendar's list.
        internal static void Timed(ReadOnlySpan<CalendarList> lists, List<PlannerTicket> into, Dictionary<PlannerTicket, CalendarList> listOf)
        {
            into.Clear();
            listOf.Clear();
            for (int l = 0; l < lists.Length; l++)
            {
                if (!lists[l].isShown) continue;

                List<PlannerTicket> tickets = lists[l].tasks.document.tickets;
                int step = lists[l].settings.depthStep;
                for (int i = 0; i < tickets.Count; i++)
                {
                    if (!tickets[i].hasTime || !Reaches(tickets[i], step)) continue;
                    into.Add(tickets[i]);
                    listOf[tickets[i]] = lists[l];
                }
            }
        }
        #endregion

        #region ---- what a task is that day ----
        // An open deadline that has passed, or one ticked late today.
        private static bool IsOverdue(PlannerTicket ticket, DateTime now) =>
            ticket.time.shape == TimeShape.Deadline && ticket.time.end <= now && IsOpen(ticket, now) && (ticket.done is not DateTime done || done > ticket.time.end);

        // Not done, or ticked today and not in the archive yet.
        private static bool IsOpen(PlannerTicket ticket, DateTime now) =>
            !ticket.archived && (ticket.done is not DateTime done || done.Date == now.Date);

        private static bool IsWithoutTime(PlannerTicket ticket, DateTime now) => !ticket.hasTime && IsOpen(ticket, now);

        // A start and an end that take any of a day, or a deadline on it.
        private static bool IsOn(PlannerTicket ticket, DateTime start) => ticket.time.shape switch
        {
            TimeShape.Range => ticket.time.start < start.AddDays(1) && (ticket.time.end > start || ticket.time.start >= start),
            TimeShape.Deadline => ticket.time.lastDay == start,
            _ => false
        };

        private static bool IsAllDay(PlannerTicket ticket) => ticket.time.allDay || ticket.time.end - ticket.time.start >= TimeSpan.FromDays(1);

        private static bool HasListedSubTask(in Placed parent, DateTime now)
        {
            if (parent.ticket.subTasks is not List<PlannerTicket> subTasks) return false;

            int step = parent.list.settings.depthStep;
            for (int i = 0; i < subTasks.Count; i++)
                if (Reaches(subTasks[i], step) && IsWithoutTime(subTasks[i], now)) return true;
            return false;
        }
        #endregion

        #region ---- rows ----
        private void AddOverdue(DateTime now)
        {
            bool hasHeading = false;
            for (int i = 0; i < tasks.Count; i++)
            {
                if (!IsOverdue(tasks[i].ticket, now)) continue;

                if (!hasHeading) Add(new DayItem(DaySection.Overdue, DayRow.Heading, "Overdue", null) { isAlert = true });
                hasHeading = true;
                Add(TaskRow(DaySection.Overdue, tasks[i], 0, now));
            }
        }

        // The tasks with a start and an end that day: all day long, or at a time of it.
        private void AddBlocks(DaySection section, string heading, DateTime start)
        {
            picked.Clear();
            for (int i = 0; i < tasks.Count; i++)
            {
                PlannerTicket ticket = tasks[i].ticket;
                if (ticket.time.shape == TimeShape.Range && IsAllDay(ticket) == (section == DaySection.AllDay) && IsOn(ticket, start))
                    picked.Add(tasks[i] with { at = i });
            }
            if (picked.Count == 0) return;

            picked.Sort(static (a, b) =>
            {
                int order = a.ticket.time.start.CompareTo(b.ticket.time.start);
                return order != 0 ? order : a.at.CompareTo(b.at);
            });
            Add(new DayItem(section, DayRow.Heading, heading, null));
            for (int i = 0; i < picked.Count; i++)
            {
                PlannerTicket ticket = picked[i].ticket;
                Add(new DayItem(section, DayRow.Block, ticket.name, ticket)
                {
                    list = picked[i].list,
                    ticket = ticket,
                    color = picked[i].list.tasks.document.ColorOf(ticket),
                    detail = section == DaySection.AllDay ? DaysText(ticket.time) : $"{DateFormats.Time(ticket.time.start)}\u2013{DateFormats.Time(ticket.time.end)}",
                    isDone = ticket.isDone
                });
            }
        }

        // "17 Dec", "17-20 Dec" or "30 Dec-2 Jan", in the user's date order.
        private static string DaysText(in TimeRange time)
        {
            DateTime first = time.start.Date;
            DateTime last = time.lastDay;
            string start = DateFormats.DayMonth(first, false);
            if (first == last) return start;

            string end = DateFormats.DayMonth(last, false);
            if (first.Month != last.Month || first.Year != last.Year) return $"{start}\u2013{end}";
            return char.IsDigit(start[0]) ? $"{first.Day}\u2013{end}" : $"{start}\u2013{last.Day}";
        }

        // The deadlines of the day but those listed as overdue.
        private void AddDue(DateTime start, DateTime now)
        {
            bool isToday = start == now.Date;
            bool isAnyOpen = false;
            picked.Clear();
            for (int i = 0; i < tasks.Count; i++)
            {
                PlannerTicket ticket = tasks[i].ticket;
                if (ticket.time.shape != TimeShape.Deadline || !IsOn(ticket, start) || isToday && IsOverdue(ticket, now)) continue;

                picked.Add(tasks[i] with { at = i });
                isAnyOpen |= !ticket.isDone;
            }
            if (picked.Count == 0) return;

            picked.Sort(static (a, b) =>
            {
                int order = a.ticket.time.end.CompareTo(b.ticket.time.end);
                return order != 0 ? order : a.at.CompareTo(b.at);
            });
            bool isPast = start < now.Date;
            Add(new DayItem(DaySection.Due, DayRow.Heading, isToday ? "Due today" : isPast ? "Was due" : "Due", null) { isAlert = isPast && isAnyOpen });
            for (int i = 0; i < picked.Count; i++)
            {
                PlannerTicket ticket = picked[i].ticket;
                Add(new DayItem(DaySection.Due, DayRow.Due, ticket.name, ticket)
                {
                    list = picked[i].list,
                    ticket = ticket,
                    color = picked[i].list.tasks.document.ColorOf(ticket),
                    detail = picked[i].list.name,
                    isLate = ticket.IsLate(now),
                    isDone = ticket.isDone
                });
            }
        }

        // A list's tasks without a time, and those with one that have such sub-tasks; or the list as one entry.
        private void AddList(CalendarList list, DateOnly day, DateTime now)
        {
            if (list.settings.isDatedOnly) return;
            bool isPinned = IsOnTop(list, day);
            if (list.settings.depthStep == asEntry)
            {
                AddEntry(list, isPinned);
                return;
            }

            bool hasHeading = false;
            for (int i = 0; i < tasks.Count; i++)
            {
                if (!ReferenceEquals(tasks[i].list, list)) continue;
                PlannerTicket ticket = tasks[i].ticket;
                if (!IsWithoutTime(ticket, now) && !(ticket.hasTime && IsOpen(ticket, now) && HasListedSubTask(tasks[i], now))) continue;

                if (!hasHeading) Add(new DayItem(DaySection.List, DayRow.Heading, list.name, list) { list = list, isPinned = isPinned });
                hasHeading = true;
                Add(TaskRow(DaySection.List, tasks[i], ticket.level, now));
            }
        }

        private void AddEntry(CalendarList list, bool isPinned)
        {
            List<PlannerTicket> tickets = list.tasks.document.tickets;
            int open = 0;
            for (int i = 0; i < tickets.Count; i++)
                if (!tickets[i].isDone) open++;
            if (open > 0) Add(new DayItem(DaySection.List, DayRow.Entry, list.name, list) { list = list, detail = open.ToString(), isPinned = isPinned });
        }

        private static DayItem TaskRow(DaySection section, in Placed task, int depth, DateTime now)
        {
            PlannerTicket ticket = task.ticket;
            bool hasChip = ticket.hasTime && !ticket.isDone;
            DeadlineChip chip = hasChip ? DeadlineChip.Of(ticket.time, now) : default;
            return new DayItem(section, DayRow.Task, ticket.name, ticket)
            {
                list = task.list,
                ticket = ticket,
                color = task.list.tasks.document.ColorOf(ticket),
                chip = hasChip ? chip.text : string.Empty,
                isLate = chip.isLate,
                isToday = chip.isToday,
                depth = depth,
                isDone = ticket.isDone
            };
        }

        private void Add(in DayItem item)
        {
            if (count == items.Length) Array.Resize(ref items, count * 2);
            items[count++] = item;
        }
        #endregion

        // Puts the colours of the tasks with a time on a day in a buffer, each once, until it is full; says how many.
        public static int Colors(ReadOnlySpan<CalendarList> lists, DateOnly day, Span<string> into)
        {
            DateTime start = day.ToDateTime(TimeOnly.MinValue);
            int found = 0;
            for (int l = 0; l < lists.Length; l++)
            {
                if (!lists[l].isShown) continue;

                PlannerDocument document = lists[l].tasks.document;
                int step = lists[l].settings.depthStep;
                for (int i = 0; i < document.tickets.Count; i++)
                {
                    PlannerTicket ticket = document.tickets[i];
                    if (!IsOn(ticket, start) || !Reaches(ticket, step)) continue;

                    string color = document.ColorOf(ticket);
                    if (into[..found].Contains(color)) continue;
                    if (found == into.Length) return found;
                    into[found++] = color;
                }
            }
            return found;
        }
    }
}
