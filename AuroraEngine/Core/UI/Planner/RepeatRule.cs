using System.Globalization;

namespace ArctisAurora.Core.UI.Planner
{
    // One iCalendar RRULE: which days after its start an event comes back on. Times are wall-clock in the event's zone.
    public sealed class RepeatRule
    {
        private enum Every : byte { Day, Week, Month, Year }

        private readonly record struct WeekdayPick(int ordinal, DayOfWeek day);

        // keeps the period after the last one asked for inside the calendar
        private const int maxInterval = 1000;

        private Every every;
        private int interval = 1;
        private int count;
        private int months;
        private int[] monthDays = Array.Empty<int>();
        private int[] positions = Array.Empty<int>();
        private WeekdayPick[] weekdays = Array.Empty<WeekdayPick>();
        private DayOfWeek weekStart = DayOfWeek.Monday;

        // the last moment it may start at: UTC when it was written so, else wall-clock
        private DateTime? until;

        private RepeatRule() { }

        #region ---- reading ----
        // Reads what follows "RRULE:"; false for a rule this does not know how to follow.
        public static bool TryParse(string text, out RepeatRule? rule)
        {
            rule = null;
            RepeatRule read = new RepeatRule();
            bool hasEvery = false;
            string[] parts = text.Split(';', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                int at = parts[i].IndexOf('=');
                if (at < 0) return false;

                string value = parts[i][(at + 1)..];
                switch (parts[i][..at].ToUpperInvariant())
                {
                    case "FREQ":
                        if (!read.ReadEvery(value)) return false;
                        hasEvery = true;
                        break;
                    case "INTERVAL":
                        if (!int.TryParse(value, out read.interval) || read.interval < 1 || read.interval > maxInterval) return false;
                        break;
                    case "COUNT":
                        if (!int.TryParse(value, out read.count) || read.count < 1) return false;
                        break;
                    case "UNTIL":
                        if (!TryMoment(value, out DateTime until, out bool isDay)) return false;
                        read.until = isDay ? until.AddDays(1).AddTicks(-1) : until;
                        break;
                    case "BYMONTH":
                        if (!TryNumbers(value, 1, 12, false, out int[] picked)) return false;
                        for (int m = 0; m < picked.Length; m++) read.months |= 1 << picked[m];
                        break;
                    case "BYMONTHDAY":
                        if (!TryNumbers(value, 1, 31, true, out read.monthDays)) return false;
                        break;
                    case "BYSETPOS":
                        if (!TryNumbers(value, 1, 366, true, out read.positions)) return false;
                        break;
                    case "BYDAY":
                        if (!read.ReadWeekdays(value)) return false;
                        break;
                    case "WKST":
                        if (!TryWeekday(value, out read.weekStart)) return false;
                        break;
                    default:
                        return false;
                }
            }
            if (!hasEvery) return false;

            rule = read;
            return true;
        }

        private bool ReadEvery(string value)
        {
            switch (value.ToUpperInvariant())
            {
                case "DAILY": every = Every.Day; return true;
                case "WEEKLY": every = Every.Week; return true;
                case "MONTHLY": every = Every.Month; return true;
                case "YEARLY": every = Every.Year; return true;
                default: return false;
            }
        }

