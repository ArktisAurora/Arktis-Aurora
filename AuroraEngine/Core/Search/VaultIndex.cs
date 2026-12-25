using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI.Search;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.EngineWork;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ArctisAurora.Core.Search
{
    // An index as a query reads it; what comes later is another one.
    internal sealed class IndexView
    {
        internal readonly IndexFile file;
        internal readonly IndexSegment[] segments;

        internal IndexView(IndexFile file, IndexSegment[] segments)
        {
            this.file = file;
            this.segments = segments;
        }
    }

    // The text and names of one vault's files, kept in <vault>/.aurora/Search.<owner>.index and brought up to date by a
    // thread of its own. Nothing under a lock or a password is in it.
    public sealed class VaultIndex
    {
        private readonly record struct Known(long size, long ticks, IndexSegment segment, int file);

        private static readonly LogChannel Log = LogChannel.For("Search");

        private const string filePrefix = "Search.";
        private const string fileSuffix = ".index";
        private const string newSuffix = ".new";
        private const string ignored = "Search.*.index";

        // the last page of an index: this, a count, then a row per segment
        private const ulong rootMagic = 0x544F_4F52_4B52_4100;
        private const int rootRowsAt = 16;

        // text in a segment: the first ones small so that they can be searched soon
        private const int firstText = 1024 * 1024;
        private const int mostText = 16 * 1024 * 1024;

        // segments a quarter full or less that are put together once there are this many
        private const int mostSmall = 8;

        // a write is read once nothing was written for a while, or at the latest after a longer one
        internal static int restMs = 2000;
        private const int longestRestMs = 30000;
        private const int openMs = 2000;
        private const int tellMs = 500;

        // where each index's key is kept; null keeps every index in memory
        internal static string? keyFolder;

        // Has indexes written to their vaults, their keys kept in a folder; under test they stay in memory.
        public static void KeepOnDisk(string folder)
        {
            if (!TestRunner.active) keyFolder = folder;
        }

        // goes up whenever an index holds something else than before or is further on
        private static int revision;
        internal static int Revision => Volatile.Read(ref revision);

        private static readonly Action idle = static () => { };

        // Has the search panels ask for the open vaults again.
        public static void VaultsChanged()
        {
            Interlocked.Increment(ref revision);
            Engine.Post(idle);
        }

        private static readonly Dictionary<string, VaultIndex> open = new Dictionary<string, VaultIndex>(StringComparer.OrdinalIgnoreCase);

        public readonly string root;
        public readonly NameIndex names;

        // files the vault has and how many of them are in the index
        public int total { get; private set; }
        public int done { get; private set; }

        // files read since it was opened
        internal int reads { get; private set; }

        // Whether everything in the vault was read since the last change to it.
        public bool isCurrent => isUpToDate && !isDirty;

        internal IndexView? view => Volatile.Read(ref shown);

        // files no name may be shown of, and the folders with a lock of their own
        private HashSet<string>? shut;
        private List<string> shutFolders = new List<string>();

        private readonly string prefix;
        private readonly FileSystemWatcher watcher;
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private volatile bool isClosed;
        private volatile bool isLocked;
        private volatile bool isDamaged;
        private volatile bool isDeaf;
        private volatile bool isDirty = true;
        private volatile bool isUpToDate;
        private long dirtyAt;

        // the worker's own
        private IndexFile file = null!;
        private IndexView? shown;
        private readonly IndexBuilder builder = new IndexBuilder();
        private readonly Dictionary<string, Known> known = new Dictionary<string, Known>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (long size, long ticks)> passedOver = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        private int nextText = firstText;
        private long toldAt;

        #region ---- open indexes ----
        // The index of a vault, started when it is not open yet. Main thread.
        public static VaultIndex Open(string root, Func<string, string?> nameOf)
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!open.TryGetValue(root, out VaultIndex? index)) open[root] = index = new VaultIndex(root, nameOf);
            return index;
        }

        public static VaultIndex? Find(string root) => open.TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), out VaultIndex? index) ? index : null;

        // Closes every index but those of the vaults given.
        public static void CloseOthers(HashSet<string> roots)
        {
            foreach (string root in open.Keys)
                if (!roots.Contains(root)) Close(root);
        }

        public static void Close(string root)
        {
            if (!open.Remove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), out VaultIndex? index)) return;

            index.isClosed = true;
            index.watcher.Dispose();
            index.names.Dispose();
            index.wake.Set();
            VaultsChanged();
        }

        // Closes the index of a vault that is being locked and deletes everything written of it.
        internal static void Lock(string root)
        {
            if (Find(root) is VaultIndex index)
            {
                index.isLocked = true;
                Close(root);
                return;
            }
            DeleteFiles(root);
        }

        private static void DeleteFiles(string root)
        {
            string folder = Path.Combine(root, VaultLock.folderName);
            if (!Directory.Exists(folder)) return;

            foreach (string path in Directory.GetFiles(folder, ignored + "*"))
                try
                {
                    if (keyFolder != null && IndexFile.IdOf(path) is Guid id) IndexKey.Delete(keyFolder, id);
                    File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"the search index '{path}' of a locked vault could not be deleted: {e.Message}");
                }
        }
        #endregion

        private VaultIndex(string root, Func<string, string?> nameOf)
        {
            this.root = root;
            prefix = root + Path.DirectorySeparatorChar;
            names = new NameIndex(root, nameOf);
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Created += OnDiskChanged;
            watcher.Deleted += OnDiskChanged;
            watcher.Renamed += OnDiskChanged;
            watcher.Changed += OnDiskChanged;
            watcher.Error += (_, _) =>
            {
                isDeaf = true;
                MarkDirty();
            };
            watcher.EnableRaisingEvents = true;
            new Thread(() => Work(nameOf)) { IsBackground = true, Name = "Search index", Priority = ThreadPriority.BelowNormal }.Start();
        }

        private void OnDiskChanged(object sender, FileSystemEventArgs e)
        {
            if (e.Name != null && (e.Name.StartsWith('.') || e.Name.Contains(Path.DirectorySeparatorChar + "."))) return;
            MarkDirty();
        }

        private void MarkDirty()
        {
            Volatile.Write(ref dirtyAt, Environment.TickCount64);
            isDirty = true;
            wake.Set();
        }

        // Whether a file is under a password or a lock, or cannot be read. From any thread.
        internal bool IsShut(string path)
        {
            if (Volatile.Read(ref shut) is not HashSet<string> known)
            {
                try
                {
                    return VaultLock.Refuses(path) || EncryptedFile.IsEncrypted(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return true;
                }
            }
            return known.Contains(path[prefix.Length..]) || IsUnder(Volatile.Read(ref shutFolders), path);
        }

        // Has the index built anew after a page of it could not be read.
        internal void Damaged()
        {
            isDamaged = true;
            wake.Set();
        }

        #region ---- working ----
        private void Work(Func<string, string?> nameOf)
        {
            try
            {
                Start(nameOf);
                while (!isClosed)
                {
                    if (isDamaged) Rebuild();
                    if (isDirty)
                    {
                        isDirty = false;
                        if (isDeaf) Listen();
                        names.ReadNow();
                        Update();
                    }
                    if (!isDirty && !isDamaged && !isClosed) wake.WaitOne();
                    Rest();
                }
            }
            catch (InvalidDataException) when (!isClosed && file != null)
            {
                isDamaged = true;
                Work(nameOf);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && !isClosed && file?.path != null)
            {
                Log.Warn($"the search index of '{root}' can no longer be written and is kept in memory: {e.Message}");
                file.Dispose();
                file = new IndexFile();
                Rebuild();
                Work(nameOf);
                return;
            }
            catch (Exception e)
            {
                Log.Error($"the search index of '{root}' stopped: {e}");
            }
            file?.Dispose();
            if (isLocked) DeleteFiles(root);
        }

        // Watches the vault again after the watcher gave up.
        private void Listen()
        {
            try
            {
                isDeaf = false;
                watcher.EnableRaisingEvents = false;
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) when (e is IOException or ArgumentException or ObjectDisposedException)
            {
                Log.Warn($"'{root}' can no longer be watched, so changes made by other programs are not searched: {e.Message}");
            }
        }

        // Waits until the vault was left alone for a while.
        private void Rest()
        {
            long from = Environment.TickCount64;
            while (isDirty && !isClosed)
            {
                long now = Environment.TickCount64;
                long left = Math.Min(Volatile.Read(ref dirtyAt) + restMs, from + longestRestMs) - now;
                if (left <= 0) return;
                wake.WaitOne((int)left);
            }
        }

        private void Start(Func<string, string?> nameOf)
        {
            if (file != null) return;

            file = OpenFile();
            if (ReadRoot() is not IndexSegment[] segments)
            {
                Rebuild();
                return;
            }

            for (int i = 0; i < segments.Length; i++) Take(segments[i]);
            Volatile.Write(ref shown, new IndexView(file, segments));
            done = total = known.Count;

            NameIndex.Entry[] kept = new NameIndex.Entry[known.Count];
            int count = 0;
            foreach ((string path, Known of) in known)
                if (nameOf(prefix + path) is string name) kept[count++] = new NameIndex.Entry(prefix + path, name, false, of.size, of.ticks);
            names.Seed(kept.AsSpan(0, count).ToArray());
            Tell(true);
        }

        // Has the search panels look again.
        private void Tell(bool isNow)
        {
            long now = Environment.TickCount64;
            if (isClosed || !isNow && now - toldAt < tellMs) return;

            toldAt = now;
            VaultsChanged();
        }
        #endregion

        #region ---- the file ----
        private IndexFile OpenFile()
        {
            if (keyFolder == null) return new IndexFile();
            if (!IndexKey.CanKeep)
            {
                Log.Warn($"this machine has nowhere safe for a search index's key, so the index of '{root}' is built again each time");
                return new IndexFile();
            }

            string folder = Path.Combine(root, VaultLock.folderName);
            string path = Path.Combine(folder, filePrefix + IndexKey.Owner() + fileSuffix);
            long until = Environment.TickCount64 + openMs;
            while (true)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    KeepOut(folder);
                    File.Delete(path + newSuffix);
                    if (File.Exists(path))
                    {
                        if (IndexFile.IdOf(path) is Guid id)
                        {
                            if (IndexKey.Find(keyFolder, id) is byte[] key) return IndexFile.Open(path, id, key);
                            Log.Warn($"the key of the search index of '{root}' is gone, so the index is built again");
                        }
                        File.Delete(path);
                    }
                    return CreateFile(path);
                }
                catch (IOException) when (Environment.TickCount64 < until && !isClosed)
                {
                    Thread.Sleep(50);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"the search index of '{root}' cannot be written and is kept in memory: {e.Message}");
                    return new IndexFile();
                }
            }
        }

        private static IndexFile CreateFile(string path)
        {
            Guid id = Guid.NewGuid();
            IndexFile created = IndexFile.Create(path, id, IndexKey.Create(keyFolder!, id));
            KeepOffDropbox(path);
            return created;
        }

        // Has git leave the index out.
        private static void KeepOut(string folder)
        {
            string path = Path.Combine(folder, ".gitignore");
            string text = File.Exists(path) ? File.ReadAllText(path) : "";
            if (text.Contains(ignored)) return;
            File.WriteAllText(path, text.Length == 0 || text.EndsWith('\n') ? text + ignored + "\n" : text + "\n" + ignored + "\n");
        }

        private static void KeepOffDropbox(string path)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                File.WriteAllText(path + ":com.dropbox.ignored", "1");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                Log.Debug($"'{path}' takes no mark for Dropbox: {e.Message}");
            }
        }

        // The segments the last whole root page lists; null for a file that has none.
        private IndexSegment[]? ReadRoot()
        {
            byte[] page = new byte[IndexFile.pageSize];
            for (int last = file.pageCount - 1; last >= 0; last--)
            {
                try
                {
                    file.Read((long)last * IndexFile.pageSize, page);
                }
                catch (InvalidDataException)
                {
                    continue;
                }
                if (BitConverter.ToUInt64(page) != rootMagic) continue;

                if (last < file.pageCount - 1) file.CutTo(last + 1);
                IndexSegment[] segments = new IndexSegment[BitConverter.ToInt32(page, 8)];
                ReadOnlySpan<SegmentRow> rows = MemoryMarshal.Cast<byte, SegmentRow>(page.AsSpan(rootRowsAt));
                for (int i = 0; i < segments.Length; i++) segments[i] = new IndexSegment(file, in rows[i]);
                return segments;
            }
            return null;
        }

        private static void WriteRoot(IndexFile file, IndexSegment[] segments)
        {
            byte[] page = new byte[IndexFile.pageSize];
            BitConverter.TryWriteBytes(page, rootMagic);
            BitConverter.TryWriteBytes(page.AsSpan(8), segments.Length);
            Span<SegmentRow> rows = MemoryMarshal.Cast<byte, SegmentRow>(page.AsSpan(rootRowsAt));
            for (int i = 0; i < segments.Length; i++) rows[i] = segments[i].row;
            file.Flush();
            file.Append(page);
            file.Commit();
        }

        // Starts over with an empty index.
        private void Rebuild()
        {
            if (isDamaged) Log.Warn($"the search index of '{root}' is damaged and is built again");
            isDamaged = false;
            isUpToDate = false;
            isDirty = true;
            known.Clear();
            builder.Clear();
            done = 0;
            nextText = firstText;
            Volatile.Write(ref shown, null);

            string? path = file.path;
            file.Dispose();
            if (path == null) file = new IndexFile();
            else
            {
                IndexKey.Delete(keyFolder!, file.id);
                file = CreateFile(path);
            }
            WriteRoot(file, Array.Empty<IndexSegment>());
            Volatile.Write(ref shown, new IndexView(file, Array.Empty<IndexSegment>()));
        }
        #endregion

        #region ---- reading files ----
        // Reads every file that is not in the index as it is on disk, and drops those that are gone.
        private void Update()
        {
            NameIndex.Entry[] entries = names.all;
            List<string> locked = LockedFolders(entries);
            HashSet<string> present = new HashSet<string>(entries.Length, StringComparer.OrdinalIgnoreCase);
            List<int> changedEntries = new List<int>(256);
            for (int i = 0; i < entries.Length; i++)
            {
                ref readonly NameIndex.Entry entry = ref entries[i];
                if (entry.isFolder || !entry.path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || IsUnder(locked, entry.path)) continue;

                string path = entry.path[prefix.Length..];
                if (passedOver.TryGetValue(path, out (long size, long ticks) seen) && seen == (entry.size, entry.ticks)) continue;

                present.Add(path);
                if (!known.TryGetValue(path, out Known last) || last.size != entry.size || last.ticks != entry.ticks) changedEntries.Add(i);
            }
            total = present.Count;
            done = total - changedEntries.Count;
            if (changedEntries.Count > 0) isUpToDate = false;

            List<string> gone = new List<string>(16);
            foreach (string path in known.Keys)
                if (!present.Contains(path)) gone.Add(path);
            for (int i = 0; i < gone.Count; i++) builder.AddGone(gone[i]);

            for (int i = 0; i < changedEntries.Count && !isClosed; i++)
            {
                Read(in entries[changedEntries[i]]);
                done++;
                if (builder.textBytes >= nextText)
                {
                    Flush();
                    nextText = Math.Min(nextText * 2, mostText);
                }
                Tell(false);
            }
            if (isClosed) return;

            if (builder.fileCount > 0) Flush();
            Tidy();
            total = known.Count;
            done = total;
            Volatile.Write(ref shutFolders, locked);
            Volatile.Write(ref shut, new HashSet<string>(passedOver.Keys, StringComparer.OrdinalIgnoreCase));
            isUpToDate = true;
            Tell(true);
        }

        private static List<string> LockedFolders(NameIndex.Entry[] entries)
        {
            List<string> locked = new List<string>(4);
            for (int i = 0; i < entries.Length; i++)
                if (entries[i].isFolder && VaultLock.HasLock(entries[i].path)) locked.Add(entries[i].path + Path.DirectorySeparatorChar);
            return locked;
        }

        private static bool IsUnder(List<string> folders, string path)
        {
            for (int i = 0; i < folders.Count; i++)
                if (path.StartsWith(folders[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private void Read(in NameIndex.Entry entry)
        {
            string path = entry.path[prefix.Length..];
            FindPiece[] pieces = Array.Empty<FindPiece>();
            if (DocumentPieces.HasText(entry.path))
            {
                Profiling.Zone.Start("Search.Extract");
                reads++;
                try
                {
                    byte[] bytes = DocumentPieces.ReadBytes(entry.path);
                    if (DocumentPieces.IsSealed(bytes))
                    {
                        passedOver[path] = (entry.size, entry.ticks);
                        if (known.ContainsKey(path)) builder.AddGone(path);
                        return;
                    }
                    pieces = PiecesOf(DocumentPieces.Parse(bytes, entry.path));
                }
                catch (Exception e)
                {
                    Log.Warn($"'{entry.path}' could not be read for search: {e.Message}");
                    passedOver[path] = (entry.size, entry.ticks);
                    if (known.ContainsKey(path)) builder.AddGone(path);
                    return;
                }
                finally
                {
                    Profiling.Zone.End("Search.Extract");
                }
            }
            passedOver.Remove(path);
            builder.Add(path, entry.size, entry.ticks, pieces);
        }

        // Formulas found by their result are worked out on the main thread.
        private FindPiece[] PiecesOf(object document)
        {
            if (document is not SheetDocument sheet || !DocumentPieces.HasResults(sheet)) return DocumentPieces.Of(document);

            FindPiece[]? pieces = null;
            using ManualResetEventSlim isWorkedOut = new ManualResetEventSlim();
            Engine.Post(() =>
            {
                if (!isClosed) pieces = Visited(sheet);
                isWorkedOut.Set();
            });
            isWorkedOut.Wait();
            return pieces ?? Array.Empty<FindPiece>();
        }

        private static FindPiece[] Visited(SheetDocument sheet)
        {
            SheetBook.Visit(sheet);
            try
            {
                return DocumentPieces.Of(sheet, true);
            }
            finally
            {
                SheetBook.Leave(sheet);
            }
        }
        #endregion

        #region ---- segments ----
        // Writes what was gathered and lets queries see it.
        private void Flush()
        {
            Profiling.Zone.Start("Search.Segment");
            IndexSegment added = new IndexSegment(file, builder.Write(file));
            IndexSegment[] segments = [.. shown!.segments, added];
            WriteRoot(file, segments);
            Take(added);
            Volatile.Write(ref shown, new IndexView(file, segments));
            Profiling.Zone.End("Search.Segment");
            Tell(true);
        }

        // Counts a segment's files as the newest reading of each.
        private void Take(IndexSegment segment)
        {
            for (int i = 0; i < segment.isLive.Length; i++)
            {
                FileRow row = segment.File(i);
                string path = segment.PathOf(in row);
                if (known.Remove(path, out Known last))
                {
                    last.segment.isLive[last.file] = false;
                    last.segment.liveBlocks -= last.segment.File(last.file).blockCount;
                }
                if (row.size < 0) continue;

                known[path] = new Known(row.size, row.ticks, segment, i);
                segment.isLive[i] = true;
                segment.liveBlocks += row.blockCount;
            }
        }

        // Puts small segments together, and writes the index anew once much of it is out of date.
        private void Tidy()
        {
            IndexSegment[] segments = shown!.segments;
            int small = 0;
            long blocks = 0;
            long live = 0;
            long pages = 0;
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i].textBytes < mostText / 4) small++;
                blocks += segments[i].row.blockCount;
                live += segments[i].liveBlocks;
                pages += segments[i].row.pageCount;
            }

            if (blocks - live > blocks / 4 || file.pageCount > 64 && pages < file.pageCount / 2) Rewrite();
            else if (small > mostSmall) Merge();
        }

        private void Merge()
        {
            Profiling.Zone.Start("Search.Merge");
            IndexSegment[] segments = shown!.segments;
            List<IndexSegment> kept = new List<IndexSegment>(segments.Length);
            HashSet<string> gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i].textBytes >= mostText / 4)
                {
                    kept.Add(segments[i]);
                    continue;
                }
                for (int f = 0; f < segments[i].row.fileCount; f++)
                {
                    FileRow row = segments[i].File(f);
                    if (row.size < 0 && segments[i].PathOf(in row) is string path && !known.ContainsKey(path) && gone.Add(path)) builder.AddGone(path);
                }
            }
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i].textBytes >= mostText / 4) continue;

                Copy(segments[i]);
                if (builder.textBytes >= mostText) kept.Add(new IndexSegment(file, builder.Write(file)));
            }
            if (builder.fileCount > 0) kept.Add(new IndexSegment(file, builder.Write(file)));

            IndexSegment[] merged = kept.ToArray();
            WriteRoot(file, merged);
            Show(file, merged);
            Profiling.Zone.End("Search.Merge");
        }

        // The live files of every segment in a new file, put in place of the old one.
        private void Rewrite()
        {
            Profiling.Zone.Start("Search.Merge");
            string? path = file.path;
            IndexFile old = file;
            IndexFile next = path == null ? new IndexFile() : CreateFile(path + newSuffix);
            List<IndexSegment> written = new List<IndexSegment>(16);
            IndexSegment[] segments = shown!.segments;
            for (int i = 0; i < segments.Length; i++)
            {
                Copy(segments[i]);
                if (builder.textBytes >= mostText) written.Add(new IndexSegment(next, builder.Write(next)));
            }
            if (builder.fileCount > 0) written.Add(new IndexSegment(next, builder.Write(next)));
            WriteRoot(next, written.ToArray());

            if (path != null)
            {
                next.Dispose();
                old.Dispose();
                File.Move(path + newSuffix, path, true);
                IndexKey.Delete(keyFolder!, old.id);
                next = IndexFile.Open(path, next.id, IndexKey.Find(keyFolder!, next.id) ?? throw new CryptographicException("The new index's key cannot be read back."));
            }
            file = next;
            Show(next, written.ToArray());
            Profiling.Zone.End("Search.Merge");
        }

        // Lets queries see other segments than before, each counted afresh.
        private void Show(IndexFile from, IndexSegment[] written)
        {
            known.Clear();
            IndexSegment[] segments = new IndexSegment[written.Length];
            for (int i = 0; i < segments.Length; i++)
            {
                segments[i] = new IndexSegment(from, in written[i].row);
                Take(segments[i]);
            }
            Volatile.Write(ref shown, new IndexView(from, segments));
            Tell(true);
        }

        private void Copy(IndexSegment segment)
        {
            for (int f = 0; f < segment.row.fileCount; f++)
            {
                if (!segment.isLive[f]) continue;

                FileRow row = segment.File(f);
                FindPiece[] pieces = new FindPiece[row.blockCount];
                for (int b = 0; b < pieces.Length; b++)
                {
                    BlockRow block = segment.Block(row.firstBlock + b);
                    pieces[b] = new FindPiece(segment.TextOf(in block), segment, block.group, block.place, block.part);
                }
                builder.Add(segment.PathOf(in row), row.size, row.ticks, pieces);
            }
        }
        #endregion
    }
}
