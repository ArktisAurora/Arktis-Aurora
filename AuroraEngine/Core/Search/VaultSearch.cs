using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Security;
using System.Text.RegularExpressions;

namespace ArctisAurora.Core.Search
{
    // An open vault as search is told of it. One with a lock has no index, open or not.
    public readonly struct SearchVault
    {
        public readonly string root;
        public readonly string name;
        public readonly bool isLocked;
        public readonly VaultIndex? index;

        public SearchVault(string root, string name, bool isLocked, VaultIndex? index)
        {
            this.root = root;
            this.name = name;
            this.isLocked = isLocked;
            this.index = index;
        }
    }

    // An open document's text, searched in place of what the index holds of it.
    internal readonly struct OpenText
    {
        internal readonly string path;
        internal readonly FindPiece[] pieces;

        internal OpenText(string path, FindPiece[] pieces)
        {
            this.path = path;
            this.pieces = pieces;
        }
    }

    // One hit in a vault: its file, the line round it and where it is; the lowest score is the closest.
    public readonly struct VaultHit
    {
        public readonly string path;
        public readonly bool isFolder;

        // whether it is in the file's or folder's own name
        public readonly bool isPathName;

        public readonly FindPart part;
        public readonly int group;
        public readonly long place;
        public readonly int start;

        // its line, cut, and the hit in it
        public readonly string line;
        public readonly int lineStart;
        public readonly int length;
        public readonly bool isCut;

        internal readonly int vault;
        internal readonly int score;
        internal readonly int inFile;

        internal VaultHit(string path, int vault, bool isFolder, bool isPathName, in FindPiece piece, in FindHit hit, int score, int inFile)
        {
            this.path = path;
            this.vault = vault;
            this.isFolder = isFolder;
            this.isPathName = isPathName;
            part = piece.part;
            group = piece.group;
            place = piece.place;
            start = hit.start;
            this.score = score;
            this.inFile = inFile;

            string text = piece.text;
            int from = Math.Max(0, hit.start - lineBefore);
            int lineEnd = Math.Min(text.Length, hit.End + lineAfter);
            for (int i = hit.start - 1; i >= from; i--)
                if (text[i] == '\n') from = i + 1;
            int end = text.IndexOf('\n', hit.End, lineEnd - hit.End);
            if (end < 0) end = lineEnd;
            line = text.Length == end - from ? text : text.Substring(from, end - from);
            lineStart = hit.start - from;
            length = hit.length;
            isCut = from > 0 && text[from - 1] != '\n';
        }

        // the most kept of a line before a hit and after it
        private const int lineBefore = 60;
        private const int lineAfter = 160;

        internal static int Compare(in VaultHit a, in VaultHit b)
        {
            if (a.score != b.score) return a.score.CompareTo(b.score);
            if (a.inFile != b.inFile) return b.inFile.CompareTo(a.inFile);

            int order = string.Compare(a.path, b.path, StringComparison.OrdinalIgnoreCase);
            if (order != 0) return order;
            if (a.isPathName != b.isPathName) return a.isPathName ? -1 : 1;
            if (a.group != b.group) return a.group.CompareTo(b.group);
            return a.place != b.place ? a.place.CompareTo(b.place) : a.start.CompareTo(b.start);
        }

        // Which hit of its open document this one is: the one in its place, else the first in the same line; -1 for none.
        internal int IndexIn(FindResult result)
        {
            int alike = -1;
            for (int i = 0; i < result.hits.Length; i++)
            {
                FindHit hit = result.hits[i];
                ref readonly FindPiece piece = ref result.pieces[hit.piece];
                if (!piece.text.Contains(line, StringComparison.Ordinal)) continue;
                if (piece.group == group && piece.place == place && hit.start == start) return i;
                if (alike < 0) alike = i;
            }
            return alike;
        }

        internal bool IsSameAs(in VaultHit other) => start == other.start && place == other.place && group == other.group && isPathName == other.isPathName && path == other.path;
    }

    // What a query found in some vaults so far, closest first.
    public sealed class VaultResult
    {
        public readonly TextQuery query;
        public readonly SearchVault[] vaults;
        public readonly VaultHit[] hits;

        // every hit, those past the last one listed too, and the files they are in
        public readonly int total;
        public readonly int fileCount;

        // the files with a hit that can be replaced, once the search is over
        internal readonly string[] replaceable;

        public readonly bool isFinal;
        public readonly string? problem;

