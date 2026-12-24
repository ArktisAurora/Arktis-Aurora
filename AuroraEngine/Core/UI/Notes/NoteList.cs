using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.EngineWork;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ArctisAurora.Core.UI.Notes
{
    // Whether a note is a list, and its list settings as written; null was never set.
    public readonly record struct NoteListSettings(bool isList, string? show, string? depth, string? onTop, string? archive, string? color)
    {
        // the depths a setting steps through, and the day names it holds, Monday first
        public static readonly string[] depths = { "List", "1", "2", "3", "All" };
        public static readonly string[] days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

        public bool isDatedOnly => string.Equals(show, "Dated", StringComparison.OrdinalIgnoreCase);

        public ArchiveTime archiveTime => string.Equals(archive, "Ticked", StringComparison.OrdinalIgnoreCase) ? ArchiveTime.Ticked : ArchiveTime.EndOfDay;

        // The colour its tasks are drawn in; null is the accent.
        public string? colorHex => color != null && Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$") ? color : null;

        // The place in depths; what cannot be read is All, and a level past the last step is the last level.
        public int depthStep
        {
            get
            {
                if (string.Equals(depth, depths[0], StringComparison.OrdinalIgnoreCase)) return 0;
                return int.TryParse(depth, NumberStyles.None, CultureInfo.InvariantCulture, out int level) && level > 0 ? Math.Min(level, depths.Length - 2) : depths.Length - 1;
            }
        }

        public bool IsOnTop(int day) => onTop != null && onTop.Contains(days[day], StringComparison.OrdinalIgnoreCase);

        // The on-top days with one of them flipped.
        public string? FlipDay(int day)
        {
            StringBuilder names = new StringBuilder(28);
            for (int i = 0; i < days.Length; i++)
                if (IsOnTop(i) != (i == day)) names.Append(names.Length > 0 ? " " : "").Append(days[i]);
            return names.Length > 0 ? names.ToString() : null;
        }
    }

    // A note's checklist items as tasks: what is a task, and moving them into the archive and out of it.
    public static class NoteList
    {
        // the time tasks are ticked, swept and shown at
        public static Func<DateTime> clock = static () => DateTime.Now;

        // Now to the minute, as a done date keeps it.
        public static DateTime Stamp()
        {
            DateTime now = clock();
            return new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
        }

        #region ---- tasks ----
        public static bool IsTask(NoteNode node) => node is NoteBlock { insert: null, listKind: ListKind.Task or ListKind.SortedTask };

        internal static bool IsItem(NoteNode node) => node is NoteBlock { insert: null, listKind: not ListKind.None };

        // Whether the item at an index is nested under another task.
        public static bool IsSubTask(NoteNode[] nodes, int index)
        {
            int level = ((NoteBlock)nodes[index]).listLevel;
            for (int i = index - 1; i >= 0 && level > 0 && IsItem(nodes[i]); i--)
            {
                int above = ((NoteBlock)nodes[i]).listLevel;
                if (above >= level) continue;
                if (IsTask(nodes[i])) return true;
                level = above;
            }
            return false;
        }

        // The first entry after an item and the items nested under it.
        public static int EndOf(NoteNode[] nodes, int index)
        {
            int level = ((NoteBlock)nodes[index]).listLevel;
            int end = index + 1;
            while (end < nodes.Length && IsItem(nodes[end]) && ((NoteBlock)nodes[end]).listLevel > level) end++;
            return end;
        }

        private static int HeadingLevel(NoteNode node) =>
            node is NoteBlock { insert: null } block && NoteHeadings.IsHeading(block.stylingType) ? block.stylingType - TextStyleType.Heading1 + 1 : 0;

        internal static bool IsHeading(NoteNode node) => HeadingLevel(node) > 0;

        // The archive's heading; -1 when the note has none.
        public static int ArchiveAt(NoteNode[] nodes)
        {
            for (int i = nodes.Length - 1; i >= 0; i--)
                if (HeadingLevel(nodes[i]) > 0 && ((NoteBlock)nodes[i]).isArchive) return i;
            return -1;
        }

        // The first entry after the archive.
        public static int ArchiveEnd(NoteNode[] nodes, int archive)
        {
            int level = HeadingLevel(nodes[archive]);
            int end = archive + 1;
            while (end < nodes.Length && !(HeadingLevel(nodes[end]) is int next && next > 0 && next <= level)) end++;
            return end;
        }

        internal static string TextOf(NoteNode heading) => (((NoteBlock)heading).run.text ?? string.Empty).Trim();

        // A task's text without the pictures, formulas and cells in it.
        internal static string NameOf(NoteBlock task) => (task.run.text ?? string.Empty).Replace(BlockControl.PictureChar, string.Empty).Trim();
        #endregion

        #region ---- edits ----
        // Puts a task, open from now on, and what is nested under it before another task, or last under a heading; null is
        // the tasks above the first one. False when either end is sealed.
        public static bool Move(RichTextDocument document, UndoStack? undo, NoteBlock task, NoteBlock? heading, NoteBlock? before)
        {
            if (task.seal != null || heading?.seal != null || before?.seal != null) return false;

            NoteNode[] nodes = document.blocks;
            List<NoteNode> added = new List<NoteNode>(4);
            NoteBlock top = Copy(nodes, Array.IndexOf(nodes, task), added, before?.listLevel ?? 0);
            top.isChecked = false;
            top.done = null;
            top.group = null;
            Swap(document, undo, before != null ? Array.IndexOf(nodes, before) : LastUnder(nodes, heading), 0, added.ToArray());
            Remove(document, undo, task);
            return true;
        }

        // Adds a task last under a heading; false when the heading is sealed.
        public static bool Add(RichTextDocument document, UndoStack? undo, NoteBlock? heading, string name, TimeRange time)
        {
            if (heading?.seal != null) return false;

            NoteBlock task = new NoteBlock { listKind = ListKind.Task, time = time };
            task.AppendRun(new Run { text = name });
            Swap(document, undo, LastUnder(document.blocks, heading), 0, new NoteNode[] { task });
            return true;
        }

        // Gives a task another name and time; only the letters that differ are replaced.
        public static void Change(RichTextDocument document, UndoStack? undo, NoteBlock task, string name, TimeRange time)
        {
            NoteBlock changed = NoteBlock.From(task.Snapshot());
            Rename(changed, name);
            changed.time = time;
            Restate(document, undo, task, changed.Snapshot());
        }

        private static void Restate(RichTextDocument document, UndoStack? undo, NoteBlock task, BlockSnapshot after)
        {
            BlockStateEdit edit = new BlockStateEdit(document, document.Blocks().IndexOf(task),
                new List<BlockSnapshot>(1) { task.Snapshot() }, new List<BlockSnapshot>(1) { after });
            undo?.Push(edit);
            edit.Redo();
        }

        // Ticks a task done now, or unticks it, and moves it where its list keeps it then: into the archive, back out of
        // it, or to its end of a sorted checklist. False when it already was.
        public static bool SetDone(RichTextDocument document, UndoStack? undo, NoteBlock task, bool isDone)
        {
            NoteNode[] nodes = document.blocks;
            int index = Array.IndexOf(nodes, task);
            if (index < 0 || task.isChecked == isDone) return false;

            bool isTop = !IsSubTask(nodes, index);
            int archive = isTop ? ArchiveAt(nodes) : -1;
            bool isArchived = archive >= 0 && index > archive && index < ArchiveEnd(nodes, archive);
            bool isSealed = task.seal != null || archive >= 0 && nodes[archive].seal != null;
            if (isArchived && !isDone && !isSealed)
            {
                Restore(document, undo, task);
                return true;
            }

            BlockSnapshot after = task.Snapshot();
            after.isChecked = isDone;
            after.done = isDone ? Stamp() : null;
            Restate(document, undo, task, after);

            if (isDone && isTop && !isArchived && !isSealed && document.list.archiveTime == ArchiveTime.Ticked)
                Archive(document, undo, new List<NoteBlock>(1) { task });
            else if (task.listKind == ListKind.SortedTask) MoveSorted(document, undo, task);
            return true;
        }

        // Moves an item of a sorted checklist, with what is nested under it, to where the ticked and unticked ones meet.
        private static void MoveSorted(RichTextDocument document, UndoStack? undo, NoteBlock task)
        {
            NoteNode[] nodes = document.blocks;
            int index = Array.IndexOf(nodes, task);
            int level = task.listLevel;
            int first = index;
            while (first > 0 && IsInRun(nodes[first - 1], level)) first--;
            while (((NoteBlock)nodes[first]).listLevel > level) first++;

            bool isTickedFirst = SettingsRegistry.Get<UISettings>().sortedTasks.checkedEnd == SortedTasksSetting.CheckedEnd.Top;
            bool goesLate = task.isChecked != isTickedFirst;
            int at = first;
            for (int i = first; i < nodes.Length && IsInRun(nodes[i], level); i = EndOf(nodes, i))
            {
                if (i == index) continue;
                bool isLate = ((NoteBlock)nodes[i]).isChecked != isTickedFirst;
                if (isLate && !goesLate)
                {
                    at = i;
                    break;
                }
                if (!isLate || !goesLate) at = EndOf(nodes, i);
            }
            if (at == index || at == EndOf(nodes, index)) return;

            List<NoteNode> added = new List<NoteNode>(4);
            Copy(nodes, index, added, level);
            Swap(document, undo, at, 0, added.ToArray());
            Remove(document, undo, task);
        }

        // Whether a node is in the run of sorted items at a level, or nested in one.
        private static bool IsInRun(NoteNode node, int level) =>
            IsItem(node) && node is NoteBlock block && (block.listLevel > level || block.listLevel == level && block.listKind == ListKind.SortedTask);

        // Takes a task and what is nested under it out of the note.
        public static void Delete(RichTextDocument document, UndoStack? undo, NoteBlock task) => Remove(document, undo, task);

        private static void Rename(NoteBlock task, string name)
        {
            string was = NameOf(task);
            if (was == name || name.Length == 0) return;

            int shared = Math.Min(was.Length, name.Length);
            int head = 0;
            while (head < shared && was[head] == name[head]) head++;
            int tail = 0;
            while (tail < shared - head && was[was.Length - 1 - tail] == name[name.Length - 1 - tail]) tail++;

            // where each letter of the name is in the text
            string text = task.run.text ?? string.Empty;
            int[] placeOf = new int[was.Length];
            int letter = 0;
            for (int i = 0; i < text.Length && letter < was.Length; i++)
                if (text[i] != BlockControl.PictureChar[0] && (letter > 0 || !char.IsWhiteSpace(text[i]))) placeOf[letter++] = i;

            int at = head > 0 ? placeOf[head - 1] + 1 : was.Length > 0 ? placeOf[0] : text.Length;
            string put = name[head..(name.Length - tail)];
            if (put.Length > 0) task.run.InsertText(at, put);
            for (int i = was.Length - tail - 1; i >= head; i--)
                task.run.RemoveText(placeOf[i] + put.Length, 1);
        }

        private static int LastUnder(NoteNode[] nodes, NoteBlock? heading)
        {
            int archive = ArchiveAt(nodes);
            int from = heading == null ? 0 : Array.IndexOf(nodes, heading) + 1;
            return LastFrom(nodes, from, archive < from ? nodes.Length : archive);
        }
        #endregion

        #region ---- archive ----
        // Moves the ticked tasks done before today to the archive, or every ticked one in a list that archives when
        // ticked; false when there were none. Nothing sealed moves, and nothing moves into a sealed archive.
        public static bool Sweep(RichTextDocument document, UndoStack? undo)
        {
            if (!document.list.isList || document.readOnly) return false;

            bool all = document.list.archiveTime == ArchiveTime.Ticked;
            NoteNode[] nodes = document.blocks;
            int archive = ArchiveAt(nodes);
            if (archive >= 0 && nodes[archive].seal != null) return false;

            int archiveEnd = archive < 0 ? -1 : ArchiveEnd(nodes, archive);
            DateTime today = clock().Date;
            List<NoteBlock> leaving = new List<NoteBlock>(8);
            for (int i = 0; i < nodes.Length; i++)
            {
                if (i >= archive && i < archiveEnd) continue;
                if (!IsTask(nodes[i])) continue;

                NoteBlock task = (NoteBlock)nodes[i];
                if (!task.isChecked || task.seal != null || !all && task.done is DateTime done && done >= today || IsSubTask(nodes, i)) continue;
                leaving.Add(task);
            }
            if (leaving.Count == 0) return false;

            Archive(document, undo, leaving);
            return true;
        }

        // Moves tasks, and what is nested under each, beneath the archive's heading; the last done comes first.
        public static void Archive(RichTextDocument document, UndoStack? undo, List<NoteBlock> tasks)
        {
            NoteNode[] nodes = document.blocks;
            List<NoteBlock> ordered = new List<NoteBlock>(tasks);
            ordered.Sort((a, b) =>
            {
                int byDone = Nullable.Compare(b.done, a.done);
                return byDone != 0 ? byDone : Array.IndexOf(nodes, a).CompareTo(Array.IndexOf(nodes, b));
            });

            int archive = ArchiveAt(nodes);
            List<NoteNode> added = new List<NoteNode>(tasks.Count * 2 + 1);
            int at = nodes.Length;
            if (archive < 0) added.Add(NewHeading(nodes));
            else
            {
                at = archive + 1;
                int end = ArchiveEnd(nodes, archive);
                DateTime newest = ordered[0].done ?? DateTime.MinValue;
                while (at < end && IsTask(nodes[at]) && (((NoteBlock)nodes[at]).done ?? DateTime.MinValue) > newest) at = EndOf(nodes, at);
            }

            for (int t = 0; t < ordered.Count; t++)
            {
                int from = Array.IndexOf(nodes, ordered[t]);
                NoteBlock top = Copy(nodes, from, added);
                for (int i = from - 1; i >= 0; i--)
                    if (HeadingLevel(nodes[i]) > 0)
                    {
                        top.group = TextOf(nodes[i]);
                        break;
                    }
            }
            Swap(document, undo, at, 0, added.ToArray());
            for (int t = tasks.Count - 1; t >= 0; t--) Remove(document, undo, tasks[t]);
        }

        // Takes a task out of the archive, not done, to the end of the group it came from.
        public static void Restore(RichTextDocument document, UndoStack? undo, NoteBlock task)
        {
            NoteNode[] nodes = document.blocks;
            List<NoteNode> added = new List<NoteNode>(4);
            NoteBlock top = Copy(nodes, Array.IndexOf(nodes, task), added);
            top.isChecked = false;
            top.done = null;
            top.group = null;
            Swap(document, undo, GroupEnd(nodes, task.group, ArchiveAt(nodes)), 0, added.ToArray());
            Remove(document, undo, task);
        }

        // Where a task goes last in a group: after the group's last task, else at the end of its text; just above the
        // archive when its heading is gone. Null is the tasks above the first heading.
        private static int GroupEnd(NoteNode[] nodes, string? group, int archive)
        {
            int from = 0;
            if (group != null)
            {
                while (from < archive && !(HeadingLevel(nodes[from]) > 0 && TextOf(nodes[from]) == group)) from++;
                if (from == archive) return archive;
                from++;
            }
            return LastFrom(nodes, from, archive);
        }

        // Where a task goes last in the group that starts at an entry and ends at the next heading or a limit.
        private static int LastFrom(NoteNode[] nodes, int from, int limit)
        {
            int at = from;
            bool hasTask = false;
            for (int i = from; i < limit && HeadingLevel(nodes[i]) == 0; i++)
            {
                if (IsTask(nodes[i]))
                {
                    at = EndOf(nodes, i);
                    hasTask = true;
                }
                else if (!hasTask && nodes[i] is not NoteBlock { run.Length: 0 }) at = i + 1;
            }
            while (hasTask && at < limit && IsItem(nodes[at]) && ((NoteBlock)nodes[at]).listLevel > 0) at++;
            return at;
        }

        // An archive heading at the level of the note's groups: its highest heading below a title, else the second.
        private static NoteBlock NewHeading(NoteNode[] nodes)
        {
            int level = 0;
            for (int i = 1; i < nodes.Length; i++)
                if (HeadingLevel(nodes[i]) is int next && next > 0 && (level == 0 || next < level)) level = next;

            NoteBlock heading = new NoteBlock { stylingType = TextStyleType.Heading1 + (level == 0 ? 2 : level) - 1, isArchive = true, folded = true };
            heading.AppendRun(new Run { text = "Archive" });
            return heading;
        }

        // Copies of an item and what is nested under it, the item at a level; returns its copy.
        private static NoteBlock Copy(NoteNode[] nodes, int from, List<NoteNode> into, int level = 0)
        {
            int first = into.Count;
            int lift = ((NoteBlock)nodes[from]).listLevel - level;
            int end = EndOf(nodes, from);
            for (int i = from; i < end; i++)
            {
                NoteBlock copy = NoteBlock.From(((NoteBlock)nodes[i]).Snapshot());
                copy.listLevel -= lift;
                NoteTasks.Moved((NoteBlock)nodes[i], copy);
                into.Add(copy);
            }
            return (NoteBlock)into[first];
        }

        private static void Remove(RichTextDocument document, UndoStack? undo, NoteBlock task)
        {
            int from = Array.IndexOf(document.blocks, task);
            Swap(document, undo, from, EndOf(document.blocks, from) - from, Array.Empty<NoteNode>());
        }

        private static void Swap(RichTextDocument document, UndoStack? undo, int first, int removed, NoteNode[] added)
        {
            NoteHeader header = NoteHeader.Of(document);
            NodesEdit edit = new NodesEdit(document, first, document.blocks[first..(first + removed)], added, header, header);
            undo?.Push(edit);
            edit.Redo();
        }
        #endregion

        #region ---- mark ----
        // Changes a list's settings; a Markdown note's keys follow.
        public static void SetSettings(RichTextDocument document, UndoStack? undo, in NoteListSettings list, bool isMarkdown)
        {
            NoteHeader before = NoteHeader.Of(document);
            NoteHeader after = before with { list = list, frontmatter = isMarkdown ? MarkdownFormat.WriteList(before.frontmatter, list) : before.frontmatter };
            NodesEdit edit = new NodesEdit(document, 0, Array.Empty<NoteNode>(), Array.Empty<NoteNode>(), before, after);
            undo?.Push(edit);
            edit.Redo();
        }

        // Marks a note as a list or takes the mark off. A Markdown note's task marks turn into task state with the mark
        // and back into text without it.
        public static void SetMark(RichTextDocument document, UndoStack? undo, bool isList, bool isMarkdown)
        {
            NoteHeader before = NoteHeader.Of(document);
            NoteHeader after = before with { list = before.list with { isList = isList } };
            NoteNode[] nodes = document.blocks;
            NoteNode[] now = nodes;
            if (isMarkdown)
            {
                NoteListSettings list = isList ? MarkdownFormat.ReadList(before.frontmatter) with { isList = true } : default;
                after = before with { list = list, frontmatter = isList ? before.frontmatter : MarkdownFormat.WriteList(before.frontmatter, before.list with { isList = false }) };
                now = new NoteNode[nodes.Length];
                for (int i = 0; i < nodes.Length; i++)
                    now[i] = nodes[i] is NoteBlock block ? (isList ? WithState(block) : WithText(block)) ?? block : nodes[i];
            }

            int first = 0;
            while (first < nodes.Length && ReferenceEquals(nodes[first], now[first])) first++;
            int end = nodes.Length;
            while (end > first && ReferenceEquals(nodes[end - 1], now[end - 1])) end--;

            NodesEdit edit = new NodesEdit(document, first, nodes[first..end], now[first..end], before, after);
            undo?.Push(edit);
            edit.Redo();
        }

        // A copy of a block whose marks were read into its state; null when it has none.
        private static NoteBlock? WithState(NoteBlock block)
        {
            string text = block.run.text ?? string.Empty;
            if (HeadingLevel(block) > 0)
            {
                Match tag = TaskMarks.archiveTag.Match(text);
                if (!tag.Success) return null;

                NoteBlock heading = NoteBlock.From(block.Snapshot());
                heading.run.RemoveText(tag.Index, tag.Length);
                heading.isArchive = true;
                heading.folded = true;
                return heading;
            }

            if (!IsTask(block)) return null;
            TaskMarks marks = TaskMarks.Read(text);
            if (marks.cutCount == 0) return null;

            NoteBlock task = NoteBlock.From(block.Snapshot());
            for (int i = 0; i < marks.cutCount; i++) task.run.RemoveText(marks.cuts[i].start, marks.cuts[i].count);
            task.time = marks.time;
            task.done = marks.done;
            task.group = marks.group;
            return task;
        }

        // A copy of a block with its state written out as marks; null when it has none.
        private static NoteBlock? WithText(NoteBlock block)
        {
            bool isArchive = block.isArchive && HeadingLevel(block) > 0;
            string marks = isArchive ? TaskMarks.ArchiveTag : IsTask(block) ? TaskMarks.Write(block.time, block.done, block.group) : string.Empty;
            if (marks.Length == 0) return null;

            NoteBlock plain = NoteBlock.From(block.Snapshot());
            string text = plain.run.text ?? string.Empty;
            int at = isArchive ? text.Length : TaskMarks.PlaceIn(text);
            plain.run.InsertText(at, at == 0 ? marks.TrimStart() : marks);
            plain.time = default;
            plain.done = null;
            plain.group = null;
            plain.isArchive = false;
            return plain;
        }
        #endregion
    }

    // Which note files are lists, for the symbol beside their names. Asked on the main thread.
    public static class ListMarks
    {
        private readonly record struct Known(DateTime written, bool isList);

        // what was read of each file and when it was written then, and the files waiting to be read
        private static readonly Dictionary<string, Known> known = new Dictionary<string, Known>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> waiting = new List<string>(16);
        private static readonly Action readWaiting = ReadWaiting;

        // raised when a file turned out to be a list or no longer is one
        public static event Action? changed;

        internal static void Raise() => changed?.Invoke();

        // The open note's own mark, else the file's as last read; a file not read yet is read and answers false until then.
        public static bool IsList(string path)
        {
            if (NoteSessions.Find(path) is DocumentEditSession session) return session.document.list.isList;
            if (FileTypes.KindOf(path) is not (FileKind.Note or FileKind.Markdown)) return false;

            DateTime written = File.GetLastWriteTimeUtc(path);
            bool isKnown = known.TryGetValue(path, out Known last);
            if (isKnown && last.written == written) return last.isList;

            known[path] = new Known(written, last.isList);
            waiting.Add(path);
            if (waiting.Count == 1) Engine.Post(readWaiting);
            return last.isList;
        }

        private static void ReadWaiting()
        {
            string[] paths = waiting.ToArray();
            waiting.Clear();
            Task.Run(() =>
            {
                bool[] lists = new bool[paths.Length];
                for (int i = 0; i < paths.Length; i++) lists[i] = Read(paths[i]);
                Engine.Post(() => Take(paths, lists));
            });
        }

        private static void Take(string[] paths, bool[] lists)
        {
            bool isChanged = false;
            for (int i = 0; i < paths.Length; i++)
            {
                if (!known.TryGetValue(paths[i], out Known last) || last.isList == lists[i]) continue;
                known[paths[i]] = last with { isList = lists[i] };
                isChanged = true;
            }
            if (isChanged) Raise();
        }

        // An encrypted, unreadable or missing file is no list.
        private static bool Read(string path)
        {
            try
            {
                return DocumentHead.Read(path, null, 1).note?.list.isList == true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    // A task's state as text at the end of its Markdown line: the dates as Obsidian Tasks writes them, and before them
    // a hidden comment with the times of day and the group an archived task came from.
    public struct TaskMarks
    {
        public const string ArchiveTag = " ^archive";
        internal static readonly Regex archiveTag = new Regex(@"\s*\^archive$");

        private const string dayFormat = "yyyy-MM-dd";
        private const string clockFormat = "HH:mm";

        private static readonly Regex mark = new Regex(@"\s*(🛫|📅|📆|🗓|✅)\uFE0F?\s*(\d{4}-\d{2}-\d{2})$");

        // what may follow a mark and stays text: other Tasks fields, tags and a block id
        private static readonly Regex other = new Regex(@"\s+(?:(?:⏳|⌛|➕|❌)\uFE0F?\s*\d{4}-\d{2}-\d{2}|🔺|⏫|🔼|🔽|⏬|🔁\uFE0F?[ a-zA-Z0-9,]+|#[^\s#]+|\^[\w-]+)$");
        private static readonly Regex comment = new Regex(
            @"\s*%%(?=(?:start|due|done|from) )(?:start (\d\d:\d\d)(?:, |(?=%%)))?(?:due (\d\d:\d\d)(?:, |(?=%%)))?(?:done (\d\d:\d\d)(?:, |(?=%%)))?(?:from ((?:(?!%%).)+%?|%))?%%$");
        private static readonly Regex blockId = new Regex(@"\s+\^[\w-]+$");

        public TimeRange time;
        public DateTime? done;
        public string? group;

        // the characters the marks take, the last first
        public (int start, int count)[] cuts;
        public int cutCount;

        // Reads the marks at a line's end. A start without a deadline stays text.
        public static TaskMarks Read(string text)
        {
            TaskMarks read = new TaskMarks { cuts = Array.Empty<(int start, int count)>() };
            if (!text.Contains('-') && !text.Contains("%%")) return read;

            (int start, int count) startCut = default, dueCut = default, doneCut = default, commentCut = default;
            DateTime? start = null, due = null, done = null;
            int end = text.Length;
            while (true)
            {
                Match match = mark.Match(text, 0, end);
                if (match.Success)
                {
                    if (!DateTime.TryParseExact(match.Groups[2].Value, dayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day) || day.Year == 9999) break;

                    string sign = match.Groups[1].Value;
                    ref DateTime? date = ref due;
                    ref (int start, int count) cut = ref dueCut;
                    if (sign == "🛫") { date = ref start; cut = ref startCut; }
                    else if (sign == "✅") { date = ref done; cut = ref doneCut; }
                    if (date != null) break;

                    date = day;
                    cut = (match.Index, match.Length);
                }
                else match = other.Match(text, 0, end);
                if (!match.Success) break;
                end = match.Index;
            }

            Match hidden = comment.Match(text, 0, end);
            if (hidden.Success)
            {
                commentCut = (hidden.Index, hidden.Length);
                if (hidden.Groups[4].Success) read.group = hidden.Groups[4].Value;
            }

            TimeSpan? startTime = Clock(hidden.Groups[1]);
            TimeSpan? dueTime = Clock(hidden.Groups[2]);
            if (due is DateTime last)
            {
                bool allDay = startTime == null && dueTime == null;
                DateTime stop = allDay ? last.AddDays(1) : last + (dueTime ?? TimeSpan.Zero);
                DateTime? first = start + (startTime ?? TimeSpan.Zero);
                if (first > stop) first = null;
                if (first == null) startCut = default;
                read.time = first is DateTime begin ? new TimeRange(begin, stop, allDay, null) : TimeRange.Due(stop, allDay);
            }
            else startCut = default;
            if (done is DateTime ticked) read.done = ticked + (Clock(hidden.Groups[3]) ?? TimeSpan.Zero);

            read.cuts = new (int start, int count)[4];
            read.Cut(startCut);
            read.Cut(dueCut);
            read.Cut(doneCut);
            read.Cut(commentCut);
            read.cuts.AsSpan(0, read.cutCount).Sort(static (a, b) => b.start.CompareTo(a.start));
            return read;
        }

        private void Cut((int start, int count) cut)
        {
            if (cut.count > 0) cuts[cutCount++] = cut;
        }

        private static TimeSpan? Clock(Group match) =>
            match.Success && TimeSpan.TryParseExact(match.Value, @"hh\:mm", CultureInfo.InvariantCulture, out TimeSpan time) ? time : null;

        // The line without the marks.
        public readonly string Strip(string text)
        {
            for (int i = 0; i < cutCount; i++) text = text.Remove(cuts[i].start, cuts[i].count);
            return text;
        }

        // The marks with a space before them; empty for a task with no state. A tick at midnight has no time of day.
        public static string Write(in TimeRange time, DateTime? done, string? group)
        {
            StringBuilder hidden = new StringBuilder();
            StringBuilder marks = new StringBuilder();
            if (time.shape != TimeShape.None)
            {
                if (time.shape == TimeShape.Range)
                {
                    if (!time.allDay) Append(hidden, "start ", time.start.ToString(clockFormat, CultureInfo.InvariantCulture));
                    marks.Append(" 🛫 ").Append(time.start.ToString(dayFormat, CultureInfo.InvariantCulture));
                }
                if (!time.allDay) Append(hidden, "due ", time.end.ToString(clockFormat, CultureInfo.InvariantCulture));
                marks.Append(" 📅 ").Append(time.lastDay.ToString(dayFormat, CultureInfo.InvariantCulture));
            }
            if (done is DateTime ticked)
            {
                if (ticked.TimeOfDay >= TimeSpan.FromMinutes(1)) Append(hidden, "done ", ticked.ToString(clockFormat, CultureInfo.InvariantCulture));
                marks.Append(" ✅ ").Append(ticked.ToString(dayFormat, CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(group) && !group.Contains("%%")) Append(hidden, "from ", group);
            return hidden.Length > 0 ? $" %%{hidden}%%{marks}" : marks.ToString();
        }

        private static void Append(StringBuilder hidden, string word, string value) =>
            hidden.Append(hidden.Length > 0 ? ", " : "").Append(word).Append(value);

        // Where the marks go in a line: its end, or before the block id it ends with.
        public static int PlaceIn(string text)
        {
            Match id = blockId.Match(text);
            return id.Success ? id.Index : text.Length;
        }
    }
}
