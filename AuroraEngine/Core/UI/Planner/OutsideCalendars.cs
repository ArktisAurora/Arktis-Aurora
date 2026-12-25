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
    }

    // One calendar of a source: its events, and a read-only planner holding those near the days looked at.
    public sealed class OutsideCalendar
    {
        public readonly string key;
        public string name = "";
        public bool isTickedByDefault;
        public bool isTicked => SettingsRegistry.Get<OutsideTicks>().IsTicked(key, isTickedByDefault);

        public readonly Dictionary<string, OutsideEvent> events = new Dictionary<string, OutsideEvent>();
        public PlannerDocument document { get; } = PlannerDocument.Blank(null);

        // the tickets by event, or by repeating event and start, kept from one build to the next
        private Dictionary<(string, DateTime), PlannerTicket> tickets = new Dictionary<(string, DateTime), PlannerTicket>();
        private Dictionary<(string, DateTime), PlannerTicket> before = new Dictionary<(string, DateTime), PlannerTicket>();
        private readonly HashSet<(string, DateTime)> replaced = new HashSet<(string, DateTime)>();
        private readonly List<DateTime> starts = new List<DateTime>();

        public OutsideCalendar(string key) => this.key = key;

        public string colorHex
        {
            get => document.categories[0].colorHex;
            set => document.categories[0].colorHex = value;
        }

        // Takes an event out, and the changed days of a repeating one with it.
        public void Remove(string id)
        {
            if (!events.Remove(id)) return;
            foreach (KeyValuePair<string, OutsideEvent> pair in events)
                if (pair.Value.series == id) events.Remove(pair.Key);
        }

        // Puts what happens from one local day up to another in the planner.
        internal void Build(DateOnly from, DateOnly to)
        {
            DateTime first = from.ToDateTime(TimeOnly.MinValue);
            DateTime last = to.ToDateTime(TimeOnly.MinValue);
            (before, tickets) = (tickets, before);
            tickets.Clear();
            document.tickets.Clear();

            replaced.Clear();
            foreach (OutsideEvent each in events.Values)
                if (each.series != null) replaced.Add((each.series, each.original));

            foreach (OutsideEvent each in events.Values)
            {
                if (each.isHidden) continue;
                if (each.repeat == null)
                {
                    Place(each.series != null ? (each.series, each.original) : (each.id, default), each, each.start, each.end, first, last);
                    continue;
                }

                // a day more on both sides, for the zone's distance from here
                TimeSpan length = each.end - each.start;
                DateTime wall = each.allDay ? each.start : DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(each.start, each.zone), DateTimeKind.Unspecified);
                each.repeat.Expand(wall, first - length - TimeSpan.FromDays(1), last.AddDays(1), starts);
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
            document.tickets.Add(ticket);
        }
    }
}
