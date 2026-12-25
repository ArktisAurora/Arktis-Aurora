using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI.Planner;
using System.Globalization;
using System.Text;

namespace ArctisAurora.Tests
{
    // How repeating events come back, against the worked examples of RFC 5545 section 3.8.5.3.
    internal static class RepeatRuleTests
    {
        private static readonly TimeZoneInfo newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        private static readonly DateTime never = new DateTime(2100, 1, 1);

        private static readonly (string start, string rule, string days)[] examples =
        {
            ("19970902", "FREQ=DAILY;COUNT=10", "970902 970903 970904 970905 970906 970907 970908 970909 970910 970911"),
            ("19970902", "FREQ=DAILY;INTERVAL=10;COUNT=5", "970902 970912 970922 971002 971012"),
            ("19970902", "FREQ=WEEKLY;UNTIL=19971007T000000Z;WKST=SU;BYDAY=TU,TH", "970902 970904 970909 970911 970916 970918 970923 970925 970930 971002"),
            ("19970902", "FREQ=WEEKLY;INTERVAL=2;COUNT=8;WKST=SU;BYDAY=TU,TH", "970902 970904 970916 970918 970930 971002 971014 971016"),
            ("19970805", "FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=TU,SU;WKST=MO", "970805 970810 970819 970824"),
            ("19970805", "FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=TU,SU;WKST=SU", "970805 970817 970819 970831"),
            ("19970905", "FREQ=MONTHLY;COUNT=10;BYDAY=1FR", "970905 971003 971107 971205 980102 980206 980306 980403 980501 980605"),
            ("19970907", "FREQ=MONTHLY;INTERVAL=2;COUNT=10;BYDAY=1SU,-1SU", "970907 970928 971102 971130 980104 980125 980301 980329 980503 980531"),
            ("19970922", "FREQ=MONTHLY;COUNT=6;BYDAY=-2MO", "970922 971020 971117 971222 980119 980216"),
            ("19970928", "FREQ=MONTHLY;COUNT=6;BYMONTHDAY=-3", "970928 971029 971128 971229 980129 980226"),
            ("19970930", "FREQ=MONTHLY;COUNT=10;BYMONTHDAY=1,-1", "970930 971001 971031 971101 971130 971201 971231 980101 980131 980201"),
            ("19970610", "FREQ=YEARLY;COUNT=10;BYMONTH=6,7", "970610 970710 980610 980710 990610 990710 000610 000710 010610 010710"),
            ("19970519", "FREQ=YEARLY;COUNT=3;BYDAY=20MO", "970519 980518 990517"),
            ("19970313", "FREQ=YEARLY;BYMONTH=3;BYDAY=TH;COUNT=11", "970313 970320 970327 980305 980312 980319 980326 990304 990311 990318 990325"),
            ("19980213", "FREQ=MONTHLY;COUNT=5;BYDAY=FR;BYMONTHDAY=13", "980213 980313 981113 990813 001013"),
            ("19961105", "FREQ=YEARLY;INTERVAL=4;COUNT=3;BYMONTH=11;BYDAY=TU;BYMONTHDAY=2,3,4,5,6,7,8", "961105 001107 041102"),
            ("19970904", "FREQ=MONTHLY;COUNT=3;BYDAY=TU,WE,TH;BYSETPOS=3", "970904 971007 971106"),
            ("19970929", "FREQ=MONTHLY;COUNT=7;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-2", "970929 971030 971127 971230 980129 980226 980330"),
            ("20070115", "FREQ=MONTHLY;BYMONTHDAY=15,30;COUNT=5", "070115 070130 070215 070315 070330"),
            ("20070131", "FREQ=MONTHLY;COUNT=4", "070131 070331 070531 070731"),
            ("20240229", "FREQ=YEARLY;COUNT=3", "240229 280229 320229"),
            ("20260105", "FREQ=DAILY;UNTIL=20260107", "260105 260106 260107")
        };

        [A_XSDActionDependency("RepeatRule.StandardExamples", "Test")]
        private static IEnumerator<int> StandardExamples(TestContext t)
        {
            for (int i = 0; i < examples.Length; i++)
            {
                (string start, string rule, string days) = examples[i];
                string got = Days(new RepeatSet(new[] { "RRULE:" + rule }, newYork), start, default, never);
                t.Check(got == days, $"{rule} from {start}: {got}");
            }
            yield break;
        }

