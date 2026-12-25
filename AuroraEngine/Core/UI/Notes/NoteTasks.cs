using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.EngineWork;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ArctisAurora.Core.UI.Notes
{
    // A list note read as a planner: its headings as categories and its checklist items as tickets. One per open note,
    // shared by every view of it.
    public sealed class NoteTasks
    {
        private static readonly ConditionalWeakTable<RichTextDocument, NoteTasks> open = new ConditionalWeakTable<RichTextDocument, NoteTasks>();

        public readonly PlannerDocument planner = new PlannerDocument();
        private readonly RichTextDocument document;

        // the ticket of a checklist item, kept while the item is moved, and the category of a heading
        private static readonly ConditionalWeakTable<NoteBlock, PlannerTicket> tickets = new ConditionalWeakTable<NoteBlock, PlannerTicket>();
        private readonly ConditionalWeakTable<NoteBlock, PlannerCategory> categories = new ConditionalWeakTable<NoteBlock, PlannerCategory>();
        private readonly PlannerCategory top = new PlannerCategory();

        // the same the other way round, as last read
        private readonly Dictionary<PlannerTicket, NoteBlock> blockOf = new Dictionary<PlannerTicket, NoteBlock>(64);
        private readonly Dictionary<PlannerCategory, NoteBlock> headingOf = new Dictionary<PlannerCategory, NoteBlock>(16);

        // the items the walk is inside of, outermost first; no ticket for one that is no task
        private readonly List<(int level, PlannerTicket? ticket)> inside = new List<(int level, PlannerTicket? ticket)>(8);

        private int views;
        private bool readPending;
        private Vector3 accent;
        private string accentHex = PlannerDocument.defaultColor;

        private NoteTasks(RichTextDocument document) => this.document = document;

        #region ---- views ----
        // The note's tasks, read again with every change until each view that opened them has closed them.
        // With keepsAccent, one already open keeps the colour it has.
        internal static NoteTasks Open(RichTextDocument document, Vector3 accent, bool keepsAccent = false)
        {
            NoteTasks tasks = open.GetValue(document, static note => new NoteTasks(note));
            if (tasks.views++ == 0) document.changed += tasks.NoteChanged;
            if (tasks.views == 1 || !keepsAccent)
            {
                tasks.accent = accent;
                tasks.accentHex = ColorPickerControl.ToHex(accent);
            }
            tasks.Read();
            return tasks;
        }

        internal void Close()
        {
            if (--views == 0) document.changed -= NoteChanged;
        }

        // The colour the tasks take when the list has none of its own.
        internal void SetAccent(Vector3 color)
        {
            if (accent == color) return;
            accent = color;
            accentHex = ColorPickerControl.ToHex(color);
            Read();
        }

        private void NoteChanged(NoteChange change)
        {
            if (readPending) return;
            readPending = true;
            Engine.Post(() =>
            {
                if (readPending && views > 0) Read();
                readPending = false;
            });
        }
        #endregion

        public NoteBlock? BlockOf(PlannerTicket ticket) => blockOf.GetValueOrDefault(ticket);

        // A category's heading; null for the tasks above the first one.
        public NoteBlock? HeadingOf(PlannerCategory category) => headingOf.GetValueOrDefault(category);

        public static PlannerTicket? TicketOf(NoteBlock task) => tickets.TryGetValue(task, out PlannerTicket? ticket) ? ticket : null;

        // A checklist item was copied to take its place: its ticket goes with it.
        internal static void Moved(NoteBlock from, NoteBlock to)
        {
            if (tickets.TryGetValue(from, out PlannerTicket? ticket)) tickets.AddOrUpdate(to, ticket);
        }

        #region ---- reading ----
        // The note as it is now.
        internal void Read()
        {
            readPending = false;
            NoteNode[] nodes = document.blocks;
            planner.name = document.name;
            planner.archiveTime = document.list.archiveTime;
            planner.list = document.list;
            planner.categories.Clear();
            planner.tickets.Clear();
            blockOf.Clear();
            headingOf.Clear();
            inside.Clear();

            int archive = NoteList.ArchiveAt(nodes);
            int archiveEnd = archive < 0 ? -1 : NoteList.ArchiveEnd(nodes, archive);
            ReadHeadings(nodes, archive, archiveEnd);

            PlannerCategory? current = null;
            for (int i = 0; i < nodes.Length; i++)
            {
                bool isArchived = i >= archive && i < archiveEnd;
                if (NoteList.IsHeading(nodes[i]) && !isArchived && categories.TryGetValue((NoteBlock)nodes[i], out PlannerCategory? group)) current = group;
                if (!NoteList.IsItem(nodes[i]))
                {
                    inside.Clear();
                    continue;
                }

                NoteBlock block = (NoteBlock)nodes[i];
                while (inside.Count > 0 && inside[^1].level >= block.listLevel) inside.RemoveAt(inside.Count - 1);
                PlannerTicket? ticket = null;
                if (NoteList.IsTask(block))
                {
                    if (current == null && !isArchived && !planner.categories.Contains(top)) AddTop();
                    ticket = ReadTask(block, i, isArchived);
                    ticket.categoryId = isArchived ? ArchivedFrom(block, ticket) : (current ?? top).id;
                }
                inside.Add((block.listLevel, ticket));
            }
            if (planner.categories.Count == 0) AddTop();
            planner.Changed();
        }

        // Every heading but the archive's, and but a title with nothing of its own under it.
        private void ReadHeadings(NoteNode[] nodes, int archive, int archiveEnd)
        {
            string color = document.list.colorHex ?? accentHex;
            NoteBlock? title = null;
            bool isTitleUsed = false;
            for (int i = 0; i < nodes.Length; i++)
            {
                if (i >= archive && i < archiveEnd) continue;
                if (!NoteList.IsHeading(nodes[i]))
                {
                    if (planner.categories.Count == 1 && NoteList.IsTask(nodes[i])) isTitleUsed = true;
                    continue;
                }

                NoteBlock heading = (NoteBlock)nodes[i];
                if (planner.categories.Count == 0 && heading.stylingType == TextStyleType.Heading1) title = heading;
                PlannerCategory category = categories.GetValue(heading, static _ => new PlannerCategory());
                category.name = NoteList.TextOf(heading);
                category.colorHex = color;
                headingOf[category] = heading;
                planner.categories.Add(category);
            }

            if (title == null || isTitleUsed || planner.categories.Count < 2) return;
            headingOf.Remove(planner.categories[0]);
            planner.categories.RemoveAt(0);
        }

        private void AddTop()
        {
            top.name = string.IsNullOrWhiteSpace(document.name) ? "Tasks" : document.name;
            top.colorHex = document.list.colorHex ?? accentHex;
            planner.categories.Insert(0, top);
        }

        private PlannerTicket ReadTask(NoteBlock block, int order, bool isArchived)
        {
            PlannerTicket ticket = tickets.GetValue(block, static _ => new PlannerTicket());
            ticket.name = NoteList.NameOf(block);
            ticket.time = block.time;
            ticket.order = order;
            ticket.done = block.isChecked ? block.done ?? DateTime.MinValue : null;
            ticket.archived = isArchived;
            ticket.level = 0;
            ticket.subTasks = null;

            for (int i = 0; i < inside.Count; i++)
            {
                if (inside[i].ticket is not PlannerTicket parent) continue;
                ticket.level++;
                (parent.subTasks ??= new List<PlannerTicket>(4)).Add(ticket);
            }
            planner.tickets.Add(ticket);
            blockOf[ticket] = block;
            return ticket;
        }

        // The category an archived task came from; its parent's for a sub-task, and none when the heading is gone.
        private Guid ArchivedFrom(NoteBlock block, PlannerTicket ticket)
        {
            for (int i = inside.Count - 1; i >= 0 && ticket.level > 0; i--)
                if (inside[i].ticket is PlannerTicket parent) return parent.categoryId;

            List<PlannerCategory> groups = planner.categories;
            for (int i = 0; i < groups.Count; i++)
                if (block.group == null ? ReferenceEquals(groups[i], top) : headingOf.ContainsKey(groups[i]) && groups[i].name == block.group) return groups[i].id;
            return Guid.Empty;
        }
        #endregion
    }
}
