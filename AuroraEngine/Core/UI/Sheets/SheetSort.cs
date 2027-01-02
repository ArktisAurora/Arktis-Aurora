namespace ArctisAurora.Core.UI.Sheets
{
    // What a sort of a page's rows works on, and the order it gives them.
    internal static class SheetSort
    {
        // how many rows under the first tell whether it is a header
        private const int sampledRows = 20;

        #region ---- finding the rows ----
        // The filled cells around a cell, out to an empty row and column on every side; the cell alone when none are.
        internal static SheetRange Block(SheetPage page, int row, int column)
        {
            SheetRange block = new SheetRange(row, column, row, column);
            bool isGrowing = true;
            while (isGrowing)
            {
                SheetRange before = block;
                while (HasFilled(page, block.bottom + 1, block.left - 1, block.bottom + 1, block.right + 1)) block = block with { bottom = block.bottom + 1 };
                while (HasFilled(page, block.top - 1, block.left - 1, block.top - 1, block.right + 1)) block = block with { top = block.top - 1 };
                while (HasFilled(page, block.top - 1, block.right + 1, block.bottom + 1, block.right + 1)) block = block with { right = block.right + 1 };
                while (HasFilled(page, block.top - 1, block.left - 1, block.bottom + 1, block.left - 1)) block = block with { left = block.left - 1 };
                isGrowing = block != before;
            }

            // an empty cell beside the block brought its own row or column in
            while (block.top < block.bottom && !HasFilled(page, block.top, block.left, block.top, block.right)) block = block with { top = block.top + 1 };
            while (block.top < block.bottom && !HasFilled(page, block.bottom, block.left, block.bottom, block.right)) block = block with { bottom = block.bottom - 1 };
            while (block.left < block.right && !HasFilled(page, block.top, block.left, block.bottom, block.left)) block = block with { left = block.left + 1 };
            while (block.left < block.right && !HasFilled(page, block.top, block.right, block.bottom, block.right)) block = block with { right = block.right - 1 };
            return block;
        }

        private static bool HasFilled(SheetPage page, int top, int left, int bottom, int right)
        {
            for (int r = Math.Max(0, top); r <= bottom; r++)
                for (int c = Math.Max(0, left); c <= right; c++)
                    if (page.Shown(r, c) != null) return true;
            return false;
        }

        // Whether a range's first row names its columns: it is bold text over a row that is not, or text over numbers.
        internal static bool HasHeader(SheetPage page, in SheetRange range)
        {
            if (range.top == range.bottom) return false;
            if (IsBold(page, range.top, in range) && !IsBold(page, range.top + 1, in range) && HasText(page, range.top, in range)) return true;

            int votes = 0;
            int last = Math.Min(range.bottom, range.top + sampledRows);
            for (int c = range.left; c <= range.right; c++)
            {
                SheetValueKind head = SheetBook.calc.Value(page, range.top, c).kind;
                if (head == SheetValueKind.Number) votes--;
                if (head != SheetValueKind.Text) continue;

                int filled = 0;
                int numbers = 0;
                for (int r = range.top + 1; r <= last; r++)
                {
                    SheetValueKind kind = SheetBook.calc.Value(page, r, c).kind;
                    if (kind != SheetValueKind.Empty) filled++;
                    if (kind == SheetValueKind.Number) numbers++;
                }
                if (numbers * 2 > filled) votes++;
            }
            return votes > 0;
        }

        private static bool HasText(SheetPage page, int row, in SheetRange range)
        {
            for (int c = range.left; c <= range.right; c++)
                if (SheetBook.calc.Value(page, row, c).kind == SheetValueKind.Text) return true;
            return false;
        }

        // Whether every filled cell of a row is bold.
        private static bool IsBold(SheetPage page, int row, in SheetRange range)
        {
            bool hasFilled = false;
            for (int c = range.left; c <= range.right; c++)
            {
                if (page.Shown(row, c) == null) continue;
                if (!page.Format(row, c).bold) return false;
                hasFilled = true;
            }
            return hasFilled;
        }
        #endregion

        #region ---- ordering ----
        // One row by the value it sorts on.
        private readonly struct Key
        {
            public readonly int row;
            public readonly SheetValueKind kind;
            public readonly double number;
            public readonly string? text;

            public Key(int row, in SheetValue value)
            {
                this.row = row;
                kind = value.kind;
                number = value.number;
                text = value.text;
            }
        }

        // Numbers, text, errors, or the other way round; blanks last either way, and equal rows as they were.
        private readonly struct KeyOrder : IComparer<Key>
        {
            private readonly bool isDescending;

            public KeyOrder(bool isDescending) => this.isDescending = isDescending;

            public int Compare(Key a, Key b)
            {
                if (a.kind == SheetValueKind.Empty || b.kind == SheetValueKind.Empty)
                    return a.kind != SheetValueKind.Empty ? -1 : b.kind != SheetValueKind.Empty ? 1 : a.row.CompareTo(b.row);

                int order = a.kind != b.kind ? RankOf(a.kind).CompareTo(RankOf(b.kind))
                    : a.kind == SheetValueKind.Number ? a.number.CompareTo(b.number)
                    : string.Compare(a.text, b.text, StringComparison.CurrentCultureIgnoreCase);
                if (order == 0) return a.row.CompareTo(b.row);
                return isDescending ? -order : order;
            }

            private static int RankOf(SheetValueKind kind) => kind switch
            {
                SheetValueKind.Number => 0,
                SheetValueKind.Text => 1,
                _ => 2
            };
        }

        // The rows of a range as a column orders them, each by where it is now.
        internal static int[] Order(SheetPage page, in SheetRange range, int column, bool isDescending)
        {
            Key[] keys = new Key[range.bottom - range.top + 1];
            for (int i = 0; i < keys.Length; i++)
                keys[i] = new Key(range.top + i, SheetBook.calc.Value(page, range.top + i, column));
            keys.AsSpan().Sort(new KeyOrder(isDescending));

            int[] order = new int[keys.Length];
            for (int i = 0; i < keys.Length; i++) order[i] = keys[i].row;
            return order;
        }

        // What putting a layer's rows in an order changes, a moved formula's relative parts moved with it.
        internal static List<(int, int, string?, string?)> Moves(SheetLayer layer, in SheetRange range, int[] order)
        {
            List<(int, int, string?, string?)> moves = new List<(int, int, string?, string?)>(64);
            for (int i = 0; i < order.Length; i++)
            {
                int row = range.top + i;
                int from = order[i];
                if (from == row) continue;

                for (int c = range.left; c <= range.right; c++)
                {
                    string? before = layer.Get(row, c);
                    string? after = layer.Get(from, c);
                    if (SheetFormula.IsFormula(after)) after = SheetFormula.MoveRelative(after!, row - from, 0);
                    if (before != after) moves.Add((row, c, before, after));
                }
            }
            return moves;
        }

        // The same for the cells' formats; borders stay where they are.
        internal static List<(int, int, SheetFormat, SheetFormat)> FormatMoves(SheetPage page, in SheetRange range, int[] order)
        {
            List<(int, int, SheetFormat, SheetFormat)> moves = new List<(int, int, SheetFormat, SheetFormat)>();
            if (page.formats.Count == 0) return moves;

            for (int i = 0; i < order.Length; i++)
            {
                int row = range.top + i;
                if (order[i] == row) continue;

                for (int c = range.left; c <= range.right; c++)
                {
                    SheetFormat before = page.Format(row, c);
                    SheetFormat after = page.Format(order[i], c) with { borders = before.borders };
                    if (before != after) moves.Add((row, c, before, after));
                }
            }
            return moves;
        }
        #endregion
    }
}