        internal VaultResult(TextQuery query, SearchVault[] vaults, VaultHit[] hits, int total, int fileCount, string[] replaceable, bool isFinal, string? problem)
        {
            this.query = query;
            this.vaults = vaults;
            this.hits = hits;
            this.total = total;
            this.fileCount = fileCount;
            this.replaceable = replaceable;
            this.isFinal = isFinal;
            this.problem = problem;
        }
    }

    // Looks through vaults off the main thread, one query after another.
    internal sealed class VaultScan
    {
        // hits listed, and the time between two showings of what was found so far
        internal const int most = 2000;
        private const int showMs = 100;
        private const int mostTries = 4;

        // what a hit's score adds up from
        private const int spellingStep = 4;
        private const int partStep = 2;

        private int newest;

        // the run's own
        private TextQuery query = null!;
        private SearchVault[] vaults = Array.Empty<SearchVault>();
        private readonly Dictionary<string, int> openTexts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly VaultHit[] best = new VaultHit[most * 2];
        private int count;
        private int worst;
        private int total;
        private int fileCount;
        private readonly HashSet<string> named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> replaceable = new List<string>(256);
        private readonly List<FindPiece> pieces = new List<FindPiece>(64);
        private readonly List<FindHit> hits = new List<FindHit>(256);
        private int[] blocks = new int[1024];

        internal int Ask() => Interlocked.Increment(ref newest);

        internal bool IsNewest(int run) => run == Volatile.Read(ref newest);

        // Hands what it found to found now and then, and a last time when it is done; stops once a newer run was asked for.
        internal void Run(int run, TextQuery query, SearchVault[] vaults, OpenText[] open, Action<VaultResult> found)
        {
            lock (best)
            {
                if (!IsNewest(run)) return;

                Profiling.Zone.Start("Search.Vaults");
                this.query = query;
                this.vaults = vaults;
                string? problem = null;
                try
                {
                    for (int i = 0; i < mostTries; i++)
                        try
                        {
                            if (!Scan(run, open, found)) return;
                            break;
                        }
                        catch (ObjectDisposedException) when (i < mostTries - 1)
                        {
                            Thread.Sleep(20);
                        }
                }
                catch (RegexMatchTimeoutException)
                {
                    count = total = fileCount = 0;
                    problem = "it takes too long";
                }
                finally
                {
                    Profiling.Zone.End("Search.Vaults");
                }
                found(Result(true, problem));
            }
        }

        private VaultResult Result(bool isFinal, string? problem = null)
        {
            Settle();
            return new VaultResult(query, vaults, best.AsSpan(0, count).ToArray(), total, fileCount, isFinal ? replaceable.ToArray() : Array.Empty<string>(), isFinal, problem);
        }

        // False once a newer run was asked for.
        private bool Scan(int run, OpenText[] open, Action<VaultResult> found)
        {
            count = total = fileCount = 0;
            worst = int.MaxValue;
            replaceable.Clear();
            openTexts.Clear();
            named.Clear();
            pieces.Clear();
            hits.Clear();

            for (int v = 0; v < vaults.Length; v++)
                if (vaults[v].index is VaultIndex index && !ScanNames(run, v, index)) return false;

            for (int i = 0; i < open.Length; i++)
            {
                int vault = VaultOf(open[i].path);
                if (vault < 0 || vaults[vault].index == null || !openTexts.TryAdd(open[i].path, i) || IsSealed(open[i].path)) continue;
                if (!IsNewest(run)) return false;

                pieces.AddRange(open[i].pieces);
                EndFile(open[i].path, vault);
            }

            long shownAt = Environment.TickCount64;
            ulong[] sequences = query.Sequences();
            for (int v = 0; v < vaults.Length; v++)
            {
                if (vaults[v].index is not VaultIndex index || index.view is not IndexView view) continue;
                try
                {
                    for (int s = view.segments.Length - 1; s >= 0; s--)
                    {
                        if (!ScanSegment(run, v, view.segments[s], sequences, ref shownAt, found)) return false;
                    }
                }
                catch (InvalidDataException)
                {
                    pieces.Clear();
                    index.Damaged();
                }
            }
            return true;
        }

