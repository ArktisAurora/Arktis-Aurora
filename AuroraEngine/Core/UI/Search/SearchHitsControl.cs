using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;
using System.Numerics;

namespace ArctisAurora.Core.UI.Search
{
    // One hit as its row shows it: what it is in and where, and its line cut round it.
    public readonly struct SearchHitRow
    {
        public readonly PaletteRole colour;
        public readonly string section;
        public readonly string tag;
        public readonly string where;
        public readonly string before;
        public readonly string hit;
        public readonly string after;

        public bool hasTag => tag.Length > 0;

        internal SearchHitRow(PaletteRole colour, string section, string tag, string where, string before, string hit, string after)
        {
            this.colour = colour;
            this.section = section;
            this.tag = tag;
            this.where = where;
            this.before = before;
            this.hit = hit;
            this.after = after;
        }
    }

    // The hits of a search as rows of one height; only those in view have controls.
    [A_XSDType("SearchHits", "UI")]
    public sealed class SearchHitsControl : ContainerControl
    {
        [A_XSDElementProperty("RowHeight", "UI", "Height of one hit's row in pixels.")]
        public float rowHeight;
        [A_XSDElementProperty("Before", "UI", "The most letters of its line shown before a hit.")]
        public int lettersBefore;
        [A_XSDElementProperty("After", "UI", "The most letters shown of a hit and of its line after it.")]
        public int lettersAfter;

        private static readonly Vector2 unbounded = new Vector2(float.MaxValue, float.MaxValue);

        // Runs with the hit whose row was pressed.
        internal Action<int>? pressed;

        // what it draws, in SearchPanel.ui.axml
        private readonly List<PartsControl> parts = new List<PartsControl>(3);
        private PartsControl hover = null!;
        private PartsControl picked = null!;
        private PartsControl rows = null!;

        private FindResult? result;
        private IFindable? source;
        private PaletteRole colour;
        private string title = "";
        private int pickedHit = -1;
        private int hoveredHit = -1;

        // the rows in view as they were last written, a hit's at its number modulo the length
        private SearchHitRow[] written = new SearchHitRow[64];
        private int[] writtenHit = new int[64];

        private int Count => result?.hits.Length ?? 0;

        public override bool takesActiveControl => false;

        // Finds its parts once they are read.
        internal void Attach()
        {
            hover = (PartsControl)FindByName("SearchHits.Hover");
            picked = (PartsControl)FindByName("SearchHits.Picked");
            rows = (PartsControl)FindByName("SearchHits.Rows");
            parts.Add(hover);
            parts.Add(picked);
            parts.Add(rows);
        }

        // The document whose hits are listed next.
        internal void Describe(IFindable? source, PaletteRole colour, string title)
        {
            this.source = source;
            this.colour = colour;
            this.title = title;
        }

        // Lists what was found; null lists nothing.
        internal void Show(FindResult? result)
        {
            this.result = result;
            hoveredHit = -1;
            Array.Fill(writtenHit, -1);
            InvalidateLayout();
        }

        internal void Pick(int hit)
        {
            pickedHit = hit;
            InvalidateArrange();
        }

        internal void ScrollToPicked()
        {
            if (pickedHit >= 0 && pickedHit < Count && parent is ScrollableControl scroller) scroller.ScrollIntoView(RowRect(pickedHit));
        }

        #region ---- rows ----
        private ref readonly SearchHitRow RowOf(int hit)
        {
            int slot = hit % written.Length;
            if (writtenHit[slot] != hit)
            {
                written[slot] = Write(hit);
                writtenHit[slot] = hit;
            }
            return ref written[slot];
        }

