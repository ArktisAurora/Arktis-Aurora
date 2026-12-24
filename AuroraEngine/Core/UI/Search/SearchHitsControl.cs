using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Graph;
using ArctisAurora.Core.UI.Notes;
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

    // The hits a list shows, each written as a row when it comes in view.
    internal interface IHitRows
    {
        int count { get; }

        SearchHitRow Row(int hit, int lettersBefore, int lettersAfter);
    }

    // The hits in one open document, in its order.
    internal sealed class DocumentRows : IHitRows
    {
        private readonly FindResult result;
        private readonly IFindable source;
        private readonly PaletteRole colour;
        private readonly string title;

        public int count => result.hits.Length;

        internal DocumentRows(FindResult result, IFindable source, PaletteRole colour, string title)
        {
            this.result = result;
            this.source = source;
            this.colour = colour;
            this.title = title;
        }

        public SearchHitRow Row(int index, int lettersBefore, int lettersAfter)
        {
            FindHit hit = result.hits[index];
            ref readonly FindPiece piece = ref result.pieces[hit.piece];
            string text = piece.text;
            int lineStart = text.LastIndexOf('\n', Math.Max(0, hit.start - 1)) + 1;
            if (lineStart > hit.start) lineStart = hit.start;
            int lineEnd = text.IndexOf('\n', hit.End);
            if (lineEnd < 0) lineEnd = text.Length;

            HitLine line = new HitLine(text, lineStart, lineEnd, hit.start, hit.length, false, lettersBefore, lettersAfter);
            return new SearchHitRow(colour, result.SectionOf(hit.piece) ?? title, HitLine.TagOf(piece.part), source.WhereOf(in piece), line.before, line.hit, line.after);
        }
    }

    // The hits in some vaults, closest first.
    internal sealed class VaultRows : IHitRows
    {
        private readonly VaultResult result;

        public int count => result.hits.Length;

        internal VaultRows(VaultResult result) => this.result = result;

        public SearchHitRow Row(int index, int lettersBefore, int lettersAfter)
        {
            ref readonly VaultHit hit = ref result.hits[index];
            HitLine line = new HitLine(hit.line, 0, hit.line.Length, hit.lineStart, hit.length, hit.isCut, lettersBefore, lettersAfter);
            return new SearchHitRow(hit.isFolder ? PaletteRole.Folder : GraphViewControl.RoleOf(hit.path), hit.isFolder ? Path.GetFileName(hit.path) : LinksPanelControl.NameOf(hit.path),
                HitLine.TagOf(hit.part), WhereOf(in hit), line.before, line.hit, line.after);
        }

        // A cell, else the folder it is in, with its vault when more than one is searched.
        private string WhereOf(in VaultHit hit)
        {
            if (!hit.isPathName && DocumentPieces.WhereOf(hit.path, hit.part, hit.place) is { Length: > 0 } cell) return cell;

            SearchVault vault = result.vaults[hit.vault];
            string folder = Path.GetRelativePath(vault.root, Path.GetDirectoryName(hit.path)!);
            if (folder == ".") return vault.name;

            folder = folder.Replace(Path.DirectorySeparatorChar.ToString(), " / ");
            return result.vaults.Length > 1 ? vault.name + " / " + folder : folder;
        }
    }

    // A hit's line, cut round it.
    internal readonly struct HitLine
    {
        internal readonly string before;
        internal readonly string hit;
        internal readonly string after;

        internal HitLine(string text, int lineStart, int lineEnd, int start, int length, bool isCut, int lettersBefore, int lettersAfter)
        {
            // a cut line starts at a word where one starts before the hit
            int from = Math.Max(lineStart, start - lettersBefore);
            if (from > lineStart || isCut)
            {
                int space = text.IndexOf(' ', from, start - from);
                if (space >= 0) from = space + 1;
            }

            int end = start + length;
            before = (from > lineStart || isCut ? "..." : "") + Shown(text, from, start);
            hit = Shown(text, start, Math.Min(end, start + lettersAfter));
            after = Shown(text, end, Math.Min(lineEnd, end + lettersAfter));
        }

        internal static string TagOf(FindPart part) => part switch
        {
            FindPart.Heading => "Heading",
            FindPart.Name => "Name",
            FindPart.Result => "Result",
            _ => ""
        };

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

        private IHitRows? listed;
        private int pickedHit = -1;
        private int hoveredHit = -1;

        // the rows in view as they were last written, a hit's at its number modulo the length
        private SearchHitRow[] written = new SearchHitRow[64];
        private int[] writtenHit = new int[64];

        private int Count => listed?.count ?? 0;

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

        // Lists what was found; null lists nothing.
        internal void Show(IHitRows? found)
        {
            listed = found;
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
                written[slot] = listed!.Row(hit, lettersBefore, lettersAfter);
                writtenHit[slot] = hit;
            }
            return ref written[slot];
        }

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
