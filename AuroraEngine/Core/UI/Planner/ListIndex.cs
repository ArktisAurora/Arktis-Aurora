using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.EngineWork;
using System.IO.Enumeration;

namespace ArctisAurora.Core.UI.Planner
{
    // A planner, or a note marked as a list, found in a folder, with its settings as last read from the file.
    public readonly record struct FoundList(string path, string name, bool isPlanner, NoteListSettings settings);

    // The lists of one folder, read in the background and again once something changed on disk. Asked on the main thread.
    public sealed class ListIndex : IDisposable
    {
        private readonly record struct Known(DateTime written, bool isList, NoteListSettings settings);

        private static readonly LogChannel Log = LogChannel.For("Planner");

        // folders inside one another, against a link that leads back up
        private const int maxDepth = 64;

        // the least time between two readings
        private const int restMs = 1000;

        public readonly string root;
        public readonly string name;

        public FoundList[] lists { get; private set; } = Array.Empty<FoundList>();

        // Whether the folder was read at least once.
        public bool isRead { get; private set; }

        // Raised on the main thread each time the folder was read.
        public event Action? changed;

        // Whether something changed that no reading has taken up yet.
        internal bool isWaiting => isStale && !isReading;

        private static readonly Action wake = static () => { };

        private readonly FileSystemWatcher watcher;
        private readonly string probe;
        private volatile bool isStale = true;
        private bool isReading;
        private bool isClosed;
        private long readAt = -restMs;

        // the vault's key at the last reading, and whether the folder was locked then
        private byte[]? key;
        private bool wasLocked;

        // what was read of each file and when it was written then; the reading thread's while it reads
        private Dictionary<string, Known> known = new Dictionary<string, Known>(StringComparer.OrdinalIgnoreCase);

        public ListIndex(string root, string name)
        {
            this.root = root;
            this.name = name;
            probe = Path.Combine(root, "_");
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };
            watcher.Created += OnDiskChanged;
            watcher.Deleted += OnDiskChanged;
            watcher.Renamed += OnDiskChanged;
            watcher.Changed += OnFileWritten;
            watcher.Error += (_, _) => MarkStale();
            watcher.EnableRaisingEvents = true;
        }

        public void Dispose()
        {
            isClosed = true;
            watcher.Dispose();
        }

        private void OnDiskChanged(object sender, FileSystemEventArgs e) => MarkStale();

        private void OnFileWritten(object sender, FileSystemEventArgs e)
        {
            if (CanBeList(FileTypes.KindOf(e.FullPath))) MarkStale();
        }

        // Wakes an idle app, whose calendars then look at the folder.
        private void MarkStale()
        {
            if (isStale) return;
            isStale = true;
            Engine.Post(wake);
        }

        private static bool CanBeList(FileKind? kind) => kind is FileKind.Planner or FileKind.Note or FileKind.Markdown;

        #region ---- reading ----
        // Starts reading the folder again when something in it, or its lock, changed since it was read.
        public void Refresh()
        {
            if (isReading || isClosed) return;

            byte[]? now = VaultLock.KeyFor(probe);
            bool isLocked = VaultLock.Refuses(probe);
            if (!ReferenceEquals(now, key) || isLocked != wasLocked)
            {
                key = now;
                wasLocked = isLocked;
                known.Clear();
                isStale = true;
            }
            if (!isStale || Environment.TickCount64 - readAt < restMs) return;

            isStale = false;
            isReading = true;
            Task.Run(() =>
            {
                FoundList[]? found = isLocked ? Array.Empty<FoundList>() : Read();
                Engine.Post(() => Take(found));
            });
        }

        // Null keeps the lists read before.
        private void Take(FoundList[]? found)
        {
            isReading = false;
            readAt = Environment.TickCount64;
            if (isClosed) return;

            if (found != null) lists = found;
            isRead = true;
            changed?.Invoke();
        }

        private FoundList[]? Read()
        {
            EnumerationOptions options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                MaxRecursionDepth = maxDepth
            };
            List<FoundList> found = new List<FoundList>(32);
            Dictionary<string, Known> next = new Dictionary<string, Known>(known.Count, StringComparer.OrdinalIgnoreCase);
            try
            {
                FileSystemEnumerable<(string path, DateTime written)> files = new FileSystemEnumerable<(string path, DateTime written)>(root,
                    static (ref FileSystemEntry entry) => (entry.ToSpecifiedFullPath(), entry.LastWriteTimeUtc.UtcDateTime), options)
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
                    ShouldRecursePredicate = static (ref FileSystemEntry entry) => !entry.FileName.StartsWith(".") && !VaultLock.HasLock(entry.ToFullPath())
                };
                foreach ((string path, DateTime written) in files)
                {
                    FileKind? kind = FileTypes.KindOf(path);
                    if (!CanBeList(kind)) continue;

                    if (!known.TryGetValue(path, out Known last) || last.written != written) last = ReadFile(path, written, last);
                    next[path] = last;
                    if (last.isList) found.Add(new FoundList(path, LinksPanelControl.NameOf(path), kind == FileKind.Planner, last.settings));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                isStale = true;
                Log.Warn($"the lists in '{root}' could not be read: {e.Message}");
                return null;
            }

            known = next;
            found.Sort(static (a, b) => string.Compare(a.path, b.path, StringComparison.OrdinalIgnoreCase));
            return found.ToArray();
        }

        // A file with a password of its own, or one that is broken, is no list; one in use stays what it was and is read again.
        private Known ReadFile(string path, DateTime written, in Known last)
        {
            try
            {
                DocumentHead head = DocumentHead.Read(path, VaultLock.KeyFor(path), 1);
                NoteListSettings settings = head.planner?.list ?? head.note?.list ?? default;
                return new Known(written, head.planner != null || settings.isList, settings);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                isStale = true;
                return last with { written = default };
            }
            catch (Exception)
            {
                return new Known(written, false, default);
            }
        }
        #endregion
    }
}
