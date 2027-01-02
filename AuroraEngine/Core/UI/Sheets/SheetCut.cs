namespace ArctisAurora.Core.UI.Sheets
{
    // Rows (or columns) deleted from a page together: runs in order, none touching.
    public sealed class SheetCut
    {
        private readonly int[] firsts;
        private readonly int[] lasts;

        // how many are deleted before each run, with the whole at the end
        private readonly int[] before;

        public SheetCut(int at, int count) : this(new List<SheetRows>(1) { new SheetRows(at, at + count - 1) }) { }

        public SheetCut(List<SheetRows> runs)
        {
            firsts = new int[runs.Count];
            lasts = new int[runs.Count];
            before = new int[runs.Count + 1];
            for (int i = 0; i < firsts.Length; i++)
            {
                (firsts[i], lasts[i]) = (runs[i].first, runs[i].last);
                before[i + 1] = before[i] + lasts[i] - firsts[i] + 1;
            }
        }

        public int count => before[^1];

        // How many runs start at or before an index.
        private int RunsTo(int index)
        {
            int run = Array.BinarySearch(firsts, index);
            return run >= 0 ? run + 1 : ~run;
        }

        public bool Contains(int index)
        {
            int run = RunsTo(index);
            return run > 0 && lasts[run - 1] >= index;
        }

        // Where an index is after the cut; a deleted one is at the first kept after it.
        public int To(int index)
        {
            int run = RunsTo(index);
            if (run == 0) return index;
            return lasts[run - 1] >= index ? firsts[run - 1] - before[run - 1] : index - before[run];
        }

        // Where an index after the cut was before it.
        public int From(int index)
        {
            int lo = 0;
            int hi = firsts.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (firsts[mid] - before[mid] <= index) lo = mid + 1;
                else hi = mid;
            }
            return index + before[lo];
        }

        // Where a span, its ends in either order, is after the cut; false when none of it is left.
        public bool Move(ref int first, ref int last)
        {
            bool isReversed = first > last;
            int low = isReversed ? last : first;
            int high = isReversed ? first : last;
            high = Contains(high) ? To(high) - 1 : To(high);
            low = To(low);
            (first, last) = isReversed ? (high, low) : (low, high);
            return low <= high;
        }
    }
}
