using ArctisAurora.Core.UI.Document;

namespace ArctisAurora.Core.UI.Sheets
{
    // How a page goes on paper. A page's is replaced whole, never written through.
    public sealed class SheetPrint
    {
        public const int leastScale = 10;
        public const int mostScale = 400;
        public const int mostPages = 1000;

        public PageLayout paper = new PageLayout();

        // the cells that print; null is every used one
        public SheetRange? area;

        // rows and columns printed again on every sheet of paper after their own
        public SheetRows? repeatRows;
        public SheetRows? repeatColumns;

        // percent, or the sheets of paper to fit in across and down, 0 for any number
        public int scale = 100;
        public int pagesWide;
        public int pagesTall;

        public bool hasGridLines;

        public bool IsFitted => pagesWide > 0 || pagesTall > 0;

        public SheetPrint Clone()
        {
            SheetPrint copy = (SheetPrint)MemberwiseClone();
            copy.paper = paper.Clone();
            return copy;
        }

        // These settings after rows or columns were inserted at an index.
        public SheetPrint Shifted(bool column, int at, int count)
        {
            SheetPrint moved = Clone();
            if (area is SheetRange range)
                moved.area = column
                    ? range with { left = Moved(range.left, at, count), right = Moved(range.right, at, count) }
                    : range with { top = Moved(range.top, at, count), bottom = Moved(range.bottom, at, count) };

            ref SheetRows? repeat = ref (column ? ref moved.repeatColumns : ref moved.repeatRows);
            if (repeat is SheetRows run) repeat = new SheetRows(Moved(run.first, at, count), Moved(run.last, at, count));
            return moved;
        }

        private static int Moved(int index, int at, int count) => index >= at ? index + count : index;

        // These settings after a cut; what it took whole is no longer set.
        public SheetPrint Cut(bool column, SheetCut cut)
        {
            SheetPrint moved = Clone();
            if (area is SheetRange range)
            {
                int first = column ? range.left : range.top;
                int last = column ? range.right : range.bottom;
                if (!cut.Move(ref first, ref last)) moved.area = null;
                else moved.area = column ? range with { left = first, right = last } : range with { top = first, bottom = last };
            }

            ref SheetRows? repeat = ref (column ? ref moved.repeatColumns : ref moved.repeatRows);
            if (repeat is SheetRows run)
            {
                (int first, int last) = run;
                repeat = cut.Move(ref first, ref last) ? new SheetRows(first, last) : null;
            }
            return moved;
        }
    }
}