        private static bool IsSealed(string path)
        {
            try
            {
                return EncryptedFile.IsEncrypted(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        // The innermost of the vaults a path is in, -1 for none.
        private int VaultOf(string path)
        {
            int best = -1;
            for (int v = 0; v < vaults.Length; v++)
            {
                string root = vaults[v].root;
                if (path.Length > root.Length && path[root.Length] == Path.DirectorySeparatorChar && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    && (best < 0 || root.Length > vaults[best].root.Length)) best = v;
            }
            return best;
        }

        #region ---- looking ----
        // The files and folders with the query in their names.
        private bool ScanNames(int run, int vault, VaultIndex index)
        {
            NameIndex.Entry[] entries = index.names.all;
            string folded = query.isPattern ? "" : TextFolder.Fold(query.text);
            for (int i = 0; i < entries.Length; i++)
            {
                if ((i & 1023) == 0 && !IsNewest(run)) return false;

                ref readonly NameIndex.Entry entry = ref entries[i];
                if (!entry.folded.Contains(folded, StringComparison.Ordinal)) continue;

                FoldedText name = query.Fold(entry.name);
                query.Find(in name, 0, hits);
                if (hits.Count > 0 && VaultOf(entry.path) == vault && !index.IsShut(entry.path))
                {
                    FindPiece piece = new FindPiece(entry.name, entry.name, 0, 0, FindPart.Name);
                    total += hits.Count;
                    fileCount++;
                    named.Add(entry.path);
                    for (int h = 0; h < hits.Count; h++) Add(entry.path, vault, entry.isFolder, true, in piece, hits[h], hits.Count);
                }
                hits.Clear();
            }
            return true;
        }

        private bool ScanSegment(int run, int vault, IndexSegment segment, ulong[] sequences, ref long shownAt, Action<VaultResult> found)
        {
            bool isNarrowed = sequences.Length > 0;
            int held = isNarrowed ? segment.Holding(sequences, ref blocks) : segment.row.blockCount;
            int file = -1;
            string path = "";
            bool isLookedAt = false;
            for (int i = 0; i < held; i++)
            {
                if ((i & 63) == 0)
                {
                    if (!IsNewest(run)) return false;
                    if (Environment.TickCount64 - shownAt > showMs && count > 0)
                    {
                        found(Result(false));
                        shownAt = Environment.TickCount64;
                    }
                }

                BlockRow block = segment.Block(isNarrowed ? blocks[i] : i);
                if (block.file != file)
                {
                    if (isLookedAt) EndFile(path, vault);
                    file = block.file;
                    isLookedAt = segment.isLive[file];
                    if (isLookedAt)
                    {
                        path = Path.Combine(vaults[vault].root, segment.PathOf(segment.File(file)));
                        isLookedAt = !openTexts.ContainsKey(path) && VaultOf(path) == vault;
                    }
                }
                if (isLookedAt) pieces.Add(new FindPiece(segment.TextOf(in block), segment, block.group, block.place, block.part));
            }
            if (isLookedAt) EndFile(path, vault);
            return true;
        }

        // Finds the query in the pieces gathered of one file, and starts over with none.
        private void EndFile(string path, int vault)
        {
            for (int i = 0; i < pieces.Count; i++)
            {
                if (pieces[i].text.Length == 0) continue;
                FoldedText folded = query.Fold(pieces[i].text);
                query.Find(in folded, i, hits);
            }
            if (hits.Count > 0)
            {
                bool canReplace = false;
                for (int h = 0; h < hits.Count; h++)
                {
                    FindPiece piece = pieces[hits[h].piece];
                    canReplace |= !piece.IsFixed;
                    Add(path, vault, false, false, in piece, hits[h], hits.Count);
                }
                total += hits.Count;
                if (!named.Contains(path)) fileCount++;
                if (canReplace) replaceable.Add(path);
                hits.Clear();
            }
            pieces.Clear();
        }
        #endregion

        #region ---- ranking ----
        private void Add(string path, int vault, bool isFolder, bool isPathName, in FindPiece piece, in FindHit hit, int inFile)
        {
            int score = Score(in piece, in hit);
            if (score > worst) return;

            if (count == best.Length) Settle();
            best[count++] = new VaultHit(path, vault, isFolder, isPathName, in piece, in hit, score, inFile);
        }

        // Spelling as typed first, then other capitals, then other variants; whole words before parts; names and headings
        // before text.
        private int Score(in FindPiece piece, in FindHit hit)
        {
            ReadOnlySpan<char> shown = piece.text.AsSpan(hit.start, hit.length);
            int spelling = query.isPattern || shown.SequenceEqual(query.text) ? 0 : shown.Equals(query.text, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
            return spelling * spellingStep + (TextQuery.IsWholeWord(piece.text, hit.start, hit.End) ? 0 : partStep) + (piece.part is FindPart.Heading or FindPart.Name ? 0 : 1);
        }

        // Sorts what was found and keeps the closest.
        private void Settle()
        {
            best.AsSpan(0, count).Sort(static (a, b) => VaultHit.Compare(in a, in b));
            if (count < most) return;

            Array.Clear(best, most, count - most);
            count = most;
            worst = best[most - 1].score;
        }
        #endregion
    }
}