        private SearchHitRow Write(int index)
        {
            FindHit hit = result!.hits[index];
            ref readonly FindPiece piece = ref result.pieces[hit.piece];
            string text = piece.text;
            int lineStart = text.LastIndexOf('\n', Math.Max(0, hit.start - 1)) + 1;
            if (lineStart > hit.start) lineStart = hit.start;
            int lineEnd = text.IndexOf('\n', hit.End);
            if (lineEnd < 0) lineEnd = text.Length;

            // a cut line starts at a word where one starts before the hit
            int from = Math.Max(lineStart, hit.start - lettersBefore);
            if (from > lineStart)
            {
                int space = text.IndexOf(' ', from, hit.start - from);
                if (space >= 0) from = space + 1;
            }

            string tag = piece.part switch
            {
                FindPart.Heading => "Heading",
                FindPart.Name => "Name",
                FindPart.Result => "Result",
                _ => ""
            };
            return new SearchHitRow(colour, result.SectionOf(hit.piece) ?? title, tag, source!.WhereOf(in piece),
                (from > lineStart ? "..." : "") + Shown(text, from, hit.start),
                Shown(text, hit.start, Math.Min(hit.End, hit.start + lettersAfter)),
                Shown(text, hit.End, Math.Min(lineEnd, hit.End + lettersAfter)));
        }

        // Text without the characters a line does not show.
        private static string Shown(string text, int from, int to)
        {
            ReadOnlySpan<char> part = text.AsSpan(from, Math.Max(0, to - from));
            bool isPlain = true;
            for (int i = 0; i < part.Length; i++)
                if (IsUnshown(part[i])) isPlain = false;
            if (isPlain) return part.ToString();

            char[] shown = new char[part.Length];
            int count = 0;
            for (int i = 0; i < part.Length; i++)
                if (!IsUnshown(part[i])) shown[count++] = part[i];
                else if (part[i] is '\n' or '\t') shown[count++] = ' ';
            return new string(shown, 0, count);
        }

        private static bool IsUnshown(char c) =>
            c is '\n' or '\r' or '\t' or '\uFFFC' || c == TextMeasurer.SoftHyphen || TextMeasurer.IsZeroWidthBreak(c);

        private LayoutRect RowRect(int hit) => new LayoutRect(arrangedRect.x, arrangedRect.y + hit * rowHeight, arrangedRect.width, rowHeight);
        #endregion

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            for (int i = 0; i < parts.Count; i++) parts[i].Measure(availableSize);
            arrange.desired = new Vector2(availableSize.X, Count * rowHeight);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            for (int i = 0; i < parts.Count; i++) parts[i].Arrange(finalRect);

            LayoutRect view = parent is ScrollableControl scroller ? scroller.arrangedRect : finalRect;
            int first = Math.Max(0, (int)((view.y - finalRect.y) / rowHeight));
            int last = Math.Min(Count - 1, (int)((view.Bottom - finalRect.y) / rowHeight));
            if (last - first >= written.Length)
            {
                written = new SearchHitRow[(last - first + 1) * 2];
                writtenHit = new int[written.Length];
                Array.Fill(writtenHit, -1);
            }

            for (int hit = first; hit <= last; hit++)
            {
                LayoutRect rect = RowRect(hit);
                if (hit == pickedHit) picked.Next().Arrange(rect);
                else if (hit == hoveredHit) hover.Next().Arrange(rect);
                Control row = rows.Next(in RowOf(hit));
                row.Measure(unbounded);
                row.Arrange(rect);
            }
            for (int i = 0; i < parts.Count; i++) parts[i].Settle(finalRect);
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
        #endregion

        #region ---- pointer ----
        private int HitAt(Vector2 point)
        {
            int hit = (int)MathF.Floor((point.Y - arrangedRect.y) / rowHeight);
            return hit >= 0 && hit < Count ? hit : -1;
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            base.OnPointerPress(e);
            if (e.button == PointerEvent.leftButton && HitAt(e.point) is int hit and >= 0) pressed?.Invoke(hit);
            return true;
        }

        public override bool OnPointerMove(PointerEvent e)
        {
            Hover(HitAt(e.point));
            return base.OnPointerMove(e);
        }

        public override bool OnPointerExit(PointerEvent e)
        {
            Hover(-1);
            return base.OnPointerExit(e);
        }

        private void Hover(int hit)
        {
            if (hit == hoveredHit) return;

            hoveredHit = hit;
            InvalidateArrange();
        }
        #endregion
    }
}
