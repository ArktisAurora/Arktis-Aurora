using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.Users;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    // What the ticket popup writes its draft to.
    internal interface ITicketHost
    {
        PlannerDocument document { get; }
        PlannerTicket? selected { get; }
        bool isNote { get; }
        bool isWritable { get; }
        DateTime Now { get; }
        void Apply(PlannerTicket? ticket, PlannerTicket draft);
    }

    // A planner's tickets or a list note's tasks, and the edits made to them with no editor open.
    public sealed class TaskList : ITicketHost, IDisposable
    {
        private static readonly LogChannel Log = LogChannel.For("Planner");

        public PlannerDocument document { get; }

        // the shared copy it holds: a planner file's, or a note's session; neither for a planner an editor holds
        private readonly bool isFile;
        private readonly DocumentEditSession? session;
        private readonly NoteTasks? tasks;
        private readonly bool isReadOnly;
        private bool isClosed;

        // the time tasks are ticked, made and swept at
        public Func<DateTime> clock;
        public DateTime Now => clock();

        public bool isNote => session != null;
        public bool isWritable => session == null ? !isReadOnly : !session.document.readOnly && session.document.list.isList;
        public UndoStack undo => session?.undo ?? document.undo;

        PlannerTicket? ITicketHost.selected => null;

        #region ---- opening ----
        // The edits of a planner an editor holds.
        internal TaskList(PlannerDocument document)
        {
            this.document = document;
            clock = static () => DateTime.Now;
        }

        // An outside calendar's planner, which no edit changes.
        internal TaskList(OutsideCalendar calendar) : this(calendar.document) => isReadOnly = true;

        private TaskList(string file) : this(PlannerBook.Open(file))
        {
            isFile = true;
            clock = static () => PlannerBook.clock();
            document.lists++;
            if (document.unsaved) SaveAlone();
        }

        private TaskList(DocumentEditSession session, NoteTasks tasks)
        {
            this.session = session;
            this.tasks = tasks;
            document = tasks.planner;
            clock = static () => NoteList.clock();
        }

        // Opens a planner file or a list note.
        public static TaskList Open(string path, Vector3 accent)
        {
            string full = Path.GetFullPath(path);
            if (PlannerDocument.IsPlanner(full)) return new TaskList(full);

            DocumentEditSession session = NoteSessions.Open(full);
            return new TaskList(session, NoteTasks.Open(session.document, accent, true));
        }

        public void Dispose()
        {
            if (isClosed) return;
            isClosed = true;

            if (session != null)
            {
                tasks!.Close();
                NoteSessions.Close(session);
            }
            else if (isFile)
            {
                if (document.unsaved) SaveAlone();
                document.lists--;
                PlannerBook.Close(document.path!, document);
            }
        }
        #endregion

        #region ---- edits ----
        // Ticks a task done now, or unticks it; one from the archive goes back last in its group.
        public void SetDone(PlannerTicket ticket, bool isDone)
        {
            if (session != null)
            {
                EditNote(isDone ? "Tick task" : "Untick task", ticket, task => NoteList.SetDone(session.document, session.undo, task, isDone));
                return;
            }
            if (isReadOnly || ticket.isDone == isDone) return;

            PlannerTicket after = ticket.Clone();
            if (!isDone && ticket.archived) after.order = document.NextOrder(document.CategoryOf(ticket));
            after.done = isDone ? Now : null;
            after.archived = isDone && document.archiveTime == ArchiveTime.Ticked;
            Record(isDone ? "Tick ticket" : "Untick ticket", new PlannerTicketEdit(document, ticket, ticket.Clone(), after));
        }

        // Adds a task with a name and no time last under a group.
        public void AddNamed(PlannerCategory category, string name)
        {
            PlannerTicket ticket = new PlannerTicket
            {
                name = name,
                categoryId = category.id,
                creator = User.current,
                created = Now,
                order = document.NextOrder(category)
            };
            Apply(null, ticket);
        }

        // A draft written over its ticket, or added when the ticket is null.
        public void Apply(PlannerTicket? ticket, PlannerTicket draft)
        {
            if (isReadOnly) return;

            PlannerCategory category = document.CategoryOf(draft);
            if (session != null)
            {
                NoteBlock? heading = tasks!.HeadingOf(category);
                if (ticket == null)
                {
                    EditNote("Add task", () => NoteList.Add(session.document, session.undo, heading, draft.name, draft.time));
                    return;
                }
                bool isMoved = !ReferenceEquals(document.CategoryOf(ticket), category);
                EditNote("Edit task", ticket, task => ChangeNote(task, draft.name, draft.time)
                    | (isMoved && NoteList.Move(session.document, session.undo, task, heading, null)));
                return;
            }
            if (ticket == null) Record("Add ticket", new PlannerTicketAddEdit(document, draft, document.tickets.Count, true));
            else Record("Edit ticket", new PlannerTicketEdit(document, WithFollowers(ticket, ticket.Clone(), draft)));
        }

        // A drag that already moved the ticket, recorded as one step.
        public void CommitTime(PlannerTicket ticket, PlannerTicket before, string label)
        {
            if (isReadOnly || ticket.time == before.time) return;
            if (session != null)
            {
                TimeRange time = ticket.time;
                EditNote(label, ticket, task => ChangeNote(task, ticket.name, time));
                return;
            }
            Record(label, new PlannerTicketEdit(document, WithFollowers(ticket, before, ticket.Clone())));
        }

        public void Delete(PlannerTicket ticket)
        {
            if (isReadOnly) return;

            if (session != null)
            {
                EditNote("Delete task", ticket, task =>
                {
                    NoteList.Delete(session.document, session.undo, task);
                    return true;
                });
                return;
            }
            int index = document.tickets.IndexOf(ticket);
            if (index >= 0) Record("Delete ticket", new PlannerTicketAddEdit(document, ticket, index, false));
        }

        // A planner is swept again after either, as its edits keep a ticket as it was before a sweep.
        public void Undo() => Step(true);

        public void Redo() => Step(false);

        private void Step(bool isBack)
        {
            if (!isWritable || !(isBack ? undo.Undo() : undo.Redo())) return;

            if (session != null)
            {
                session.MarkDirty();
                tasks!.Read();
                return;
            }
            document.Sweep(Now);
            SaveAlone();
        }

        // Moves the tasks done before today to the archive.
        public void Sweep()
        {
            if (session != null)
            {
                EditNote("Archive", () => NoteList.Sweep(session.document, session.undo));
                return;
            }
            document.Sweep(Now);
            if (document.unsaved) SaveAlone();
        }

        internal void Record(string label, IEditRecord edit)
        {
            using (undo.Begin(label))
            {
                edit.Redo();
                undo.Push(edit);
            }
            SaveAlone();
        }

        // Saves a planner file that only task lists have open; any other view saves it as it always did.
        private void SaveAlone()
        {
            if (!isFile) return;

            document.unsaved = true;
            if (!document.isAlone) return;
            if (document.isChangedOnDisk)
            {
                Log.Warn($"'{document.path}' changed on disk, so it is read again and what was not saved is dropped");
                PlannerBook.Reread(document);
                return;
            }
            try
            {
                document.Save(document.path!);
                document.unsaved = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or LockedFileException)
            {
                Log.Warn($"Could not save '{document.path}': {e.Message}");
            }
        }

        // Reads a planner again that another program changed.
        internal void FollowFile()
        {
            if (!isFile || !document.isAlone || document.unsaved || !document.isChangedOnDisk) return;

            PlannerBook.Reread(document);
            Sweep();
        }
        #endregion

        #region ---- note ----
        private bool ChangeNote(NoteBlock task, string name, TimeRange time)
        {
            if ((name.Length == 0 || name == NoteList.NameOf(task)) && time == task.time) return false;

            NoteList.Change(session!.document, session.undo, task, name, time);
            return true;
        }

        private void EditNote(string label, PlannerTicket ticket, Func<NoteBlock, bool> change)
        {
            if (tasks!.BlockOf(ticket) is NoteBlock task) EditNote(label, () => change(task));
        }

        // One undo step on the note, which every open view of it follows.
        private void EditNote(string label, Func<bool> change)
        {
            if (isWritable)
            {
                bool isChanged;
                using (session!.undo.Begin(label)) isChanged = change();
                if (isChanged) session.MarkDirty();
            }
            tasks!.Read();
        }
        #endregion

        // The ticket's edit, and every ticket downstream of it shifted by how far its end moved.
        private List<(PlannerTicket, PlannerTicket, PlannerTicket)> WithFollowers(PlannerTicket ticket, PlannerTicket before, PlannerTicket after)
        {
            List<(PlannerTicket, PlannerTicket, PlannerTicket)> edits = new List<(PlannerTicket, PlannerTicket, PlannerTicket)>(4) { (ticket, before, after) };
            TimeSpan shift = after.hasTime && before.hasTime ? after.time.end - before.time.end : TimeSpan.Zero;
            if (shift == TimeSpan.Zero) return edits;

            HashSet<PlannerTicket> seen = new HashSet<PlannerTicket> { ticket };
            Queue<PlannerTicket> next = new Queue<PlannerTicket>(document.Followers(ticket));
            while (next.TryDequeue(out PlannerTicket? follower))
            {
                if (!seen.Add(follower)) continue;
                if (follower.hasTime)
                {
                    PlannerTicket moved = follower.Clone();
                    moved.time = follower.time with { start = follower.time.start + shift, end = follower.time.end + shift };
                    edits.Add((follower, follower.Clone(), moved));
                }
                foreach (PlannerTicket further in document.Followers(follower))
                    next.Enqueue(further);
            }
            return edits;
        }
    }
}
