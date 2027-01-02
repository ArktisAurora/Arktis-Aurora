using System.Globalization;

namespace ArctisAurora.Core.UI.Sheets
{
    // What a condition asks of a cell; the captions in SheetFilter.ui.axml are in this order.
    public enum SheetTest : byte { None, Is, IsNot, Contains, ContainsNot, Greater, AtMost, Less, AtLeast, Between, NotBetween, Empty, Filled }

    // What a filtered column keeps: cells that pass a test and show one of the picked values.
    public sealed class SheetCondition
    {
        public readonly SheetTest test;
        public readonly string value;

        // the far end of Between
        public readonly string other;

        // texts of the cells kept, empty for a blank one; null keeps every value
        public readonly string[]? shown;

        private readonly HashSet<string>? picked;
        private readonly bool isNumber;
        private readonly double low;
        private readonly double high;

        public SheetCondition(SheetTest test, string value = "", string other = "", string[]? shown = null)
        {
            this.test = test;
            this.value = value;
            this.other = other;
            this.shown = shown;
            if (shown != null) picked = new HashSet<string>(shown, StringComparer.OrdinalIgnoreCase);

            isNumber = TryNumber(value, out low);
            high = low;
            if (test != SheetTest.Between && test != SheetTest.NotBetween) return;
            isNumber &= TryNumber(other, out high);
            if (low > high) (low, high) = (high, low);
        }

        public bool IsPicked(string text) => picked == null || picked.Contains(text);

        // text is what the cell shows, empty for a blank one.
        public bool Matches(in SheetValue cell, string text)
        {
            if (!IsPicked(text)) return false;

            switch (test)
            {
                case SheetTest.Is: return IsSame(in cell, text);
                case SheetTest.IsNot: return !IsSame(in cell, text);
                case SheetTest.Contains: return text.Contains(value, StringComparison.OrdinalIgnoreCase);
                case SheetTest.ContainsNot: return !text.Contains(value, StringComparison.OrdinalIgnoreCase);
                case SheetTest.Empty: return text.Length == 0;
                case SheetTest.Filled: return text.Length > 0;
                case SheetTest.None: return true;
            }

            if (!isNumber || cell.kind != SheetValueKind.Number) return false;
            return test switch
            {
                SheetTest.Greater => cell.number > low,
                SheetTest.AtMost => cell.number <= low,
                SheetTest.Less => cell.number < low,
                SheetTest.AtLeast => cell.number >= low,
                SheetTest.Between => cell.number >= low && cell.number <= high,
                _ => cell.number < low || cell.number > high
            };
        }

        private bool IsSame(in SheetValue cell, string text) =>
            isNumber && cell.kind == SheetValueKind.Number ? cell.number == low : text.Equals(value, StringComparison.OrdinalIgnoreCase);

        private static bool TryNumber(string text, out double number) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    // A page's filter: a header row with rows under it, what each column keeps, and the rows that left hidden. Replaced whole.
    public sealed class SheetFilter
    {
        // the header row is its first
        public readonly SheetRange range;

        // by column from the range's left; null keeps everything
        public readonly SheetCondition?[] conditions;

        public readonly SheetHiddenRows hidden;

        public SheetFilter(SheetRange range, SheetCondition?[] conditions, SheetHiddenRows hidden)
        {
            this.range = range;
            this.conditions = conditions;
            this.hidden = hidden;
        }

        public SheetFilter(SheetRange range) : this(range, new SheetCondition?[range.right - range.left + 1], SheetHiddenRows.none) { }

