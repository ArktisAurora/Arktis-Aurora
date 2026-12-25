using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Text;

namespace ArctisAurora.Core.UI.Notes
{
    // One heading of the outline panel, or the line standing in for a file that has none.
    public readonly struct OutlineItem : IListItem
    {
        public readonly string text;

        // levels below the first
        public readonly int depth;
        public readonly bool isNone;

        // its place among the headings, as two can read the same
        public readonly int place;
        public object Key { get; }

        public OutlineItem(int place, string text, int depth, bool isNone = false)
        {
            Key = place;
            this.place = place;
            this.text = text;
            this.depth = depth;
            this.isNone = isNone;
        }
    }

    // The headings of the focused pane's note. A press on one goes to it.
    [A_XSDType("OutlinePanel", "UI")]
    public sealed class OutlinePanelControl : StackPanelControl, ISidePanel
    {
        private static readonly OutlineItem[] none = { new OutlineItem(0, "No headings", 0, true) };

        private readonly ContainerControl rows;
        private readonly Action<TabToolsControl.TabToolButton> goTo;
        private WorkspaceControl? workspace;

        // the note whose headings show, and its version when they were read
        private DocumentEditorControl? editor;
        private int version;

        // the headings shown and the block each one is, reused from one note to the next
        private OutlineItem[] headings = Array.Empty<OutlineItem>();
        private int[] headingBlocks = Array.Empty<int>();
        private int count;

        public override bool takesActiveControl => false;

        public OutlinePanelControl()
        {
            ControlParts.Build(this);
            rows = (ContainerControl)FindByName("OutlinePanel.Rows");
            goTo = GoTo;
            rows.Fill<OutlineItem>(none);
        }

        public void Opened()
        {
            SetTicking(true);
            Follow(Focused());
        }

        public void Closed() => SetTicking(false);

        // Follows the focused pane's note and its edits.
        public override void OnTick()
        {
            base.OnTick();
            DocumentEditorControl? focused = Focused();
            if (ReferenceEquals(focused, editor) && (focused == null || focused.version == version)) return;

            Follow(focused);
        }

        private DocumentEditorControl? Focused()
        {
            if (workspace == null || workspace.destroyed) workspace = WorkspaceControl.Beside(this);
            return workspace?.FocusedEditor() is DocumentEditorControl { activeDocument: not null } note ? note : null;
        }

        private void Follow(DocumentEditorControl? note)
        {
            editor = note;
            version = note?.version ?? 0;
            if (!Read(note?.activeDocument)) return;

            if (count == 0)
            {
                rows.Fill<OutlineItem>(none);
                return;
            }
            rows.Fill<OutlineItem>(headings.AsSpan(0, count));
            for (int i = 0; i < count; i++)
                ((TabToolsControl.TabToolButton)((Control)rows.children[i]).FindByName("OutlinePanel.Open")).pressed = goTo;
        }

        // Reads a note's headings; false when they read as the ones shown.
        private bool Read(RichTextDocument? document)
        {
            int before = count;
            count = 0;
            if (document == null) return before != 0;

            List<NoteBlock> blocks = document.Blocks();
            int found = 0;
            for (int i = 0; i < blocks.Count; i++)
                if (NoteHeadings.IsHeading(blocks[i].stylingType)) found++;
            if (headings.Length < found)
            {
                Array.Resize(ref headings, found);
                Array.Resize(ref headingBlocks, found);
            }

            bool isChanged = found != before;
            for (int i = 0; i < blocks.Count; i++)
            {
                NoteBlock block = blocks[i];
                if (!NoteHeadings.IsHeading(block.stylingType)) continue;

                string text = (block.run.text ?? string.Empty).Trim();
                int depth = block.stylingType - TextStyleType.Heading1;
                headingBlocks[count] = i;
                if (count >= before || headings[count].depth != depth || headings[count].text != text)
                {
                    headings[count] = new OutlineItem(count, text, depth);
                    isChanged = true;
                }
                count++;
            }
            return isChanged;
        }

        private void GoTo(TabToolsControl.TabToolButton button)
        {
            if (editor == null || editor.destroyed || !ItemList.TryItem(button, out OutlineItem item) || item.isNone) return;

            editor.GoTo(headingBlocks[item.place], 0);
            editor.FocusCaret();
        }
    }
}