        // A window years on is reached by passing over what lies before it, and holds the same days.
        [A_XSDActionDependency("RepeatRule.LaterWindow", "Test")]
        private static IEnumerator<int> LaterWindow(TestContext t)
        {
            string[] rules =
            {
                "FREQ=DAILY", "FREQ=DAILY;INTERVAL=7", "FREQ=WEEKLY;INTERVAL=3;BYDAY=MO,SA", "FREQ=WEEKLY;INTERVAL=2;BYDAY=SU;WKST=SU",
                "FREQ=MONTHLY;INTERVAL=5", "FREQ=MONTHLY;BYDAY=-1FR", "FREQ=YEARLY", "FREQ=YEARLY;INTERVAL=3;BYMONTH=1,12"
            };
            DateTime from = new DateTime(2026, 11, 1);
            DateTime to = new DateTime(2028, 2, 1);
            List<DateTime> whole = new List<DateTime>();
            List<DateTime> window = new List<DateTime>();
            for (int i = 0; i < rules.Length; i++)
            {
                RepeatSet set = new RepeatSet(new[] { "RRULE:" + rules[i] }, newYork);
                DateTime start = new DateTime(2011, 12, 14, 9, 0, 0);
                set.Expand(start, default, to, whole);
                whole.RemoveAll(at => at < from);
                set.Expand(start, from, to, window);
                bool isSame = whole.Count == window.Count && whole.Count > 0;
                for (int k = 0; isSame && k < whole.Count; k++) isSame = whole[k] == window[k];
                t.Check(isSame, $"{rules[i]}: {window.Count} days in the window, {whole.Count} counted from the start");
            }
            yield break;
        }

        [A_XSDActionDependency("RepeatRule.AddedAndRemoved", "Test")]
        private static IEnumerator<int> AddedAndRemoved(TestContext t)
        {
            RepeatSet set = new RepeatSet(new[]
            {
                "RRULE:FREQ=DAILY;COUNT=5",
                "EXDATE;TZID=America/New_York:19970903T090000,19970905T090000",
                "EXDATE:19970906T130000Z",
                "RDATE;TZID=Europe/London:19970920T140000",
                "RDATE;TZID=America/New_York:19970902T090000"
            }, newYork);
            string got = Days(set, "19970902", default, never);
            t.Check(set.isWhole && got == "970902 970904 970920", $"days are taken out and added in any zone, each once: {got}");

            set = new RepeatSet(new[] { "RRULE:FREQ=WEEKLY;COUNT=3", "EXDATE;VALUE=DATE:20260108" }, TimeZoneInfo.Utc);
            List<DateTime> days = new List<DateTime>();
            set.Expand(new DateTime(2026, 1, 1), default, never, days);
            t.Check(days.Count == 2 && days[1] == new DateTime(2026, 1, 15), "whole days are taken out by their date");
            yield break;
        }

        [A_XSDActionDependency("RepeatRule.ClockChange", "Test")]
        private static IEnumerator<int> ClockChange(TestContext t)
        {
            t.Check(RepeatSet.ToUtc(new DateTime(2026, 3, 7, 9, 0, 0), newYork) == new DateTime(2026, 3, 7, 14, 0, 0), "nine in winter");
            t.Check(RepeatSet.ToUtc(new DateTime(2026, 3, 9, 9, 0, 0), newYork) == new DateTime(2026, 3, 9, 13, 0, 0), "nine in summer is an hour earlier in UTC");
            t.Check(RepeatSet.ToUtc(new DateTime(2026, 3, 8, 2, 30, 0), newYork) == new DateTime(2026, 3, 8, 7, 30, 0), "a time the clocks skip counts from before the change");
            t.Check(RepeatSet.ToUtc(new DateTime(2026, 11, 1, 1, 30, 0), newYork) == new DateTime(2026, 11, 1, 5, 30, 0), "a time shown twice is the first");
            yield break;
        }

        [A_XSDActionDependency("RepeatRule.NotFollowed", "Test")]
        private static IEnumerator<int> NotFollowed(TestContext t)
        {
            string[] rules =
            {
                "FREQ=HOURLY", "FREQ=YEARLY;BYWEEKNO=20", "FREQ=YEARLY;BYYEARDAY=100", "COUNT=3", "FREQ=DAILY;INTERVAL=0",
                "FREQ=DAILY;INTERVAL=99999999", "FREQ=DAILY;COUNT=x", "FREQ=WEEKLY;BYDAY=XX", "FREQ=MONTHLY;BYMONTHDAY=32", "FREQ"
            };
            for (int i = 0; i < rules.Length; i++)
            {
                RepeatSet set = new RepeatSet(new[] { "RRULE:" + rules[i] }, newYork);
                t.Check(!set.isWhole && Days(set, "20260105", default, never) == "260105", $"'{rules[i]}' leaves the event on its first day");
            }

            RepeatSet none = new RepeatSet(new[] { "RRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30" }, newYork);
            t.Check(Days(none, "20260105", default, never) == "260105", "a day that never comes ends the search");
            yield break;
        }

        // Nine in the morning on each day it comes back, as yyMMdd.
        private static string Days(RepeatSet set, string start, DateTime from, DateTime to)
        {
            List<DateTime> days = new List<DateTime>();
            set.Expand(DateTime.ParseExact(start, "yyyyMMdd", CultureInfo.InvariantCulture).AddHours(9), from, to, days);
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < days.Count; i++) text.Append(i > 0 ? " " : "").Append(days[i].ToString("yyMMdd", CultureInfo.InvariantCulture));
            return text.ToString();
        }
    }
}
