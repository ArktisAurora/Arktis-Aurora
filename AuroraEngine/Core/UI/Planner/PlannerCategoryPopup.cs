using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    // A category's name and colour in a popup; Enter or Apply writes them as one step, Delete removes the category.
    internal sealed class PlannerCategoryPopup
    {
        private const string popup = "planner-category";

        private readonly PlannerEditorControl editor;
        private readonly Control from;
        private readonly PlannerCategory? category;
        private readonly Control content;
        private readonly TextBoxControl name;
        private string colorHex;
        private bool done;

        private PlannerCategoryPopup(PlannerEditorControl editor, Control from, PlannerCategory? category)
        {
            this.editor = editor;
            this.from = from;
            this.category = category;
            colorHex = category?.colorHex ?? PlannerDocument.defaultColor;
            content = Control.ParseXML(popup);
            name = (TextBoxControl)content.FindByName("Name");
        }

        // Opens on a category, or on a new one when category is null.
        public static void Open(PlannerEditorControl editor, Control from, Vector2 point, PlannerCategory? category) =>
            new PlannerCategoryPopup(editor, from, category).Show(point);

        private void Show(Vector2 point)
        {
            name.text = category?.name ?? "New category";
            name.onCommit = _ => Finish();
            name.onCancel = Cancel;

            ColorPickerControl picker = (ColorPickerControl)content.FindByName("Colour");
            picker.hex = colorHex;
            picker.onPicked = hex => colorHex = hex;

            Control delete = content.FindByName("Delete");
            if (category != null && editor.document.categories.Count > 1) BindLeftPress(delete, Delete);
            else delete.Hide();
            BindLeftPress(content.FindByName("Apply"), Finish);

            ContextMenus.Open(new List<ContextMenuEntry> { new ContextMenuContent(content) }, from, point, onClosed: Cancel);
            UIEngine.SetActiveControl(name);
            name.Focus();
        }

        private static void BindLeftPress(Control button, Action press) =>
            button.RegisterOnPress(e =>
            {
                if (e.button != PointerEvent.leftButton) return false;
                press();
                return true;
            });

        private void Finish()
        {
            if (done) return;
            Close();
            string trimmed = name.text.Trim();
            editor.ApplyCategory(category, trimmed.Length > 0 ? trimmed : category?.name ?? "New category", colorHex);
        }

        private void Delete()
        {
            if (done || category == null) return;
            Close();
            editor.DeleteCategory(category);
        }

        private void Cancel()
        {
            if (done) return;
            Close();
        }

        private void Close()
        {
            done = true;
            ContextMenus.Close();
            UIEngine.SetActiveControl(from);
        }
    }
}