        private bool ReadWeekdays(string value)
        {
            string[] names = value.Split(',');
            weekdays = new WeekdayPick[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                int ordinal = 0;
                if (name.Length < 2 || !TryWeekday(name[^2..], out DayOfWeek day)) return false;
                if (name.Length > 2 && (!int.TryParse(name[..^2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ordinal) || ordinal == 0)) return false;
                weekdays[i] = new WeekdayPick(ordinal, day);
            }
            return true;
        }

        private static bool TryWeekday(string name, out DayOfWeek day)
        {
            int at = "SUMOTUWETHFRSA".IndexOf(name.ToUpperInvariant(), StringComparison.Ordinal);
            day = (DayOfWeek)(at / 2);
            return name.Length == 2 && at >= 0 && at % 2 == 0;
        }

        private static bool TryNumbers(string value, int least, int most, bool canCountBack, out int[] numbers)
        {
            string[] parts = value.Split(',');
            numbers = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out numbers[i])) return false;
                int size = canCountBack ? Math.Abs(numbers[i]) : numbers[i];
                if (size < least || size > most) return false;
            }
            return true;
        }

        // 20261224, 20261224T100000 or 20261224T080000Z, which comes out as UTC.
        internal static bool TryMoment(string text, out DateTime moment, out bool isDay)
        {
            isDay = text.Length == 8;
            if (isDay) return DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out moment);

            bool isUtc = text.EndsWith('Z');
            if (!DateTime.TryParseExact(isUtc ? text[..^1] : text, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out moment)) return false;
            if (isUtc) moment = DateTime.SpecifyKind(moment, DateTimeKind.Utc);
            return true;
        }
        #endregion

        #region ---- days ----
        // Adds the starts from one moment up to another, in order. The first start always counts as one.
        public void Expand(DateTime start, TimeZoneInfo zone, DateTime from, DateTime to, List<DateTime> into)
        {
            DateTime last = until is not DateTime end ? DateTime.MaxValue : end.Kind == DateTimeKind.Utc ? TimeZoneInfo.ConvertTimeFromUtc(end, zone) : end;
            if (start >= to) return;
            if (start >= from) into.Add(start);

            DateOnly first = DateOnly.FromDateTime(start);
            TimeOnly time = TimeOnly.FromDateTime(start);
            int found = 1;
            for (int period = count > 0 ? 0 : PeriodsBefore(first, DateOnly.FromDateTime(from)); ; period++)
            {
                (DateOnly day, int length) = Period(first, period);
                if (day.ToDateTime(TimeOnly.MinValue) >= to || day.ToDateTime(TimeOnly.MinValue) > last) return;

                int fitting = 0;
                if (positions.Length > 0)
                    for (int i = 0; i < length; i++)
                        if (Fits(day.AddDays(i), first)) fitting++;

                int position = 0;
                for (int i = 0; i < length; i++)
                {
                    DateOnly at = day.AddDays(i);
                    if (!Fits(at, first)) continue;

                    position++;
                    if (at <= first || positions.Length > 0 && !IsPicked(position, fitting)) continue;
                    DateTime moment = at.ToDateTime(time);
                    if (moment >= to || moment > last || count > 0 && ++found > count) return;
                    if (moment >= from) into.Add(moment);
                }
            }
        }

        // The whole periods that can be passed over because they end before a day.
        private int PeriodsBefore(DateOnly first, DateOnly from)
        {
            if (from <= first) return 0;

            int days = from.DayNumber - first.DayNumber;
            int months = (from.Year - first.Year) * 12 + from.Month - first.Month;
            int periods = every switch
            {
                Every.Day => days,
                Every.Week => days / 7,
                Every.Month => months,
                _ => from.Year - first.Year
            };
            return Math.Max(0, periods / interval - 1);
        }

        private (DateOnly, int) Period(DateOnly first, int period)
        {
            int steps = period * interval;
            switch (every)
            {
                case Every.Day:
                    return (first.AddDays(steps), 1);
                case Every.Week:
                    return (first.AddDays(7 * steps - ((int)first.DayOfWeek - (int)weekStart + 7) % 7), 7);
                case Every.Month:
                    DateOnly month = new DateOnly(first.Year, first.Month, 1).AddMonths(steps);
                    return (month, DateTime.DaysInMonth(month.Year, month.Month));
                default:
                    DateOnly year = new DateOnly(first.Year + steps, 1, 1);
                    return (year, DateTime.IsLeapYear(year.Year) ? 366 : 365);
            }
        }

        private bool Fits(DateOnly day, DateOnly first)
        {
            if (months != 0 && (months & 1 << day.Month) == 0) return false;
            if (monthDays.Length > 0 && !IsMonthDay(day)) return false;
            if (weekdays.Length > 0) return IsWeekday(day);
            if (monthDays.Length > 0) return true;

            return every switch
            {
                Every.Day => true,
                Every.Week => day.DayOfWeek == first.DayOfWeek,
                Every.Month => day.Day == first.Day,
                _ => day.Day == first.Day && (months != 0 || day.Month == first.Month)
            };
        }

        private bool IsMonthDay(DateOnly day)
        {
            int back = day.Day - DateTime.DaysInMonth(day.Year, day.Month) - 1;
            for (int i = 0; i < monthDays.Length; i++)
                if (monthDays[i] == day.Day || monthDays[i] == back) return true;
            return false;
        }

        // Whether it is a picked weekday, such as the second Tuesday or the last Friday of its month or year.
        private bool IsWeekday(DateOnly day)
        {
            bool isInYear = every == Every.Year && months == 0;
            int at = isInYear ? day.DayOfYear : day.Day;
            int length = isInYear ? DateTime.IsLeapYear(day.Year) ? 366 : 365 : DateTime.DaysInMonth(day.Year, day.Month);
            for (int i = 0; i < weekdays.Length; i++)
            {
                WeekdayPick pick = weekdays[i];
                if (pick.day != day.DayOfWeek) continue;
                if (pick.ordinal == 0 || pick.ordinal == (at - 1) / 7 + 1 || pick.ordinal == -((length - at) / 7 + 1)) return true;
            }
            return false;
        }

        private bool IsPicked(int position, int fitting)
        {
            for (int i = 0; i < positions.Length; i++)
                if (positions[i] == position || positions[i] == position - fitting - 1) return true;
            return false;
        }
        #endregion
    }

    // How an event repeats: its rules, the starts added to them and the starts taken out.
    public sealed class RepeatSet
    {
        private readonly List<RepeatRule> rules = new List<RepeatRule>(1);
        private readonly List<DateTime> added = new List<DateTime>();
        private readonly List<DateTime> removed = new List<DateTime>();
        private readonly TimeZoneInfo zone;

        // Whether every line was understood.
        public bool isWhole { get; private set; } = true;

        // the lines it was made from
        public readonly string[] lines;

        // Lines as iCalendar writes them: RRULE, RDATE and EXDATE.
        public RepeatSet(ReadOnlySpan<string> lines, TimeZoneInfo zone)
        {
            this.lines = lines.ToArray();
            this.zone = zone;
            for (int i = 0; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                string head = colon < 0 ? "" : lines[i][..colon].ToUpperInvariant();
                string value = lines[i][(colon + 1)..];
                if (head == "RRULE" && RepeatRule.TryParse(value, out RepeatRule? rule)) rules.Add(rule!);
                else if (head.StartsWith("RDATE", StringComparison.Ordinal)) isWhole &= ReadMoments(lines[i][..colon], value, added);
                else if (head.StartsWith("EXDATE", StringComparison.Ordinal)) isWhole &= ReadMoments(lines[i][..colon], value, removed);
                else isWhole = false;
            }
        }

        private bool ReadMoments(string head, string value, List<DateTime> into)
        {
            TimeZoneInfo from = zone;
            int at = head.IndexOf("TZID=", StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && !TimeZoneInfo.TryFindSystemTimeZoneById(head[(at + 5)..].Split(';')[0], out from!)) return false;

            string[] moments = value.Split(',');
            for (int i = 0; i < moments.Length; i++)
            {
                if (!RepeatRule.TryMoment(moments[i], out DateTime moment, out bool isDay)) return false;
                if (moment.Kind == DateTimeKind.Utc) moment = TimeZoneInfo.ConvertTimeFromUtc(moment, zone);
                else if (!isDay && at >= 0) moment = TimeZoneInfo.ConvertTimeFromUtc(ToUtc(moment, from), zone);
                into.Add(DateTime.SpecifyKind(moment, DateTimeKind.Unspecified));
            }
            return true;
        }

        // Fills in the starts from one moment up to another, wall-clock in the event's zone, each once.
        public void Expand(DateTime start, DateTime from, DateTime to, List<DateTime> into)
        {
            into.Clear();
            for (int i = 0; i < rules.Count; i++) rules[i].Expand(start, zone, from, to, into);
            if (rules.Count == 0 && start >= from && start < to) into.Add(start);
            for (int i = 0; i < added.Count; i++)
                if (added[i] >= from && added[i] < to) into.Add(added[i]);

            if (rules.Count > 1 || added.Count > 0) into.Sort();
            int kept = 0;
            for (int i = 0; i < into.Count; i++)
                if ((kept == 0 || into[kept - 1] != into[i]) && !removed.Contains(into[i])) into[kept++] = into[i];
            into.RemoveRange(kept, into.Count - kept);
        }

        // A time the clocks skip counts as if they had not changed yet; one they show twice is the first.
        public static DateTime ToUtc(DateTime wall, TimeZoneInfo zone)
        {
            TimeSpan offset = zone.GetUtcOffset(wall);
            if (zone.IsInvalidTime(wall)) offset = zone.GetUtcOffset(wall.AddHours(-2));
            else if (zone.IsAmbiguousTime(wall))
            {
                TimeSpan[] offsets = zone.GetAmbiguousTimeOffsets(wall);
                for (int i = 0; i < offsets.Length; i++)
                    if (offsets[i] > offset) offset = offsets[i];
            }
            return DateTime.SpecifyKind(wall - offset, DateTimeKind.Utc);
        }
    }
}
