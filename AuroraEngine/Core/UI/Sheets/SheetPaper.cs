using ArctisAurora.Core.UI.Document;
using System.Numerics;

namespace ArctisAurora.Core.UI.Sheets
{
    // The cells on one sheet of paper, the rows and columns repeated before them, and where the first is, in layout pixels.
    internal readonly record struct PaperCells(SheetRange cells, SheetRows? rows, SheetRows? columns, Vector2 corner);

    // Lays a sheet's pages out on paper, down and then across.
    public static class SheetPaper
    {
        // the smallest a page is made to fit, in percent, and what rounding may add to a sheet of paper, in pixels
        private const int leastFit = 1;
        private const float slack = 0.01f;

        // What each sheet of paper of a document draws, and the page it is of; a page with nothing in it takes none.
        public static RecordedPage[] Pages(SheetEditorControl editor, out SheetPage[] owners)
        {
            List<RecordedPage> recorded = new List<RecordedPage>(editor.document.pages.Count);
            List<SheetPage> of = new List<SheetPage>(editor.document.pages.Count);
            foreach (SheetPage page in editor.document.pages)
            {
                Record(editor, page, recorded);
                while (of.Count < recorded.Count) of.Add(page);
            }
            owners = of.ToArray();
            return recorded.ToArray();
        }

        private static void Record(SheetEditorControl editor, SheetPage page, List<RecordedPage> into)
        {
            SheetPrint print = page.print ?? new SheetPrint();
            if (Filled(page) is not SheetRange filled) return;

            SheetRange area = print.area ?? filled;
            float[] heights = Sizes(page, false, area.top, area.bottom);
            float[] widths = Sizes(page, true, area.left, area.right);
            if (Total(heights) <= 0f) return;

            PageLayout paper = print.paper;
            Vector2 size = paper.SizePx();
            Vector2 corner = new Vector2(paper.marginLeft, paper.marginTop) * PageLayout.PxPerMm;
            Vector2 room = size - corner - new Vector2(paper.marginRight, paper.marginBottom) * PageLayout.PxPerMm;

            float repeatHeight = print.repeatRows is SheetRows rows ? Total(Sizes(page, false, rows.first, rows.last)) : 0f;
            float repeatWidth = print.repeatColumns is SheetRows columns ? Total(Sizes(page, true, columns.first, columns.last)) : 0f;
            float scale = MathF.Min(print.scale / 100f, MathF.Min(room.X / (repeatWidth + Largest(widths)), room.Y / (repeatHeight + Largest(heights))));

            List<int> rowStarts = new List<int>();
            List<int> columnStarts = new List<int>();
            bool isFitted = print.IsFitted;
            for (int percent = isFitted ? 100 : leastFit; percent >= leastFit; percent--)
            {
                float tried = isFitted ? MathF.Min(scale, percent / 100f) : scale;
                Break(heights, area.top, room.Y / tried, print.repeatRows, repeatHeight, rowStarts);
                Break(widths, area.left, room.X / tried, print.repeatColumns, repeatWidth, columnStarts);
                bool isFitting = (print.pagesWide == 0 || columnStarts.Count <= print.pagesWide) && (print.pagesTall == 0 || rowStarts.Count <= print.pagesTall);
                if (!isFitted || isFitting || percent == leastFit)
                {
                    scale = tried;
                    break;
                }
            }

            float zoom = PdfExport.zoom;
            LayoutRect sheet = new LayoutRect(0f, 0f, size.X * zoom / scale, size.Y * zoom / scale);
            SheetControl grid = new SheetControl(editor, page, true) { paletteName = "print", alpha = 0f };
            try
            {
                grid.Measure(new Vector2(float.MaxValue, float.MaxValue));
                for (int c = 0; c < columnStarts.Count; c++)
                    for (int r = 0; r < rowStarts.Count; r++)
                    {
                        int top = page.NextShown(rowStarts[r]);
                        int bottom = page.PreviousShown(r + 1 < rowStarts.Count ? rowStarts[r + 1] - 1 : area.bottom);
                        if (bottom < top) continue;

                        SheetRange cells = new SheetRange(top, columnStarts[c], bottom, c + 1 < columnStarts.Count ? columnStarts[c + 1] - 1 : area.right);
                        grid.Lay(new PaperCells(cells,
                            print.repeatRows is SheetRows above && above.last < top ? above : null,
                            print.repeatColumns is SheetRows beside && beside.last < cells.left ? beside : null,
                            corner * zoom / scale), sheet);
                        into.Add(new RecordedPage(Drawn(grid), sheet, PdfExport.ptPerPx * scale));
                    }
            }
            finally
            {
                grid.Destroy();
            }
        }

        private static List<DrawItem> Drawn(SheetControl grid)
        {
            DrawRecorder recorder = new DrawRecorder();
            try
            {
                UIEngine.recorder = recorder;
                UIEngine.Collect(grid, Control.rootDepth);
            }
            finally
            {
                UIEngine.recorder = null;
            }
            return recorder.items;
        }

        // The cells from the first to the last that shows a value, a fill or a border; null when none does.
        private static SheetRange? Filled(SheetPage page)
        {
            int bottom = -1;
            int right = -1;
            foreach (SheetLayer layer in page.layers)
            {
                if (!layer.visible) continue;
                foreach (long key in layer.cells.Keys)
                {
                    bottom = Math.Max(bottom, SheetDocument.RowOf(key));
                    right = Math.Max(right, SheetDocument.ColumnOf(key));
                }
            }
            foreach ((long key, SheetFormat format) in page.formats)
            {
                if (format.fill == null && format.borders == default) continue;
                bottom = Math.Max(bottom, SheetDocument.RowOf(key));
                right = Math.Max(right, SheetDocument.ColumnOf(key));
            }
            if (bottom < 0) return null;
            return page.Whole(new SheetRange(0, 0, bottom, right));
        }

        // The sizes of a run of rows or columns, in pixels; a hidden row has none.
        private static float[] Sizes(SheetPage page, bool column, int first, int last)
        {
            float[] sizes = new float[last - first + 1];
            for (int i = 0; i < sizes.Length; i++)
                sizes[i] = column ? page.ColumnWidth(first + i) : page.IsHidden(first + i) ? 0f : page.RowHeight(first + i);
            return sizes;
        }

        private static float Total(float[] sizes)
        {
            float total = 0f;
            for (int i = 0; i < sizes.Length; i++) total += sizes[i];
            return total;
        }

        private static float Largest(float[] sizes)
        {
            float largest = 0f;
            for (int i = 0; i < sizes.Length; i++) largest = MathF.Max(largest, sizes[i]);
            return largest;
        }

        // Fills starts with the first row (or column) of each sheet of paper; one past the repeated ones gives them their room.
        private static void Break(float[] sizes, int first, float room, SheetRows? repeat, float repeated, List<int> starts)
        {
            starts.Clear();
            int repeatLast = repeat is SheetRows run ? run.last : int.MaxValue;
            for (int i = 0; i < sizes.Length;)
            {
                starts.Add(first + i);
                float left = room + slack - (repeatLast < first + i ? repeated : 0f);
                float taken = sizes[i++];
                while (i < sizes.Length && taken + sizes[i] <= left) taken += sizes[i++];
            }
        }
    }
}
