using ArctisAurora.Core.Registry;

namespace ArctisAurora.Core.UI.Planner
{
    // Where calendars that are no file come from, such as an account. Asked and answering on the main thread.
    public interface IOutsideSource
    {
        // the heading over its calendars; empty while it has none to give
        string name { get; }

        // what is wrong or going on; empty when nothing is
        string status { get; }

        OutsideCalendar[] calendars { get; }

        // Raised after any of these, or a calendar's events, changed.
        event Action? changed;

        // Called every tick while a calendar shows, and once as the first one opens; reads again when it is due.
        void Refresh(bool isOpening);

        // Takes an edit to one of its calendars: it waits there, laid over the events, until the source has it.
        void Send(OutsideCalendar calendar, OutsideEdit edit);
    }

    [A_XSDType("OutsideTick", "Settings")]
    public sealed class OutsideTick
    {
        [A_XSDElementProperty("Id", "Settings", "The outside calendar's key.")]
        public string id { get; set; } = "";

        [A_XSDElementProperty("IsTicked", "Settings", "Whether the app calendar shows it.")]
        public bool isTicked { get; set; }
    }

    // The outside calendars ticked or unticked here; any other follows its source.
    [A_XSDType("OutsideTicks", "Settings", AllowedChildren = typeof(OutsideTick))]
    public sealed class OutsideTicks : ISettingsGroup
    {
        [A_XSDElementProperty("OutsideTick", "Settings")]
        public List<OutsideTick> entries = new List<OutsideTick>();

