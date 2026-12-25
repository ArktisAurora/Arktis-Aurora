using ArctisAurora.Core.UI.Containers;
using System.Globalization;

namespace ArctisAurora.Core.UI.Planner
{
    // A task's deadline as a word or a date, and whether it is late or today.
    public readonly struct DeadlineChip : IListItem
    {
        public readonly string text;
        public readonly bool isLate;
        public readonly bool isToday;

        public object Key => nameof(DeadlineChip);

        private DeadlineChip(string text, bool isLate, bool isToday)
        {
            this.text = text;
            this.isLate = isLate;
            this.isToday = isToday;
        }

        // A ticket's name, with how late it is after it when its deadline has passed.
        public static string NameOf(PlannerTicket ticket, string text, DateTime now) =>
            ticket.IsLate(now) ? $"{text} \u00B7 {Of(ticket.time, now).text}" : text;

        // The chip of a time's end; only for a time that has one.
        public static DeadlineChip Of(TimeRange time, DateTime now)
        {
            DateTime day = time.lastDay;
            int away = (day - now.Date).Days;
            if (time.end <= now) return new DeadlineChip(away == 0 ? "Late" : away == -1 ? "1 day late" : $"{-away} days late", true, false);
            if (away == 0) return new DeadlineChip("Today", false, true);
            if (away == 1) return new DeadlineChip("Tomorrow", false, false);

            string weekday = day.ToString("ddd", CultureInfo.InvariantCulture);
            return new DeadlineChip(away < 7 ? weekday : $"{weekday} {DateFormats.DayMonth(day, day.Year != now.Year)}", false, false);
        }
    }
}