        public int conditionCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < conditions.Length; i++)
                    if (conditions[i] != null) count++;
                return count;
            }
        }

        public bool IsHeader(int row, int column) => row == range.top && column >= range.left && column <= range.right;

        public SheetCondition? ConditionOn(int column) => conditions[column - range.left];

        // The filter with another condition on a column, its hidden rows as they were.
        public SheetFilter With(int column, SheetCondition? condition)
        {
            SheetCondition?[] changed = (SheetCondition?[])conditions.Clone();
            changed[column - range.left] = condition;
            return new SheetFilter(range, changed, hidden);
        }

        #region ---- applying ----
        // The filter run over the rows as they are now, with the filled ones right under it taken in.
        public SheetFilter Applied(SheetPage page)
        {
            SheetRange whole = Grown(page);
            if (conditionCount == 0) return new SheetFilter(whole, conditions, SheetHiddenRows.none);

            List<SheetRows> hidden = new List<SheetRows>(16);
            for (int r = whole.top + 1; r <= whole.bottom; r++)
                if (!Passes(page, r, -1)) SheetHiddenRows.Append(hidden, r, r);
            return new SheetFilter(whole, conditions, new SheetHiddenRows(hidden));
        }

        // The range with the filled rows right under it.
        public SheetRange Grown(SheetPage page)
        {
            SheetRange whole = range;
            while (HasFilled(page, whole.bottom + 1)) whole = whole with { bottom = whole.bottom + 1 };
            return whole;
        }

        // Whether a row meets every column's condition but the skipped one's.
        public bool Passes(SheetPage page, int row, int skippedColumn)
        {
            for (int i = 0; i < conditions.Length; i++)
            {
                int column = range.left + i;
                if (conditions[i] is not SheetCondition condition || column == skippedColumn) continue;
                string text = TextOf(page, row, column, out SheetValue value);
                if (!condition.Matches(in value, text)) return false;
            }
            return true;
        }

        private bool HasFilled(SheetPage page, int row)
        {
            for (int c = range.left; c <= range.right; c++)
                if (page.Shown(row, c) != null) return true;
            return false;
        }

        // What a cell shows, empty for a blank one.
        public static string TextOf(SheetPage page, int row, int column, out SheetValue value)
        {
            value = SheetBook.calc.Value(page, row, column);
            return value.Display(page.Format(row, column).number) ?? string.Empty;
        }
        #endregion

        // The filter once rows (or columns) were put in, as SheetPage.Shift moves them.
        public SheetFilter Shifted(bool column, int at, int count)
        {
            int first = column ? range.left : range.top;
            int last = column ? range.right : range.bottom;
            if (first >= at) first += count;
            if (last >= at) last += count;
            if (!column) return new SheetFilter(range with { top = first, bottom = last }, conditions, hidden.Shifted(at, count));

            SheetCondition?[] moved = new SheetCondition?[last - first + 1];
            for (int i = 0; i < conditions.Length; i++)
            {
                int c = range.left + i;
                moved[(c >= at ? c + count : c) - first] = conditions[i];
            }
            return new SheetFilter(range with { left = first, right = last }, moved, hidden);
        }

        // The filter once rows (or columns) are deleted; null when its header or every row under it is gone.
        public SheetFilter? Cut(bool column, SheetCut cut)
        {
            int first = column ? range.left : range.top;
            int last = column ? range.right : range.bottom;
            if (!column && cut.Contains(first) || !cut.Move(ref first, ref last)) return null;
            if (!column)
                return last > first ? new SheetFilter(range with { top = first, bottom = last }, conditions, hidden.Cut(cut)) : null;

            SheetCondition?[] moved = new SheetCondition?[last - first + 1];
            for (int i = 0; i < conditions.Length; i++)
                if (!cut.Contains(range.left + i)) moved[cut.To(range.left + i) - first] = conditions[i];
            return new SheetFilter(range with { left = first, right = last }, moved, hidden);
        }
    }

    // A run of rows, both ends in it.
    public readonly record struct SheetRows(int first, int last);

    // Runs of hidden rows from the top down, none touching, and how far each moves up what is under it.
    public sealed class SheetHiddenRows
    {
        public static readonly SheetHiddenRows none = new SheetHiddenRows(new List<SheetRows>());

        public readonly SheetRows[] runs;

        // by run, unzoomed: where it is among the shown rows, and the hidden height above it, with the whole at the end
        private readonly float[] tops;
        private readonly float[] hiddenAbove;

        public SheetHiddenRows(List<SheetRows> runs)
        {
            this.runs = runs.ToArray();
            tops = new float[runs.Count];
            hiddenAbove = new float[runs.Count + 1];
        }

        // Adds rows under every run there is, to the last one when they touch.
        internal static void Append(List<SheetRows> runs, int first, int last)
        {
            if (runs.Count > 0 && runs[^1].last + 1 >= first) runs[^1] = new SheetRows(runs[^1].first, Math.Max(runs[^1].last, last));
            else runs.Add(new SheetRows(first, last));
        }

        #region ---- rows ----
        // How many runs start above a row.
        private int RunsAbove(int row)
        {
            int lo = 0;
            int hi = runs.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (runs[mid].first < row) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        public bool Contains(int row)
        {
            int run = RunsAbove(row + 1);
            return run > 0 && runs[run - 1].last >= row;
        }

        // The first shown row at or after a row.
        public int Next(int row)
        {
            int run = RunsAbove(row + 1);
            return run > 0 && runs[run - 1].last >= row ? runs[run - 1].last + 1 : row;
        }

        // The last shown row at or before a row.
        public int Previous(int row)
        {
            int run = RunsAbove(row + 1);
            return run > 0 && runs[run - 1].last >= row ? runs[run - 1].first - 1 : row;
        }

        // The runs once rows are deleted.
        internal SheetHiddenRows Cut(SheetCut cut)
        {
            List<SheetRows> moved = new List<SheetRows>(runs.Length);
            for (int i = 0; i < runs.Length; i++)
            {
                (int first, int last) = runs[i];
                if (cut.Move(ref first, ref last)) Append(moved, first, last);
            }
            return new SheetHiddenRows(moved);
        }

        // The runs once rows were put in, as SheetPage.Shift moves them; the ones put inside a run are shown.
        internal SheetHiddenRows Shifted(int at, int count)
        {
            List<SheetRows> moved = new List<SheetRows>(runs.Length + 1);
            for (int i = 0; i < runs.Length; i++)
            {
                (int first, int last) = runs[i];
                if (first < at && last >= at)
                {
                    Append(moved, first, at - 1);
                    Append(moved, at + count, last + count);
                }
                else Append(moved, first >= at ? first + count : first, last >= at ? last + count : last);
            }
            return new SheetHiddenRows(moved);
        }
        #endregion

        #region ---- positions ----
        // Reads the heights of a page's rows; called again once one changed.
        internal void Measure(SheetPage page)
        {
            int[] sized = new int[page.rowHeights.Count];
            page.rowHeights.Keys.CopyTo(sized, 0);
            Array.Sort(sized);

            // extra is what the sized rows passed so far add to rows of the default height
            float extra = 0f;
            float hidden = 0f;
            int next = 0;
            for (int i = 0; i < runs.Length; i++)
            {
                (int first, int last) = runs[i];
                for (; next < sized.Length && sized[next] < first; next++) extra += page.rowHeights[sized[next]] - SheetPage.defaultRowHeight;
                tops[i] = first * SheetPage.defaultRowHeight + extra - hidden;
                hiddenAbove[i] = hidden;

                float before = extra;
                for (; next < sized.Length && sized[next] <= last; next++) extra += page.rowHeights[sized[next]] - SheetPage.defaultRowHeight;
                hidden += (last - first + 1) * SheetPage.defaultRowHeight + extra - before;
            }
            hiddenAbove[runs.Length] = hidden;
        }

        // Where a row is among the shown ones; a hidden one is at the next shown row's top.
        internal float RowTop(SheetPage page, int row)
        {
            int run = RunsAbove(row);
            return run > 0 && runs[run - 1].last >= row ? tops[run - 1] : page.RowTop(row) - hiddenAbove[run];
        }

        // The shown row at a position among the shown ones.
        internal int RowAt(SheetPage page, float y)
        {
            int lo = 0;
            int hi = runs.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (tops[mid] <= y) lo = mid + 1;
                else hi = mid;
            }
            return Next(page.RowAt(y + hiddenAbove[lo]));
        }
        #endregion
    }
}