        public bool IsTicked(string id, bool otherwise)
        {
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].id == id) return entries[i].isTicked;
            return otherwise;
        }

        public void Set(string id, bool isTicked)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].id != id) continue;
                entries[i].isTicked = isTicked;
                return;
            }
            entries.Add(new OutsideTick { id = id, isTicked = isTicked });
        }
    }

    // An event as its source keeps it: once, repeating, or one changed day of a repeating one.
    public sealed class OutsideEvent
    {
        public string id = "";
        public string name = "";
        public string description = "";

        // UTC, or midnights when it lasts whole days; the end is exclusive
        public DateTime start;
        public DateTime end;
        public bool allDay;

        // how it comes back, and the zone it does so in
        public RepeatSet? repeat;
        public TimeZoneInfo zone = TimeZoneInfo.Local;

        // the repeating event it is one day of, and the start it stands in for
        public string? series;
        public DateTime original;

        // cancelled or declined; still takes the place of the start it stands in for
        public bool isHidden;

        // whether no edit may change it, and the source's mark for this version of it
        public bool isLocked;
        public string etag = "";

        internal OutsideEvent Clone() => (OutsideEvent)MemberwiseClone();

        // One start of a repeating event, as an event of its own.
        internal OutsideEvent DayOf(DateTime day)
        {
            OutsideEvent one = Clone();
            one.id = $"{id}@{day:O}";
            one.start = day;
            one.end = day + (end - start);
            one.repeat = null;
            one.series = id;
            one.original = day;
            one.etag = "";
            return one;
        }
    }

    public enum OutsideEditKind : byte { Add, Change, Delete }

    // What an edit can change of an event, with the times kept as the event keeps them.
    public readonly record struct OutsideFields(string name, DateTime start, DateTime end, bool allDay)
    {
        internal OutsideFields(OutsideEvent from) : this(from.name, from.start, from.end, from.allDay) { }
    }

    // One edit to an outside calendar: what it is for, and its fields as they were and as they are to be.
    public sealed class OutsideEdit
    {
        public readonly OutsideEditKind kind;

        // the event, and the start it is for when that is one day of a repeating event
        public readonly string id;
        public readonly DateTime? day;

        public readonly OutsideFields before;
        public readonly OutsideFields after;

        public bool changesName => before.name != after.name;
        public bool changesTime => before.start != after.start || before.end != after.end || before.allDay != after.allDay;

        public OutsideEdit(OutsideEditKind kind, string id, DateTime? day, in OutsideFields before, in OutsideFields after)
        {
            this.kind = kind;
            this.id = id;
            this.day = day;
            this.before = before;
            this.after = after;
        }

        // The edit that takes this one back.
        internal OutsideEdit Inverse() => new OutsideEdit(kind switch
        {
            OutsideEditKind.Add => OutsideEditKind.Delete,
            OutsideEditKind.Delete => OutsideEditKind.Add,
            _ => OutsideEditKind.Change
        }, id, day, in after, in before);

        // Whether an event still has what this was made on.
        public bool Fits(OutsideEvent at) => kind == OutsideEditKind.Delete || (!changesName || at.name == before.name)
            && (!changesTime || at.start == before.start && at.end == before.end && at.allDay == before.allDay);

        internal void Put(OutsideEvent into)
        {
            if (changesName) into.name = after.name;
            if (!changesTime) return;
            into.start = after.start;
            into.end = after.end;
            into.allDay = after.allDay;
        }
    }

    // One calendar of a source: its events, and a planner holding those near the days looked at.
    public sealed class OutsideCalendar
    {
        // the event a ticket shows, and the start it shows of it
        private readonly record struct Shown(OutsideEvent from, DateTime start);

        public readonly string key;
        public string name = "";
        public bool isTickedByDefault;
        public bool isTicked => SettingsRegistry.Get<OutsideTicks>().IsTicked(key, isTickedByDefault);

        // whether its source lets events be changed
        public bool isWritable;

        // the events as the source has them, and the edits it does not have yet, the oldest first
        public readonly Dictionary<string, OutsideEvent> events = new Dictionary<string, OutsideEvent>();
        public readonly List<OutsideEdit> waiting = new List<OutsideEdit>();
        public PlannerDocument document { get; } = PlannerDocument.Blank(null);

        // the events with the waiting edits made to them, and what each ticket shows of them
        private Dictionary<string, OutsideEvent> laid;
        private readonly Dictionary<PlannerTicket, Shown> shown = new Dictionary<PlannerTicket, Shown>();

        // the tickets by event, or by repeating event and start, kept from one build to the next
        private Dictionary<(string, DateTime), PlannerTicket> tickets = new Dictionary<(string, DateTime), PlannerTicket>();
        private Dictionary<(string, DateTime), PlannerTicket> before = new Dictionary<(string, DateTime), PlannerTicket>();
        private readonly HashSet<(string, DateTime)> replaced = new HashSet<(string, DateTime)>();
        private readonly List<DateTime> starts = new List<DateTime>();

        public OutsideCalendar(string key)
        {
            this.key = key;
            laid = events;
        }

        public string colorHex
        {
            get => document.categories[0].colorHex;
            set => document.categories[0].colorHex = value;
        }

        // Takes an event out, and the changed days of a repeating one with it.
        public void Remove(string id) => Remove(events, id);

        private static void Remove(Dictionary<string, OutsideEvent> among, string id)
        {
            if (!among.Remove(id)) return;
            foreach (KeyValuePair<string, OutsideEvent> pair in among)
                if (pair.Value.series == id) among.Remove(pair.Key);
        }

        #region ---- editing ----
        // The event an edit is for as the source has it; null when it has none, or no changed one for that day.
        public OutsideEvent? Find(OutsideEdit edit) => Find(events, edit.id, edit.day);

        private static OutsideEvent? Find(Dictionary<string, OutsideEvent> among, string id, DateTime? day)
        {
            if (day == null) return among.GetValueOrDefault(id);
            foreach (OutsideEvent each in among.Values)
                if (each.series == id && each.original == day) return each;
            return null;
        }

        public bool CanEdit(PlannerTicket ticket) => isWritable && shown.TryGetValue(ticket, out Shown at) && !at.from.isLocked;

        public bool IsRepeating(PlannerTicket ticket) => shown.TryGetValue(ticket, out Shown at) && at.from.repeat != null;

        // Whether every day of a repeating event can take a time: only one on the day it was on.
        public bool FitsEveryDay(PlannerTicket ticket, in TimeRange time)
        {
            if (!shown.TryGetValue(ticket, out Shown at) || time.allDay != at.from.allDay) return false;
            return WallOf(at.from, Kept(time.start, time.allDay)).Date == WallOf(at.from, at.start).Date;
        }

        // The edit that gives a ticket's event another name and time; null when that changes nothing.
        internal OutsideEdit? Change(PlannerTicket ticket, string name, in TimeRange was, in TimeRange time, bool isEveryDay)
        {
            if (!shown.TryGetValue(ticket, out Shown at)) return null;

            OutsideEvent from = at.from;
            OutsideFields before = new OutsideFields(from.name, at.start, at.start + (from.end - from.start), from.allDay);
            OutsideFields after = before with { name = name, allDay = time.allDay };
            if (time.start != was.start || time.allDay != was.allDay) after = after with { start = Kept(time.start, time.allDay) };
            if (time.end != was.end || time.allDay != was.allDay) after = after with { end = Kept(time.end, time.allDay) };
            if (after == before) return null;
            if (from.series != null) return new OutsideEdit(OutsideEditKind.Change, from.series, from.original, in before, in after);
            if (from.repeat == null) return new OutsideEdit(OutsideEditKind.Change, from.id, null, in before, in after);
            if (!isEveryDay) return new OutsideEdit(OutsideEditKind.Change, from.id, at.start, in before, in after);

            DateTime start = from.allDay ? from.start : RepeatSet.ToUtc(WallOf(from, from.start).Date + WallOf(from, after.start).TimeOfDay, from.zone);
            return new OutsideEdit(OutsideEditKind.Change, from.id, null, new OutsideFields(from),
                new OutsideFields(name, start, start + (after.end - after.start), from.allDay));
        }

        // The edit that takes a ticket's event out; null when it shows none.
        internal OutsideEdit? Delete(PlannerTicket ticket, bool isEveryDay)
        {
            if (!shown.TryGetValue(ticket, out Shown at)) return null;

            OutsideEvent from = at.from;
            OutsideFields fields = new OutsideFields(from);
            if (from.series != null) return new OutsideEdit(OutsideEditKind.Delete, from.series, from.original, in fields, in fields);
            return new OutsideEdit(OutsideEditKind.Delete, from.id, from.repeat != null && !isEveryDay ? at.start : null, in fields, in fields);
        }

        internal static OutsideEdit Add(string name, in TimeRange time)
        {
            OutsideFields fields = new OutsideFields(name, Kept(time.start, time.allDay), Kept(time.end, time.allDay), time.allDay);
            return new OutsideEdit(OutsideEditKind.Add, Guid.NewGuid().ToString("N"), null, in fields, in fields);
        }

        // Whether what an edit was made on is still there and as it was.
        internal bool Fits(OutsideEdit edit)
        {
            OutsideEvent? at = Find(laid, edit.id, edit.day);
            if (edit.kind == OutsideEditKind.Add) return at == null;
            if (at == null && edit.day is DateTime day) at = laid.GetValueOrDefault(edit.id)?.DayOf(day);
            return at != null && !at.isHidden && edit.Fits(at);
        }

        // Makes an edit to events that are not the source's own.
        private static void Lay(Dictionary<string, OutsideEvent> over, OutsideEdit edit)
        {
            if (edit.kind == OutsideEditKind.Add)
            {
                OutsideFields made = edit.after;
                over.TryAdd(edit.id, new OutsideEvent { id = edit.id, name = made.name, start = made.start, end = made.end, allDay = made.allDay });
                return;
            }
            if (edit.kind == OutsideEditKind.Delete && edit.day == null)
            {
                Remove(over, edit.id);
                return;
            }

            OutsideEvent? changed = Find(over, edit.id, edit.day)?.Clone();
            if (changed == null && edit.day is DateTime day) changed = over.GetValueOrDefault(edit.id)?.DayOf(day);
            if (changed == null) return;

            if (edit.kind == OutsideEditKind.Delete) changed.isHidden = true;
            else edit.Put(changed);
            over[changed.id] = changed;
        }

        // A local time as events keep them: UTC, or the midnight itself.
        private static DateTime Kept(DateTime local, bool allDay) => allDay ? local : RepeatSet.ToUtc(local, TimeZoneInfo.Local);

        // A start on the clocks of the event's zone.
        private static DateTime WallOf(OutsideEvent of, DateTime start) =>
            of.allDay ? start : DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(start, of.zone), DateTimeKind.Unspecified);
        #endregion

        // Puts what happens from one local day up to another in the planner.
        internal void Build(DateOnly from, DateOnly to)
        {
            DateTime first = from.ToDateTime(TimeOnly.MinValue);
            DateTime last = to.ToDateTime(TimeOnly.MinValue);
            (before, tickets) = (tickets, before);
            tickets.Clear();
            shown.Clear();
            document.tickets.Clear();

            laid = waiting.Count > 0 ? new Dictionary<string, OutsideEvent>(events) : events;
            for (int i = 0; i < waiting.Count; i++) Lay(laid, waiting[i]);

            replaced.Clear();
            foreach (OutsideEvent each in laid.Values)
                if (each.series != null) replaced.Add((each.series, each.original));

            foreach (OutsideEvent each in laid.Values)
            {
                if (each.isHidden) continue;
                if (each.repeat == null)
                {
                    Place(each.series != null ? (each.series, each.original) : (each.id, default), each, each.start, each.end, first, last);
                    continue;
                }

                // a day more on both sides, for the zone's distance from here
                TimeSpan length = each.end - each.start;
                each.repeat.Expand(WallOf(each, each.start), first - length - TimeSpan.FromDays(1), last.AddDays(1), starts);
                for (int i = 0; i < starts.Count; i++)
                {
                    DateTime start = each.allDay ? starts[i] : RepeatSet.ToUtc(starts[i], each.zone);
                    if (!replaced.Contains((each.id, start))) Place((each.id, start), each, start, start + length, first, last);
                }
            }
            before.Clear();
        }

        private void Place((string, DateTime) at, OutsideEvent from, DateTime start, DateTime end, DateTime first, DateTime last)
        {
            Shown what = new Shown(from, start);
            if (!from.allDay)
            {
                start = DateTime.SpecifyKind(start.ToLocalTime(), DateTimeKind.Unspecified);
                end = DateTime.SpecifyKind(end.ToLocalTime(), DateTimeKind.Unspecified);
            }
            if (start >= last || end < first || end == first && start < first) return;

            if (!before.TryGetValue(at, out PlannerTicket? ticket)) ticket = new PlannerTicket { categoryId = document.categories[0].id };
            ticket.name = from.name;
            ticket.description = from.description;
            ticket.time = new TimeRange(start, end, from.allDay, null);
            tickets[at] = ticket;
            shown[ticket] = what;
            document.tickets.Add(ticket);
        }
    }
}
