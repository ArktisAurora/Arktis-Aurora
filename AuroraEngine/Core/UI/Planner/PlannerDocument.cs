using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.Users;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Planner
{
    // A planner file: categories and the tickets filed under them, shown as a Gantt chart or a board.
    public class PlannerDocument
    {
        public const string extension = ".planner.axml";
        public const string defaultColor = "#4C8BF5";

        public const float defaultNameWidth = 200f;

        public string? name;
        public float nameWidth = defaultNameWidth;
        public readonly List<PlannerCategory> categories = new List<PlannerCategory>();
        public readonly List<PlannerTicket> tickets = new List<PlannerTicket>();

        public ArchiveTime archiveTime = ArchiveTime.EndOfDay;

        // how it shows in the app calendar; a planner file holds Show, OnTop and Color of these, a note's tasks all
        public NoteListSettings list;

        // elements and attributes this version does not read, written back as they came
        public readonly List<XElement> extra = new List<XElement>();
        public readonly List<XAttribute> extraAttributes = new List<XAttribute>();
        public XElement? archiveRest;

        public readonly UndoStack undo = new UndoStack();
        public bool unsaved;

        // the key the file is encrypted under; null for a plain file
        public PasswordKey? encryption;

        // the file and the open views of this copy, kept by PlannerBook, and how many of the views are task lists
        internal string? path;
        internal int views;
        internal int lists;

        // whether only task lists have it open
        internal bool isAlone => lists > 0 && views == lists;

        // the file's length and write time as this copy last read or wrote it
        internal (long length, DateTime written) stamp;

        internal bool isChangedOnDisk => StampOf(path!) != stamp;

        internal static (long length, DateTime written) StampOf(string path)
        {
            FileInfo file = new FileInfo(path);
            return file.Exists ? (file.Length, file.LastWriteTimeUtc) : (-1, default);
        }

        // raised after an edit or its undo
        public event Action? changed;

        public void Changed() => changed?.Invoke();

        public static bool IsPlanner(string path) => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

        public static PlannerDocument Load(string path, PasswordKey? key = null) => PlannerXml.Load(path, key);

        public void Save(string path)
        {
            PlannerXml.Save(this, path);
            if (string.Equals(path, this.path, StringComparison.OrdinalIgnoreCase)) stamp = StampOf(path);
        }

        // Takes on another planner's content whole.
        public void ReplaceAll(PlannerDocument from)
        {
            TakeFrom(from);
            Changed();
        }

        // This planner's content in a planner of its own.
        public PlannerDocument Snapshot()
        {
            PlannerDocument copy = new PlannerDocument();
            copy.TakeFrom(this);
            return copy;
        }

        private void TakeFrom(PlannerDocument from)
        {
            name = from.name;
            nameWidth = from.nameWidth;
            archiveTime = from.archiveTime;
            list = from.list;
            archiveRest = from.archiveRest;
            categories.Clear();
            categories.AddRange(from.categories);
            tickets.Clear();
            tickets.AddRange(from.tickets);
            extra.Clear();
            extra.AddRange(from.extra);
            extraAttributes.Clear();
            extraAttributes.AddRange(from.extraAttributes);
        }

        // Moves the tickets done before today to the archive.
        public void Sweep(DateTime now)
        {
            bool isSwept = false;
            for (int i = 0; i < tickets.Count; i++)
            {
                PlannerTicket ticket = tickets[i];
                if (ticket.archived || ticket.done is not DateTime done || done.Date >= now.Date) continue;
                ticket.archived = true;
                isSwept = true;
            }
            if (!isSwept) return;

            unsaved = true;
            Changed();
        }

        // One category and no tickets.
        public static PlannerDocument Blank(string? name)
        {
            PlannerDocument document = new PlannerDocument { name = name };
            document.categories.Add(new PlannerCategory { name = "General", colorHex = defaultColor });
            return document;
        }

        // A ticket's category; one whose category is gone falls back to the first.
        public PlannerCategory CategoryOf(PlannerTicket ticket) =>
            categories.Find(category => category.id == ticket.categoryId) ?? categories[0];

        public string ColorOf(PlannerTicket ticket) => ticket.colorHex ?? CategoryOf(ticket).colorHex;

        // A category's tickets in board order.
        public IEnumerable<PlannerTicket> TicketsIn(PlannerCategory category) =>
            tickets.Where(ticket => ReferenceEquals(CategoryOf(ticket), category))
                .OrderBy(ticket => ticket.order).ThenBy(ticket => ticket.time.start);

        // A category's tickets that are not done, in board order; no sub-tasks.
        public List<PlannerTicket> OpenIn(PlannerCategory category)
        {
            List<PlannerTicket> open = new List<PlannerTicket>(tickets.Count);
            foreach (PlannerTicket ticket in TicketsIn(category))
                if (!ticket.isDone && ticket.level == 0) open.Add(ticket);
            return open;
        }

        // The done tickets in the archive, or those not in it yet, the latest done first; no sub-tasks.
        public List<PlannerTicket> DoneTickets(bool archived)
        {
            List<PlannerTicket> done = new List<PlannerTicket>(tickets.Count);
            for (int i = 0; i < tickets.Count; i++)
                if (tickets[i].isDone && tickets[i].archived == archived && tickets[i].level == 0) done.Add(tickets[i]);
            done.Sort(static (a, b) =>
            {
                int byDone = Nullable.Compare(b.done, a.done);
                return byDone != 0 ? byDone : a.id.CompareTo(b.id);
            });
            return done;
        }

        // The order that puts a ticket last in a category.
        public int NextOrder(PlannerCategory category)
        {
            List<PlannerTicket> filed = TicketsIn(category).ToList();
            return filed.Count == 0 ? 0 : filed.Max(ticket => ticket.order) + 1;
        }

        public PlannerTicket? Find(Guid id) => tickets.Find(ticket => ticket.id == id);

        // The tickets that follow a ticket directly.
        public IEnumerable<PlannerTicket> Followers(PlannerTicket ticket) =>
            tickets.Where(other => other.follows == ticket.id && !ReferenceEquals(other, ticket));

        // True when ticket is upstream of other: other follows it, directly or through others.
        public bool Upstream(PlannerTicket ticket, PlannerTicket other)
        {
            HashSet<Guid> seen = new HashSet<Guid>();
            for (PlannerTicket? at = other.follows is Guid id ? Find(id) : null; at != null && seen.Add(at.id); at = at.follows is Guid next ? Find(next) : null)
                if (ReferenceEquals(at, ticket)) return true;
            return false;
        }
    }

    public sealed class PlannerCategory
    {
        public Guid id = Guid.NewGuid();
        public string name = "";
        public string colorHex = PlannerDocument.defaultColor;
        public float width = defaultWidth;
        public readonly List<XAttribute> extraAttributes = new List<XAttribute>();

        public const float defaultWidth = 260f;
    }

    // When a done ticket moves to the archive.
    public enum ArchiveTime { EndOfDay, Ticked }

    public sealed class PlannerTicket
    {
        public Guid id = Guid.NewGuid();
        public string name = "";
        public string description = "";
        public Guid categoryId;
        public string? colorHex;
        public TimeRange time;
        public User? creator;
        public DateTime? created;
        public readonly List<User> assignees = new List<User>();

        // position in its board column
        public int order;

        // time attached before and after it, and the ticket it follows
        public readonly List<PlannerAttachment> attachments = new List<PlannerAttachment>();
        public Guid? follows;

        // when it was ticked, and whether it has moved to the archive
        public DateTime? done;
        public bool archived;

        // a note task's: how many tasks it is nested in, and the tasks nested in it at any depth, in order
        public int level;
        public List<PlannerTicket>? subTasks;

        public bool isDone => done != null || archived;
        public bool hasTime => time.shape != TimeShape.None;

        // An open deadline that has passed.
        public bool IsLate(DateTime now) => !isDone && time.shape == TimeShape.Deadline && time.end <= now;

        public readonly List<XElement> extra = new List<XElement>();
        public readonly List<XAttribute> extraAttributes = new List<XAttribute>();

        // The time it takes with its attachments; only for a ticket that has a time.
        public DateTime OuterStart => time.start - Attached(true);

        public DateTime OuterEnd => time.end + Attached(false);

        public TimeSpan Attached(bool before)
        {
            TimeSpan total = TimeSpan.Zero;
            foreach (PlannerAttachment attachment in attachments)
                if (attachment.before == before) total += attachment.duration;
            return total;
        }

        public PlannerTicket Clone()
        {
            PlannerTicket copy = new PlannerTicket();
            copy.CopyFrom(this);
            return copy;
        }

        public void CopyFrom(PlannerTicket other)
        {
            id = other.id;
            name = other.name;
            description = other.description;
            categoryId = other.categoryId;
            colorHex = other.colorHex;
            time = other.time;
            creator = other.creator;
            created = other.created;
            order = other.order;
            assignees.Clear();
            assignees.AddRange(other.assignees);
            attachments.Clear();
            attachments.AddRange(other.attachments);
            follows = other.follows;
            done = other.done;
            archived = other.archived;
            level = other.level;
            subTasks = other.subTasks;
            extra.Clear();
            extra.AddRange(other.extra);
            extraAttributes.Clear();
            extraAttributes.AddRange(other.extraAttributes);
        }
    }

    // One copy per open planner file, shared by every view of it.
    public static class PlannerBook
    {
        private static readonly LogChannel Log = LogChannel.For("Planner");

        private static readonly Dictionary<string, PlannerDocument> open =
            new Dictionary<string, PlannerDocument>(StringComparer.OrdinalIgnoreCase);

        // the time a planner is swept at as it opens
        public static Func<DateTime> clock = static () => DateTime.Now;

        public static PlannerDocument Open(string path, PasswordKey? key = null)
        {
            if (!open.TryGetValue(path, out PlannerDocument? document))
            {
                (long, DateTime) stamp = PlannerDocument.StampOf(path);
                document = PlannerDocument.Load(path, key);
                document.path = path;
                document.stamp = stamp;
                open[path] = document;
                LinkedStep.Adopt(path, document.undo, document);
                document.Sweep(clock());
            }

            document.views++;
            return document;
        }

        // The open copy of a file; null when none is.
        internal static PlannerDocument? Find(string path) => open.TryGetValue(path, out PlannerDocument? document) ? document : null;

        public static void Close(string path, PlannerDocument document)
        {
            if (--document.views > 0)
            {
                if (document.isAlone && (document.unsaved || document.isChangedOnDisk)) Reread(document);
                return;
            }
            if (open.TryGetValue(path, out PlannerDocument? held) && held == document) open.Remove(path);
            if (document.encryption is PasswordKey key && !FileKeys.IsRemembered(key)) key.Dispose();
        }

        // Takes a copy only task lists have open back to its file.
        internal static void Reread(PlannerDocument document)
        {
            try
            {
                (long, DateTime) stamp = PlannerDocument.StampOf(document.path!);
                document.ReplaceAll(PlannerDocument.Load(document.path!, document.encryption));
                document.stamp = stamp;
                document.undo.Clear();
                document.unsaved = false;
            }
            catch (Exception e)
            {
                Log.Warn($"Could not read '{document.path}' again: {e.Message}");
            }
        }

        public static void Renamed(string from, string to)
        {
            if (!open.Remove(from, out PlannerDocument? document)) return;
            document.path = to;
            open[to] = document;
        }
    }

    // What a time holds: nothing, an end alone, or a start and an end.
    public enum TimeShape { None, Deadline, Range }

    // Wall-clock start and exclusive end; an all-day range runs midnight to midnight. A deadline's start is its end,
    // or the midnight its day starts at when it is all-day.
    public readonly record struct TimeRange(DateTime start, DateTime end, bool allDay, string? timeZone, TimeShape shape = TimeShape.Range)
    {
        // the last day it touches
        public DateTime lastDay => allDay ? end.AddDays(-1).Date : end.Date;

        public static TimeRange Days(DateOnly first, DateOnly last) =>
            new TimeRange(first.ToDateTime(TimeOnly.MinValue), last.AddDays(1).ToDateTime(TimeOnly.MinValue), true, null);

        public static TimeRange Due(DateTime end, bool allDay, string? timeZone = null) =>
            new TimeRange(allDay ? end.AddDays(-1) : end, end, allDay, timeZone, TimeShape.Deadline);
    }
}
