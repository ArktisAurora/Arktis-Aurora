using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using System.Globalization;
using System.Numerics;

namespace ArctisAurora.Core.UI.Sheets
{
    // Columns and rows to add to a fixed sheet, asked in a popup at the + edge that was right-clicked.
    internal sealed class SheetGrowPopup
    {
        private const string document = "sheet-grow";

        private readonly SheetEditorControl editor;
        private readonly Control from;
        private readonly Control content;
        private readonly TextBoxControl horizontal;
        private readonly TextBoxControl vertical;
        private bool done;

        // the popup being edited; null when none is open
        private static SheetGrowPopup? open;

        private SheetGrowPopup(SheetEditorControl editor, Control from)
        {
            this.editor = editor;
            this.from = from;
            content = Control.ParseXML(document);
            horizontal = (TextBoxControl)content.FindByName("Horizontal");
            vertical = (TextBoxControl)content.FindByName("Vertical");
        }

        // Opens with the rows box focused when vertical, else the columns box.
        public static void Open(SheetEditorControl editor, Control from, Vector2 point, bool vertical) =>
            new SheetGrowPopup(editor, from).Show(point, vertical);

        // Focuses the other box; false when no popup is open.
        public static bool Tab()
        {
            if (open == null || open.done) return false;
            TextBoxControl next = ReferenceEquals(UIEngine.activeControl, open.horizontal) ? open.vertical : open.horizontal;
            UIEngine.SetActiveControl(next);
            next.Focus();
            return true;
        }

        private void Show(Vector2 point, bool rows)
        {
            foreach (TextBoxControl box in new[] { horizontal, vertical })
            {
                box.onCommit = _ => Finish();
                box.onCancel = Cancel;
            }
            ContextMenus.Open(new List<ContextMenuEntry> { new ContextMenuContent(content) }, from, point, onClosed: Cancel);

            TextBoxControl first = rows ? vertical : horizontal;
            UIEngine.SetActiveControl(first);
            first.Focus();
            open = this;
        }

        private void Finish()
        {
            if (done) return;
            Close();
            editor.Grow(Count(vertical), Count(horizontal));
        }

        private void Cancel()
        {
            if (done) return;
            Close();
        }

        private void Close()
        {
            done = true;
            if (open == this) open = null;
            ContextMenus.Close();
            UIEngine.SetActiveControl(from);
        }

        private static int Count(TextBoxControl box) =>
            int.TryParse(box.text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;
    }
}
