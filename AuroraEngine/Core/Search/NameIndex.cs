using ArctisAurora.Core.Diagnostics;
using System.IO.Enumeration;

namespace ArctisAurora.Core.Search
{
    // A file or folder found by its name; the lowest score is the closest.
    public readonly struct NameHit
    {
        public readonly string path;
        public readonly string name;
        public readonly string root;
        public readonly bool isFolder;
        public readonly int score;

        internal NameHit(string root, in NameIndex.Entry entry, int score)
        {
            this.root = root;
            path = entry.path;
            name = entry.name;
            isFolder = entry.isFolder;
            this.score = score;
        }

        internal bool IsCloserThan(in NameHit other)
        {
            if (score != other.score) return score < other.score;

            int order = string.Compare(name, other.name, StringComparison.OrdinalIgnoreCase);
            return order != 0 ? order < 0 : string.CompareOrdinal(path, other.path) < 0;
        }
    }

    // The names of one folder's files and folders, read in the background and again once something changed on disk.
    public sealed class NameIndex : IDisposable
    {
        internal readonly struct Entry
        {
            public readonly string path;
            public readonly string name;
            public readonly string folded;
            public readonly bool isFolder;

            // a file's length and write time
            public readonly long size;
            public readonly long ticks;

            public Entry(string path, string name, bool isFolder, long size, long ticks)
            {
                this.path = path;
                this.name = name;
                this.isFolder = isFolder;
                this.size = size;
                this.ticks = ticks;
                folded = TextFolder.Fold(name);
            }
        }

        private static readonly LogChannel Log = LogChannel.For("Search");

        // folders inside one another, against a link that leads back up
        private const int maxDepth = 64;

        // what a hit's score adds up from
        private const int spellingStep = 4;
        private const int partStep = 2;
        private const int insideStep = 1;

        public readonly string root;

        // Raised on the scanning thread once the names were read.
        public event Action? changed;

        // a file's shown name, or null to leave it out
        private readonly Func<string, string?> nameOf;
        private readonly FileSystemWatcher watcher;

        private static readonly Entry[] none = Array.Empty<Entry>();
        private Entry[] entries = none;
        private volatile bool isStale = true;
        private int scanning;

        // Whether the names are being read now; changed is raised once they were.
        public bool isReading => Volatile.Read(ref scanning) != 0;

        internal Entry[] all => Volatile.Read(ref entries);

        public NameIndex(string root, Func<string, string?> nameOf)
        {
            this.root = root;
            this.nameOf = nameOf;
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
            };
            watcher.Created += OnDiskChanged;
            watcher.Deleted += OnDiskChanged;
            watcher.Renamed += OnDiskChanged;
            watcher.Error += (_, _) => isStale = true;
            watcher.EnableRaisingEvents = true;
        }

        public void Dispose() => watcher.Dispose();

        private void OnDiskChanged(object sender, FileSystemEventArgs e)
        {
            if (IsListed(e.Name) || e is RenamedEventArgs renamed && IsListed(renamed.OldName)) isStale = true;
        }

        private static bool IsListed(string? name) => name == null || !name.StartsWith('.');

        #region ---- reading ----
        // Starts reading the names again when something changed since they were read.
        public void Refresh()
        {
            if (!isStale || Interlocked.Exchange(ref scanning, 1) != 0) return;

            Task.Run(Scan);
        }

        // Reads the names on this thread, with every file's length and write time as they are now.
        internal void ReadNow()
        {
            while (Interlocked.Exchange(ref scanning, 1) != 0) Thread.Sleep(1);
            Scan();
        }

        // Names to go by until the folder was read for the first time.
        internal void Seed(Entry[] known) => Interlocked.CompareExchange(ref entries, known, none);

        private void Scan()
        {
            bool isNews = isStale;
            isStale = false;
            try
            {
                Volatile.Write(ref entries, Read());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                isStale = true;
                Log.Warn($"the names in '{root}' could not be read: {e.Message}");
            }
            Volatile.Write(ref scanning, 0);
            if (isNews) changed?.Invoke();
        }

        // Every file with a name and every folder, but for folders starting with a dot and what is in them.
        private Entry[] Read()
        {
            EnumerationOptions options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                MaxRecursionDepth = maxDepth
            };
            FileSystemEnumerable<(string path, bool isFolder, long size, long ticks)> found = new FileSystemEnumerable<(string path, bool isFolder, long size, long ticks)>(root,
                static (ref FileSystemEntry entry) => (entry.ToSpecifiedFullPath(), entry.IsDirectory, entry.IsDirectory ? 0 : entry.Length, entry.LastWriteTimeUtc.UtcTicks), options)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => !IsDotFolder(ref entry),
                ShouldRecursePredicate = static (ref FileSystemEntry entry) => !IsDotFolder(ref entry)
            };

            List<Entry> read = new List<Entry>(Math.Max(entries.Length, 256));
            foreach ((string path, bool isFolder, long size, long ticks) in found)
                if ((isFolder ? Path.GetFileName(path) : nameOf(path)) is string name) read.Add(new Entry(path, name, isFolder, size, ticks));
            return read.ToArray();
        }

        private static bool IsDotFolder(ref FileSystemEntry entry) => entry.IsDirectory && entry.FileName.StartsWith(".");
        #endregion

        #region ---- finding ----
        // Puts the names matching the query among the closest already in best, up to its length.
        public void Find(string query, HashSet<string> skipped, Span<NameHit> best, ref int count)
        {
            string folded = TextFolder.Fold(query);
            Entry[] entries = Volatile.Read(ref this.entries);
            for (int i = 0; i < entries.Length; i++)
            {
                ref readonly Entry entry = ref entries[i];
                int score = Score(entry.name, entry.folded, query, folded);
                if (score < 0) continue;

                NameHit hit = new NameHit(root, in entry, score);
                if (count == best.Length && !hit.IsCloserThan(in best[count - 1])) continue;
                if (skipped.Contains(entry.path) || IsHeld(best[..count], entry.path)) continue;

                if (count < best.Length) count++;
                int at = count - 1;
                for (; at > 0 && hit.IsCloserThan(in best[at - 1]); at--) best[at] = best[at - 1];
                best[at] = hit;
            }
        }

        private static bool IsHeld(ReadOnlySpan<NameHit> hits, string path)
        {
            for (int i = 0; i < hits.Length; i++)
                if (hits[i].path == path) return true;
            return false;
        }

        // How far a name is from the query, or -1 when it does not hold it: spelling, then whole words, then its start.
        internal static int Score(string name, string foldedName, string query, string foldedQuery)
        {
            int at = foldedQuery.Length == 0 ? -1 : foldedName.IndexOf(foldedQuery, StringComparison.Ordinal);
            if (at < 0) return -1;

            int spelling = name.Contains(query, StringComparison.Ordinal) ? 0 : name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
            int start = at == 0 ? 0 : insideStep;
            for (; at >= 0; at = foldedName.IndexOf(foldedQuery, at + 1, StringComparison.Ordinal))
                if (TextQuery.IsWholeWord(foldedName, at, at + foldedQuery.Length)) return spelling * spellingStep + start;

            return spelling * spellingStep + partStep + start;
        }
        #endregion
    }
}
