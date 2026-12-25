using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.EngineWork;
using System.Numerics;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.UI.Planner
{
    [A_XSDType("CalendarList", "Settings")]
    public sealed class CalendarEntry
    {
        [A_XSDElementProperty("Path", "Settings", "Absolute path of a planner or list note the app calendar shows.")]
        public string path { get; set; } = "";
    }

    // The lists ticked in the app calendar, the first in rank first.
    [A_XSDType("CalendarLists", "Settings", AllowedChildren = typeof(CalendarEntry))]
    public sealed class CalendarLists : ISettingsGroup
    {
        [A_XSDElementProperty("CalendarList", "Settings")]
        public List<CalendarEntry> entries = new List<CalendarEntry>();

        [A_XSDElementProperty("NewTasks", "Settings", "Absolute path of the ticked list new tasks go into; the first in rank when it is empty or not ticked.")]
        public string newTasks { get; set; } = "";

        [A_XSDElementProperty("Span", "Settings", "How much the full calendar shows at a time.")]
        public CalendarSpan span { get; set; } = CalendarSpan.Week;

        [A_XSDElementProperty("ListsWidth", "Settings", "Width of the full calendar's column of lists, in pixels.")]
        public float listsWidth { get; set; } = 222f;

        [A_XSDElementProperty("DayWidth", "Settings", "Width of the full calendar's column for the picked day, in pixels.")]
        public float dayWidth { get; set; } = 280f;

        public int IndexOf(string path)
        {
            for (int i = 0; i < entries.Count; i++)
                if (string.Equals(entries[i].path, path, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
    }

    // A folder whose lists the app calendar can show.
    public readonly record struct CalendarFolder(string path, string name);

    // A ticked list, held open while a calendar shows.
    public sealed class CalendarList
    {
        public readonly string path;
        public readonly string name;
        public readonly TaskList tasks;

        public NoteListSettings settings => tasks.document.list;

        // A note stops being shown while it has lost its mark.
        public bool isShown => !tasks.isNote || settings.isList;

        public CalendarList(string path, TaskList tasks)
        {
            this.path = path;
            this.tasks = tasks;
            name = LinksPanelControl.NameOf(path);
        }

        // An outside calendar, whose key stands for a path.
        internal CalendarList(OutsideCalendar calendar)
        {
            path = calendar.key;
            name = calendar.name;
            tasks = new TaskList(calendar);
            outside = calendar;
        }

        // the outside calendar it shows; null for a list in a file
        public readonly OutsideCalendar? outside;
    }

    // The lists of every folder the app knows, and the ticked ones among them, shared by every open calendar.
    public static class AppCalendar
    {
        private static readonly LogChannel Log = LogChannel.For("Planner");

        // how often the folders are looked at
        private const int refreshMs = 1000;

        // the folders the app knows; the same array until they change
        public static Func<CalendarFolder[]>? folders;

        // a folder's own colour in a look, as #RRGGBB
        public static Func<string, PaletteDefinition, string>? folderColor;

        public static Func<DateTime> clock = static () => DateTime.Now;

        // Raised on the main thread after a list, a task or what is ticked changed.
        public static event Action? changed;

        private static readonly List<ListIndex> indexes = new List<ListIndex>(8);
        private static readonly List<CalendarList> open = new List<CalendarList>(8);
        private static readonly Action tasksChanged = Raise;
        private static readonly Action indexChanged = IndexChanged;
        private static readonly Action raiseNow = RaiseNow;

        // the folders last given and their full paths
        private static CalendarFolder[] known = Array.Empty<CalendarFolder>();
        private static string[] knownRoots = Array.Empty<string>();

        private static int views;
        private static Vector3 accent;
        private static DateTime sweptDay;
        private static long refreshedAt;
        private static bool isRaising;

        // The ticked lists that can be read, in rank order; empty while no calendar shows.
        public static ReadOnlySpan<CalendarList> shown => CollectionsMarshal.AsSpan(open);

        // Whether a list is still open.
        internal static bool IsHeld(CalendarList list) => open.Contains(list);

        // One index per folder the app knows.
        public static ReadOnlySpan<ListIndex> found => CollectionsMarshal.AsSpan(indexes);

        #region ---- showing ----
        // A calendar shows from now on. The accent colours a note's tasks when its list has no colour.
        public static void Open(Vector3 color)
        {
            if (views++ > 0) return;

            accent = color;
            sweptDay = clock().Date;
            wantedFrom = DateOnly.FromDateTime(sweptDay).AddDays(-wantedDays);
            wantedTo = DateOnly.FromDateTime(sweptDay).AddDays(wantedDays);
            Gather();
            Sync();
            outside?.Refresh(true);
        }

        public static void Close()
        {
            if (views == 0 || --views > 0) return;

            for (int i = open.Count - 1; i >= 0; i--) Drop(i);
        }

        // Opens the lists again in another accent, for the notes with no colour of their own.
        public static void SetAccent(Vector3 color)
        {
            if (views == 0 || color == accent) return;

            accent = color;
            for (int i = open.Count - 1; i >= 0; i--) Drop(i);
            Sync();
            Raise();
        }

        // Follows the folders and the day; called every tick by the calendars that show.
        public static void Refresh()
        {
            if (views == 0) return;

            outside?.Refresh(false);
            DateTime day = clock().Date;
            if (day != sweptDay)
            {
                sweptDay = day;
                for (int i = 0; i < open.Count; i++) open[i].tasks.Sweep();
                Raise();
            }

            if (Environment.TickCount64 - refreshedAt >= refreshMs && Gather()) IndexChanged();
            for (int i = 0; i < indexes.Count; i++)
            {
                if (!indexes[i].isWaiting) continue;

                WorkScheduler.RequestFrameAt(Engine.totalTime + (refreshedAt + refreshMs - Environment.TickCount64) / 1000.0);
                return;
            }
        }

        // One raise for all that changes in a tick.
        private static void Raise()
        {
            if (isRaising) return;
            isRaising = true;
            Engine.Post(raiseNow);
        }

        private static void RaiseNow()
        {
            isRaising = false;
            changed?.Invoke();
        }
        #endregion

        #region ---- outside calendars ----
        // how far round a day looked at outside calendars are laid out: past a month grid and the next one
        private const int wantedDays = 62;

        private static readonly Action outsideChanged = OutsideChanged;

        // the local days they are laid out for, the last one exclusive; wider with every day looked at
        private static DateOnly wantedFrom;
        private static DateOnly wantedTo;

        // Where calendars that are no file come from; none until the app sets it.
        public static IOutsideSource? outside
        {
            get => field;
            set
            {
                if (field != null) field.changed -= outsideChanged;
                field = value;
                if (field != null) field.changed += outsideChanged;
                OutsideChanged();
            }
        }

        // Lays the outside calendars out for the days round one too; called by a view before it reads what is shown.
        public static void Want(DateOnly day)
        {
            if (views == 0) return;

            DateOnly from = day.AddDays(-wantedDays);
            DateOnly to = day.AddDays(wantedDays);
            if (from >= wantedFrom && to <= wantedTo) return;

            if (from < wantedFrom) wantedFrom = from;
            if (to > wantedTo) wantedTo = to;
            for (int i = 0; i < open.Count; i++) open[i].outside?.Build(wantedFrom, wantedTo);
        }

        public static void Tick(OutsideCalendar calendar, bool isTicked)
        {
            if (calendar.isTicked == isTicked) return;

            SettingsRegistry.Get<OutsideTicks>().Set(calendar.key, isTicked);
            SettingsRegistry.SaveAll();
            IndexChanged();
        }

        private static void OutsideChanged()
        {
            if (views == 0) return;

            for (int i = open.Count - 1; i >= 0; i--)
                if (open[i].outside != null) Drop(i);
            Sync();
            Raise();
        }

        // Opens the ticked outside calendars after the lists, and closes the others.
        private static void SyncOutside(int lists)
        {
            OutsideCalendar[] calendars = outside?.calendars ?? Array.Empty<OutsideCalendar>();
            int count = lists;
            for (int i = 0; i < calendars.Length; i++)
            {
                if (!calendars[i].isTicked) continue;

                int at = count;
                while (at < open.Count && open[at].outside != calendars[i]) at++;
                CalendarList list;
                if (at < open.Count)
                {
                    list = open[at];
                    open.RemoveAt(at);
                }
                else
                {
                    list = new CalendarList(calendars[i]);
                    calendars[i].Build(wantedFrom, wantedTo);
                }
                open.Insert(count++, list);
            }
            for (int i = open.Count - 1; i >= count; i--) Drop(i);
        }
        #endregion

        #region ---- finding ----
        // Matches the indexes to the known folders and lets each look for changes; true when a folder came or went.
        private static bool Gather()
        {
            refreshedAt = Environment.TickCount64;
            CalendarFolder[] given = folders?.Invoke() ?? Array.Empty<CalendarFolder>();
            if (!ReferenceEquals(given, known))
            {
                known = given;
                knownRoots = new string[given.Length];
                for (int i = 0; i < given.Length; i++) knownRoots[i] = Path.TrimEndingDirectorySeparator(Path.GetFullPath(given[i].path));
            }
            bool isChanged = false;
            for (int i = indexes.Count - 1; i >= 0; i--)
            {
                if (IsKnown(indexes[i].root)) continue;

                indexes[i].Dispose();
                indexes.RemoveAt(i);
                isChanged = true;
            }
            for (int i = 0; i < known.Length; i++)
            {
                string root = knownRoots[i];
                if (IndexAt(root) != null || !Directory.Exists(root)) continue;

                ListIndex index = new ListIndex(root, known[i].name);
                index.changed += indexChanged;
                indexes.Add(index);
                isChanged = true;
            }
            for (int i = 0; i < indexes.Count; i++) indexes[i].Refresh();
            return isChanged;
        }

        private static bool IsKnown(string root)
        {
            if (!Directory.Exists(root)) return false;
            for (int i = 0; i < knownRoots.Length; i++)
                if (IsSame(knownRoots[i], root)) return true;
            return false;
        }

        private static ListIndex? IndexAt(string root)
        {
            for (int i = 0; i < indexes.Count; i++)
                if (IsSame(indexes[i].root, root)) return indexes[i];
            return null;
        }

        private static bool IsSame(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // The deepest known folder a file is in, which is the one its list belongs to; null outside them all.
        public static ListIndex? FolderOf(string path)
        {
            ListIndex? best = null;
            for (int i = 0; i < indexes.Count; i++)
            {
                string root = indexes[i].root;
                if (IsInside(path, root) && (best == null || root.Length > best.root.Length)) best = indexes[i];
            }
            return best;
        }

        private static bool IsInside(string path, string root) =>
            path.Length > root.Length && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && (path[root.Length] == Path.DirectorySeparatorChar || Path.EndsInDirectorySeparator(root));

        private static void IndexChanged()
        {
            if (views == 0) return;

            Sync();
            Raise();
        }
        #endregion

        #region ---- ticked lists ----
        public static bool IsTicked(string path) => SettingsRegistry.Get<CalendarLists>().IndexOf(path) >= 0;

        // Ticks a list, last in rank, or unticks it.
        public static void Tick(string path, bool isTicked)
        {
            CalendarLists ticked = SettingsRegistry.Get<CalendarLists>();
            int at = ticked.IndexOf(path);
            if (at >= 0 == isTicked) return;

            if (isTicked)
            {
                ticked.entries.Add(new CalendarEntry { path = path });
                GroupByFolder(ticked.entries);
            }
            else ticked.entries.RemoveAt(at);
            SettingsRegistry.SaveAll();
            IndexChanged();
        }

        // The list new tasks go into: the picked one while it is shown and can be written, else the first that can.
        public static CalendarList? target
        {
            get
            {
                string path = SettingsRegistry.Get<CalendarLists>().newTasks;
                CalendarList? first = null;
                for (int i = 0; i < open.Count; i++)
                {
                    if (!open[i].isShown || !open[i].tasks.isWritable) continue;
                    if (IsSame(open[i].path, path)) return open[i];
                    first ??= open[i];
                }
                return first;
            }
        }

        public static void SetTarget(string path)
        {
            SettingsRegistry.Get<CalendarLists>().newTasks = path;
            SettingsRegistry.SaveAll();
            Raise();
        }

        public static CalendarSpan span
        {
            get => SettingsRegistry.Get<CalendarLists>().span;
            set
            {
                if (span == value) return;
                SettingsRegistry.Get<CalendarLists>().span = value;
                SettingsRegistry.SaveAll();
            }
        }

        public static void SetWidths(float lists, float day)
        {
            CalendarLists settings = SettingsRegistry.Get<CalendarLists>();
            if (settings.listsWidth == lists && settings.dayWidth == day) return;
            settings.listsWidth = lists;
            settings.dayWidth = day;
            SettingsRegistry.SaveAll();
        }
        #endregion

        #region ---- rank ----
        // Ranks a ticked list before another of its folder, or last in the folder when that is null.
        public static void Move(string path, string? before)
        {
            CalendarLists ticked = SettingsRegistry.Get<CalendarLists>();
            int at = ticked.IndexOf(path);
            if (at < 0 || before != null && (IsSame(path, before) || ticked.IndexOf(before) < 0 || FolderOf(before) != FolderOf(path))) return;

            CalendarEntry entry = ticked.entries[at];
            ticked.entries.RemoveAt(at);
            GroupByFolder(ticked.entries);
            int to = before != null ? ticked.IndexOf(before) : AfterFolder(ticked.entries, FolderOf(path), at);
            ticked.entries.Insert(to, entry);
            SettingsRegistry.SaveAll();
            IndexChanged();
        }

        // Ranks a folder's ticked lists before another folder's, or last when that is null.
        public static void MoveFolder(ListIndex folder, ListIndex? before)
        {
            if (folder == before) return;

            List<CalendarEntry> entries = SettingsRegistry.Get<CalendarLists>().entries;
            GroupByFolder(entries);
            int first = FirstOf(entries, folder);
            if (first < 0 || before != null && FirstOf(entries, before) < 0) return;

            int end = AfterFolder(entries, folder, first);
            List<CalendarEntry> moved = entries.GetRange(first, end - first);
            entries.RemoveRange(first, end - first);
            entries.InsertRange(before != null ? FirstOf(entries, before) : entries.Count, moved);
            SettingsRegistry.SaveAll();
            IndexChanged();
        }

        // The known folders in rank order: by their first ticked list, then those with none.
        public static void Ranked(List<ListIndex> into)
        {
            into.Clear();
            List<CalendarEntry> entries = SettingsRegistry.Get<CalendarLists>().entries;
            for (int i = 0; i < entries.Count; i++)
                if (FolderOf(entries[i].path) is ListIndex folder && !into.Contains(folder)) into.Add(folder);
            for (int i = 0; i < indexes.Count; i++)
                if (!into.Contains(indexes[i])) into.Add(indexes[i]);
        }

        private static int FirstOf(List<CalendarEntry> entries, ListIndex folder)
        {
            for (int i = 0; i < entries.Count; i++)
                if (FolderOf(entries[i].path) == folder) return i;
            return -1;
        }

        // The place after a folder's last entry, or a place given for when it has none.
        private static int AfterFolder(List<CalendarEntry> entries, ListIndex? folder, int otherwise)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
                if (FolderOf(entries[i].path) == folder) return i + 1;
            return otherwise;
        }

        // Puts the lists of a folder one after another.
        private static void GroupByFolder(List<CalendarEntry> entries)
        {
            ListIndex?[] folderOf = new ListIndex?[entries.Count];
            for (int i = 0; i < folderOf.Length; i++) folderOf[i] = FolderOf(entries[i].path) ?? (i > 0 ? folderOf[i - 1] : null);

            CalendarEntry[] was = entries.ToArray();
            bool[] isTaken = new bool[was.Length];
            entries.Clear();
            for (int i = 0; i < was.Length; i++)
            {
                if (isTaken[i]) continue;
                for (int k = i; k < was.Length; k++)
                {
                    if (isTaken[k] || folderOf[k] != folderOf[i]) continue;
                    isTaken[k] = true;
                    entries.Add(was[k]);
                }
            }
        }
        #endregion

        #region ---- following files ----

        // Lets go of a file about to be renamed or deleted; what is not saved yet is written first.
        public static void Release(string path)
        {
            for (int i = open.Count - 1; i >= 0; i--)
                if (IsSame(open[i].path, path)) Drop(i);
        }

        // Lets go of every file in a folder about to be locked.
        public static void ReleaseFolder(string folder)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            for (int i = open.Count - 1; i >= 0; i--)
                if (IsInside(open[i].path, root)) Drop(i);
            Raise();
        }

        // A renamed file keeps its tick and its rank.
        public static void Renamed(string from, string to)
        {
            CalendarLists ticked = SettingsRegistry.Get<CalendarLists>();
            CalendarEntry? entry = ticked.IndexOf(from) is int at and >= 0 ? ticked.entries[at] : null;
            bool isTarget = IsSame(ticked.newTasks, from);
            int removed = ticked.entries.RemoveAll(other => other != entry && IsSame(other.path, to));
            if (entry == null && !isTarget && removed == 0) return;

            if (entry != null) entry.path = to;
            if (isTarget) ticked.newTasks = to;
            SettingsRegistry.SaveAll();
            IndexChanged();
        }

        // Opens the ticked lists that can be read, closes the others and puts them in rank order.
        private static void Sync()
        {
            CalendarLists ticked = SettingsRegistry.Get<CalendarLists>();
            for (int i = open.Count - 1; i >= 0; i--)
                if (open[i].outside == null && (ticked.IndexOf(open[i].path) < 0 || !CanShow(open[i].path))) Drop(i);

            int count = 0;
            for (int i = 0; i < ticked.entries.Count; i++)
            {
                string path = ticked.entries[i].path;
                if (ticked.IndexOf(path) != i) continue;
                int at = count;
                while (at < open.Count && !IsSame(open[at].path, path)) at++;

                CalendarList? list = at < open.Count ? open[at] : CanShow(path) ? TryOpen(path) : null;
                if (list == null) continue;

                if (at < open.Count)
                {
                    open.RemoveAt(at);
                    list.tasks.FollowFile();
                }
                open.Insert(count++, list);
            }
            SyncOutside(count);
        }

        private static bool CanShow(string path) => FolderOf(path) != null && File.Exists(path) && !VaultLock.Refuses(path);

        private static CalendarList? TryOpen(string path)
        {
            try
            {
                CalendarList list = new CalendarList(path, TaskList.Open(path, accent));
                list.tasks.document.changed += tasksChanged;
                return list;
            }
            catch (LockedFileException)
            {
                return null;
            }
            catch (Exception e)
            {
                Log.Warn($"The list '{path}' could not be opened: {e.Message}");
                return null;
            }
        }

        private static void Drop(int at)
        {
            CalendarList list = open[at];
            open.RemoveAt(at);
            list.tasks.document.changed -= tasksChanged;
            list.tasks.Dispose();
        }
        #endregion
    }
}
