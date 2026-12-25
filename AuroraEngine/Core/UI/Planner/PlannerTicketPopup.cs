using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.Core.Users;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace ArctisAurora.Core.UI.Planner
{
    // A ticket's fields in a popup; Enter in any box applies them as one step, Esc or an outside click drops them.
    internal sealed class PlannerTicketPopup
    {
        private const string popup = "planner-ticket";

        private const string dayFormat = "yyyy-MM-dd";
        private const string timeFormat = "yyyy-MM-dd HH:mm";

        private readonly ITicketHost editor;
        private readonly Control from;
        private readonly PlannerTicket? ticket;
        private readonly PlannerTicket draft;
        private readonly Guid filedUnder;
        private readonly Control content;
        private readonly TextBoxControl name;
        private readonly RegexTextControl description;
        private readonly TextBoxControl start;
        private readonly TextBoxControl end;
        private readonly TextBoxControl assignees;
        private readonly TextBoxControl before;
        private readonly TextBoxControl after;
        private bool done;

        private const string noTicket = "(none)";

        private PlannerTicketPopup(ITicketHost editor, Control from, PlannerTicket? ticket, TimeRange? time, PlannerCategory? category)
        {
            this.editor = editor;
            this.from = from;
            this.ticket = ticket;
            draft = ticket?.Clone() ?? NewTicket(editor, time, category);
            filedUnder = draft.categoryId;

            content = Control.ParseXML(popup);
            name = (TextBoxControl)content.FindByName("Name");
            description = (RegexTextControl)content.FindByName("Description");
            start = (TextBoxControl)content.FindByName("Start");
            end = (TextBoxControl)content.FindByName("End");
            assignees = (TextBoxControl)content.FindByName("Assignees");
            before = (TextBoxControl)content.FindByName("Before");
            after = (TextBoxControl)content.FindByName("After");
            if (!editor.isNote && !editor.isOutside) return;

            for (int i = 0; i < plannerRows.Length; i++) content.FindByName(plannerRows[i]).Hide();
            if (editor.isOutside) content.FindByName("CategoryRow").Hide();
            else ((LabelControl)content.FindByName("CategoryLabel")).text = "Group";
        }

        // the rows a list note's task and an outside event have no use for
        private static readonly string[] plannerRows = { "DescriptionRow", "AssigneesRow", "BeforeRow", "AfterRow", "FollowsRow", "ColourRow", "CreatorRow" };

        // Opens on a ticket, or on a new one over time when ticket is null.
        public static void Open(ITicketHost editor, Control from, Vector2 point, PlannerTicket? ticket, TimeRange? time = null, PlannerCategory? category = null)
        {
            if (editor.isWritable) new PlannerTicketPopup(editor, from, ticket, time, category).Show(point);
        }

        // Created now by the current user, last in the given category, else the selected ticket's. Without a time given
        // it is today, all day; a note's task has none.
        private static PlannerTicket NewTicket(ITicketHost editor, TimeRange? time, PlannerCategory? filed)
        {
            PlannerDocument document = editor.document;
            PlannerCategory category = filed ?? (editor.selected != null ? document.CategoryOf(editor.selected) : document.categories[0]);
            DateTime now = editor.Now;
            DateOnly today = DateOnly.FromDateTime(now);
            return new PlannerTicket
            {
                name = editor.isNote ? "New task" : editor.isOutside ? TaskList.newEvent : "New ticket",
                categoryId = category.id,
                time = time ?? (editor.isNote ? default : TimeRange.Days(today, today)),
                creator = User.current,
                created = now,
                order = document.NextOrder(category)
            };
        }

        private void Show(Vector2 point)
        {
            Box(name, draft.name);

            description.text = draft.description;
            description.onCommit = _ => Finish();
            description.onCancel = Cancel;

            List<PlannerCategory> categories = editor.document.categories;
            string[] categoryNames = new string[categories.Count];
            for (int i = 0; i < categoryNames.Length; i++)
                categoryNames[i] = categories[i].name;
            DropdownControl category = (DropdownControl)content.FindByName("Category");
            category.options = categoryNames;
            category.selected = editor.document.CategoryOf(draft).name;
            category.onPicked = picked => draft.categoryId = categories[Array.IndexOf(categoryNames, picked)].id;
            Box(start, Format(draft.time, false));
            Box(end, Format(draft.time, true));
            string[] people = new string[draft.assignees.Count];
            for (int i = 0; i < people.Length; i++)
                people[i] = draft.assignees[i].name;
            Box(assignees, string.Join(", ", people));
            Box(before, FormatAttachments(draft, true));
            Box(after, FormatAttachments(draft, false));

            PlannerDocument document = editor.document;
            PlannerTicket self = ticket ?? draft;
            List<PlannerTicket> tickets = document.tickets;
            List<PlannerTicket> leaders = new List<PlannerTicket>(tickets.Count);
            for (int i = 0; i < tickets.Count; i++)
                if (!ReferenceEquals(tickets[i], self) && !document.Upstream(self, tickets[i])) leaders.Add(tickets[i]);
            string[] leaderNames = new string[leaders.Count + 1];
            leaderNames[0] = noTicket;
            for (int i = 1; i < leaderNames.Length; i++)
                leaderNames[i] = leaders[i - 1].name;
            DropdownControl follows = (DropdownControl)content.FindByName("Follows");
            follows.options = leaderNames;
            follows.selected = draft.follows is Guid id && document.Find(id) is PlannerTicket leader ? leader.name : noTicket;
            follows.onPicked = picked => draft.follows = picked == noTicket ? null : leaders[Array.IndexOf(leaderNames, picked) - 1].id;

            ColorPickerControl picker = (ColorPickerControl)content.FindByName("Colour");
            picker.hex = editor.document.ColorOf(draft);
            picker.onPicked = hex => draft.colorHex = hex;

            ((LabelControl)content.FindByName("Creator")).text = draft.creator?.name ?? "unknown";

            content.FindByName("Apply").RegisterOnPress(e =>
            {
                if (e.button != PointerEvent.leftButton) return false;
                Finish();
                return true;
            });
            ContextMenus.Open(new List<ContextMenuEntry> { new ContextMenuContent(content) }, from, point, onClosed: Cancel);

            UIEngine.SetActiveControl(name);
            name.Focus();
        }

        private void Box(TextBoxControl box, string text)
        {
            box.text = text;
            box.onCommit = _ => Finish();
            box.onCancel = Cancel;
        }

        private void Finish()
        {
            if (done) return;
            Close();

            if (draft.categoryId != filedUnder) draft.order = editor.document.NextOrder(editor.document.CategoryOf(draft));
            draft.name = name.text.Trim();
            draft.description = description.text.Trim();
            draft.time = Parse(start.text, end.text, draft.time);
            draft.assignees.Clear();
            foreach (string assignee in assignees.text.Split(','))
                if (assignee.Trim() is { Length: > 0 } trimmed) draft.assignees.Add(User.Named(trimmed));
            draft.attachments.Clear();
            draft.attachments.AddRange(ParseAttachments(before.text, true));
            draft.attachments.AddRange(ParseAttachments(after.text, false));
            editor.Apply(ticket, draft);
        }

        // "Travel 30m, Prep 1h" for one side.
        internal static string FormatAttachments(PlannerTicket ticket, bool side) =>
            string.Join(", ", ticket.attachments.Where(a => a.before == side).Select(a => $"{a.kind} {Length(a.duration)}"));

        private static string Length(TimeSpan duration)
        {
            int hoursIn = (int)duration.TotalHours;
            int minutes = duration.Minutes;
            return hoursIn == 0 ? $"{minutes}m" : minutes == 0 ? $"{hoursIn}h" : $"{hoursIn}h{minutes}m";
        }

        // Comma-separated "Kind length": a bare number is minutes, no length takes the kind's; an unknown kind is dropped.
        internal static List<PlannerAttachment> ParseAttachments(string text, bool side)
        {
            List<PlannerAttachment> parsed = new List<PlannerAttachment>();
            foreach (string entry in text.Split(','))
            {
                Match match = Regex.Match(entry.Trim(), @"^(?<kind>[^\d]+?)\s*(?<length>\d[\d\shm]*)?$", RegexOptions.IgnoreCase);
                if (!match.Success || PlannerAttachmentKinds.Find(match.Groups["kind"].Value.Trim()) is not PlannerAttachmentKind kind) continue;

                TimeSpan duration = TimeSpan.Zero;
                foreach (Match part in Regex.Matches(match.Groups["length"].Value, @"(\d+)\s*([hm]?)", RegexOptions.IgnoreCase))
                {
                    int amount = int.Parse(part.Groups[1].Value, CultureInfo.InvariantCulture);
                    duration += part.Groups[2].Value.Equals("h", StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromHours(amount) : TimeSpan.FromMinutes(amount);
                }
                if (duration <= TimeSpan.Zero) duration = TimeSpan.FromMinutes(kind.minutes);
                parsed.Add(new PlannerAttachment(kind.name, side, duration));
            }
            return parsed;
        }

        private void Cancel()
        {
            if (done) return;
            Close();
        }

        private void Close()
        {
            done = true;
            ContextMenus.Close();
            UIEngine.SetActiveControl(from);
        }

        // An all-day end shows its last day, not the midnight after it; a time the ticket does not have shows nothing.
        internal static string Format(TimeRange time, bool isEnd)
        {
            if (time.shape == TimeShape.None || time.shape == TimeShape.Deadline && !isEnd) return "";
            DateTime at = isEnd ? time.allDay ? time.end.AddDays(-1) : time.end : time.start;
            return at.ToString(time.allDay ? dayFormat : timeFormat, CultureInfo.InvariantCulture);
        }

        // Two dates make an all-day range, a time in either makes a timed one, an end alone a deadline and nothing no
        // time; a start alone lasts a day or an hour. An unreadable box keeps what it had.
        internal static TimeRange Parse(string startText, string endText, TimeRange was)
        {
            bool startRead = TryRead(startText, out DateTime first, out bool startDay);
            bool endRead = TryRead(endText, out DateTime last, out bool endDay);
            if (!startRead && startText.Trim().Length > 0 && was.shape == TimeShape.Range) { first = was.start; startDay = was.allDay; startRead = true; }
            if (!endRead && endText.Trim().Length > 0 && was.shape != TimeShape.None) { last = was.allDay ? was.end.AddDays(-1) : was.end; endDay = was.allDay; endRead = true; }

            if (!startRead && !endRead) return new TimeRange(default, default, false, was.timeZone, TimeShape.None);
            if (!startRead) return TimeRange.Due(endDay ? last.AddDays(1) : last, endDay, was.timeZone);
            was = was with { shape = TimeShape.Range };
            if (!endRead) { last = first; endDay = startDay; }

            if (startDay && endDay)
            {
                DateTime stop = last.AddDays(1);
                return was with { start = first, end = stop > first ? stop : first.AddDays(1), allDay = true };
            }
            return was with { start = first, end = last > first ? last : first.AddHours(1), allDay = false };
        }

        private static bool TryRead(string text, out DateTime time, out bool day)
        {
            day = DateTime.TryParseExact(text.Trim(), dayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
            return day || DateTime.TryParseExact(text.Trim(), timeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
        }
    }
}
