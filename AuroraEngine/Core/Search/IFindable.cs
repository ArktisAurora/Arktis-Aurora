using ArctisAurora.Core.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ArctisAurora.Core.Search
{
    // What a piece of a document's text is.
    public enum FindPart
    {
        Body, Heading, Name, Result
    }

    // One piece of a document's text: a block, a cell, a ticket's name.
    public readonly struct FindPiece
    {
        public readonly string text;

        // what the text belongs to in its document
        public readonly object holder;

        // reading order: by group, then by place in it
        public readonly int group;
        public readonly long place;

        public readonly FindPart part;

        // found and never replaced
        public bool IsFixed => part is FindPart.Name or FindPart.Result;

        public FindPiece(string text, object holder, int group, long place, FindPart part = FindPart.Body)
        {
            this.text = text;
            this.holder = holder;
            this.group = group;
            this.place = place;
            this.part = part;
        }
    }

    // An open document search can look through, mark, step through and change.
    public interface IFindable
    {
        // Goes up whenever its text may have changed.
        int version { get; }

        bool canReplace { get; }

        // Every piece of its text, the same array until the version changes.
        FindPiece[] Pieces();

        // Where a hit sits, as its row says it: a paragraph, a line, a cell, a day.
        string WhereOf(in FindPiece piece);

        // Shows where each hit is; null shows none.
        void Mark(FindResult? result, int picked);

        // Selects a hit and scrolls to it, leaving the focus where it is.
        void Show(FindResult result, int hit);

        // Puts text in place of hits, in reading order, as one undo step.
        void Replace(FindResult result, ReadOnlySpan<int> hits, string replacement);

        void TakeFocus();
    }

    // What one query found in one version of a document, in reading order.
    public sealed class FindResult
    {
        public readonly TextQuery query;
        public readonly int version;
        public readonly FindPiece[] pieces;
        public ReadOnlySpan<FindHit> hits => new ReadOnlySpan<FindHit>(buffer, 0, count);

        // a scan's own array, longer than the hits, and how many there are
        internal readonly FindHit[] buffer;
        private readonly int count;

        // why nothing was found; null when that is only because nothing is there
        public readonly string? problem;

        internal FindResult(TextQuery query, int version, FindPiece[] pieces, FindHit[] buffer, int count, string? problem = null)
        {
            this.query = query;
            this.version = version;
            this.pieces = pieces;
            this.buffer = buffer;
            this.count = count;
            this.problem = problem;
        }

        // The first hit at or after a place, or 0 when every one is before it.
        public int HitFrom(int piece, int start) => FirstFrom(piece, start) is int hit && hit < hits.Length ? hit : 0;

        // The first hit at or after a place, or how many there are when every one is before it.
        public int FirstFrom(int piece, int start)
        {
            ReadOnlySpan<FindHit> hits = this.hits;
            int low = 0;
            int high = hits.Length;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (hits[mid].piece < piece || hits[mid].piece == piece && hits[mid].start < start) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        // One piece's text with those of its hits replaced, given in reading order.
        public string Replaced(ReadOnlySpan<int> ofPiece, string replacement)
        {
            FindHit[] replaced = new FindHit[ofPiece.Length];
            for (int i = 0; i < ofPiece.Length; i++) replaced[i] = hits[ofPiece[i]];

            string text = pieces[replaced[0].piece].text;
            string[] filled = query.Replacements(text, replaced, replacement);
            StringBuilder changed = new StringBuilder(text.Length + replacement.Length);
            int from = 0;
            for (int i = 0; i < replaced.Length; i++)
            {
                changed.Append(text, from, replaced[i].start - from).Append(filled[i]);
                from = replaced[i].End;
            }
            return changed.Append(text, from, text.Length - from).ToString();
        }

        // The heading or page a piece sits under; null for one before the first.
        public string? SectionOf(int piece)
        {
            for (int i = piece; i >= 0; i--)
                if (pieces[i].part is FindPart.Heading or FindPart.Name) return pieces[i].text;
            return null;
        }
    }

    // Looks through one document after another off the main thread, folding a piece again only once its text changed.
    internal sealed class DocumentScan
    {
        private struct Scanned
        {
            public FoldedText folded;

            // its hits in the last run
            public int firstHit;
            public int hitCount;
        }

        // by the text itself, the last run's and the one being built
        private Dictionary<string, Scanned> held = new Dictionary<string, Scanned>(ReferenceEqualityComparer.Instance);
        private Dictionary<string, Scanned> next = new Dictionary<string, Scanned>(ReferenceEqualityComparer.Instance);
        private TextQuery? last;
        private readonly List<FindHit> found = new List<FindHit>(256);

        // two arrays results take turns in, and the one with the last run's hits
        private FindHit[] front = new FindHit[256];
        private FindHit[] back = new FindHit[256];
        private FindHit[] lastHits = Array.Empty<FindHit>();

        // the newest run asked for; an older one gives up
        private int newest;

        // Looks through pieces once, on this thread, keeping nothing. A pattern that takes too long throws.
        internal static FindResult Once(FindPiece[] pieces, TextQuery query)
        {
            Order(pieces);
            List<FindHit> hits = new List<FindHit>(64);
            for (int i = 0; i < pieces.Length; i++)
            {
                if (pieces[i].text.Length == 0) continue;
                FoldedText folded = query.Fold(pieces[i].text);
                query.Find(in folded, i, hits);
            }
            return new FindResult(query, 0, pieces, hits.ToArray(), hits.Count);
        }

        internal int Ask() => Interlocked.Increment(ref newest);

        internal bool IsNewest(int run) => run == Volatile.Read(ref newest);

        // Null once a newer run was asked for. Shown is the result in use when it was asked, whose hits are left alone;
        // those of any other are written over.
        internal FindResult? Run(int run, FindPiece[] pieces, int version, TextQuery query, FindResult? shown)
        {
            lock (found)
            {
                Profiling.Zone.Start("Search.Query");
                FindResult? result = Scan(run, pieces, version, query, shown);
                Profiling.Zone.End("Search.Query");
                return result;
            }
        }

        private FindResult? Scan(int run, FindPiece[] pieces, int version, TextQuery query, FindResult? shown)
        {
            if (!IsNewest(run)) return null;

            Order(pieces);
            bool keepsFolds = last != null && last.KeepsCase == query.KeepsCase && last.matchesAccents == query.matchesAccents;
            bool keepsHits = ReferenceEquals(last, query);
            next.Clear();
            found.Clear();
            for (int i = 0; i < pieces.Length; i++)
            {
                string text = pieces[i].text;
                if (text.Length == 0) continue;
                if ((i & 255) == 0 && !IsNewest(run)) return null;

                bool isKnown = keepsFolds & held.TryGetValue(text, out Scanned scanned);
                int first = found.Count;
                if (isKnown && keepsHits)
                    for (int h = scanned.firstHit; h < scanned.firstHit + scanned.hitCount; h++)
                        found.Add(new FindHit(i, lastHits[h].start, lastHits[h].length));
                else
                {
                    if (!isKnown) scanned.folded = query.Fold(text);
                    try
                    {
                        query.Find(in scanned.folded, i, found);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        return new FindResult(query, version, pieces, Array.Empty<FindHit>(), 0, "it takes too long");
                    }
                }
                scanned.firstHit = first;
                scanned.hitCount = found.Count - first;
                next[text] = scanned;
            }

            (held, next) = (next, held);
            last = query;
            lastHits = Kept(ref ReferenceEquals(shown?.buffer, front) ? ref back : ref front);
            return new FindResult(query, version, pieces, lastHits, found.Count);
        }

        // What was found, copied into one of the two arrays.
        private FindHit[] Kept(ref FindHit[] buffer)
        {
            if (buffer.Length < found.Count) buffer = new FindHit[found.Count * 2];
            found.CopyTo(buffer);
            return buffer;
        }

        // Puts the pieces in reading order, which most documents hand them out in.
        private static void Order(FindPiece[] pieces)
        {
            for (int i = 1; i < pieces.Length; i++)
                if (Compare(pieces[i - 1], pieces[i]) > 0)
                {
                    Array.Sort(pieces, static (a, b) => Compare(a, b));
                    return;
                }
        }

        private static int Compare(in FindPiece a, in FindPiece b) => a.group != b.group ? a.group.CompareTo(b.group) : a.place.CompareTo(b.place);
    }
}
