using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Text;

namespace ArctisAurora.Core.UI.Notes
{
    // One heading of a table of contents.
    public readonly struct TocItem : IListItem
    {
        public readonly string text;

        // levels below the first
        public readonly int depth;

        // stands in for the headings of a note that has none
        public bool isNone { get; init; }

        // its place among the headings, as two can read the same
        public object Key { get; }

        public TocItem(int place, string text, int depth)
        {
            Key = place;
            this.text = text;
            this.depth = depth;
        }
    }

    // A note's live table of contents: a row per heading down to its depth, a press shows the heading.
    [A_XSDType("Toc", "UI")]
    public sealed class TocControl : StackPanelControl
    {
        public NoteToc note { get; private set; } = null!;

        // the one row of a note without headings
        private static readonly TocItem[] none = { new TocItem(0, "", 0) { isNone = true } };

        // the headings the rows show
        private TocItem[] headings = Array.Empty<TocItem>();

        // what the rows' authored sizes are multiplied by
        private float zoom = 1f;

        // how far the page gaps above each row move it down
        private float[] gaps = Array.Empty<float>();

        // The table of contents of a note's node, built from its document.
        public static TocControl Of(NoteToc note)
        {
            TocControl toc = (TocControl)ParseXML("toc");
            toc.note = note;
            return toc;
        }

        // Fills the rows when the headings differ from those shown; false when nothing changed.
        public bool Rebuild(List<NoteBlock> blocks)
        {
            int count = 0;
            for (int i = 0; i < blocks.Count; i++)
                if (Level(blocks[i]) > 0) count++;

            if (children.Count > 0 && count == headings.Length && Matches(blocks)) return false;

            // rows that keep their controls, scaled already
            int kept = Math.Min(headings.Length, count);
            headings = new TocItem[count];
            int at = 0;
            for (int i = 0; i < blocks.Count; i++)
            {
                int level = Level(blocks[i]);
                if (level == 0) continue;
                headings[at] = new TocItem(at, TextOf(blocks[i]), level - 1);
                at++;
            }
            Fill<TocItem>(count > 0 ? headings : none);
            for (int i = kept; i < children.Count; i++)
                ((Control)children[i]).ScaleBy(zoom);
            return true;
        }

        // The heading texts the rows show, in order.
        public string[] Entries
        {
            get
            {
                string[] texts = new string[headings.Length];
                for (int i = 0; i < texts.Length; i++)
                    texts[i] = headings[i].text;
                return texts;
            }
        }

        private bool Matches(List<NoteBlock> blocks)
        {
            int at = 0;
            for (int i = 0; i < blocks.Count; i++)
            {
                int level = Level(blocks[i]);
                if (level == 0) continue;
                if (headings[at].depth != level - 1 || headings[at].text != TextOf(blocks[i])) return false;
                at++;
            }
            return true;
        }

        private static string TextOf(NoteBlock block) => (block.run.text ?? string.Empty).Trim();

        // A heading's level within the depth; 0 for anything else.
        private int Level(NoteBlock block)
        {
            if (!NoteHeadings.IsHeading(block.stylingType)) return 0;
            int level = block.stylingType - TextStyleType.Heading1 + 1;
            return level <= note.depth ? level : 0;
        }

        #region ---- layout ----
        internal void SetZoom(float value)
        {
            if (value == zoom) return;

            for (int i = 0; i < children.Count; i++)
                ((Control)children[i]).ScaleBy(value / zoom);
            zoom = value;
        }

        internal float FirstRowHeight => RowHeight(0);

        private float RowHeight(int row)
        {
            Control control = (Control)children[row];
            return control.DesiredSize.Y + control.margin.totalVertical;
        }

        // Moves each row that would cross a page break to the next page; returns the table's height.
        internal float Paginate(float top, PageBands bands, PageSpace? space)
        {
            if (gaps.Length < children.Count) gaps = new float[children.Count];

            float y = top + padding.top;
            float moved = 0f;
            for (int i = 0; i < children.Count; i++)
            {
                float height = RowHeight(i);
                if (i > 0)
                {
                    y += Spacing;
                    float pushed = space?.Push(bands, y, height) ?? bands.Push(y, height);
                    moved += pushed - y;
                    y = pushed;
                }
                gaps[i] = moved;
                y += height;
            }
            return y + padding.bottom - top;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            base.ArrangeCore(finalRect);
            for (int i = 0; i < children.Count; i++)
            {
                if (gaps[i] == 0f) continue;

                Control row = (Control)children[i];
                LayoutRect at = row.arrangedRect;
                row.Arrange(new LayoutRect(at.x, at.y + gaps[i], at.width, at.height));
            }
        }
        #endregion

        [A_XSDActionDependency("Toc.Show", "UI", "Puts the caret on the heading whose row was clicked")]
        public static void ShowPressed()
        {
            if (!ItemList.TryItem(UIEngine.pressTarget, out TocItem item)) return;

            for (Control? c = UIEngine.pressTarget; c != null; c = c.parent as Control)
                if (c is TocControl toc)
                {
                    toc.Show(item.text);
                    return;
                }
        }

        // Puts the editor's caret on the heading.
        public bool Show(string heading)
        {
            for (Control? c = parent as Control; c != null; c = c.parent as Control)
                if (c is DocumentEditorControl editor) return editor.ShowHeading(heading);
            return false;
        }
    }
}
