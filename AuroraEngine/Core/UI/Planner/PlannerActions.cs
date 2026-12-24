using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.Planner
{
    // Keybind and menu actions for planners and the full calendar. Each does nothing unless one holds the active control.
    public static class PlannerActions
    {
        [A_XSDActionDependency("Planner.Undo", "Input", "Reverses the last change to the planner")]
        public static void Undo()
        {
            Editor()?.Undo();
            Calendar()?.Undo();
        }

        [A_XSDActionDependency("Planner.Redo", "Input", "Reapplies the last change undone in the planner")]
        public static void Redo()
        {
            Editor()?.Redo();
            Calendar()?.Redo();
        }

        [A_XSDActionDependency("Planner.Delete", "Input", "Deletes the selected ticket")]
        public static void Delete()
        {
            Editor()?.DeleteSelected();
            Calendar()?.DeleteSelected();
        }

        [A_XSDActionDependency("Planner.Edit", "Input", "Opens the selected ticket's popup")]
        public static void Edit()
        {
            OpenPopup(static editor => editor.EditSelected());
            if (Calendar() is AppCalendarControl calendar) Engine.Post(() => { if (!calendar.destroyed) calendar.EditSelected(); });
        }

        [A_XSDActionDependency("Planner.ToggleDone", "Input", "Ticks the selected ticket done, or unticks it")]
        public static void ToggleDone()
        {
            Editor()?.ToggleSelectedDone();
            Calendar()?.ToggleSelectedDone();
        }

        [A_XSDActionDependency("Planner.Collapse", "Input", "Folds away the expanded ticket's description")]
        public static void Collapse()
        {
            Editor()?.Expand(null);
            Calendar()?.Expand(null);
        }

        [A_XSDActionDependency("Planner.EditCategory", "Input", "Opens the popup of the category last pressed on")]
        public static void EditCategory() => OpenPopup(static editor => editor.EditPickedCategory());

        [A_XSDActionDependency("Planner.AddTicketHere", "Input", "Opens the popup for a new ticket in the category last pressed on")]
        public static void AddTicketHere() => OpenPopup(static editor => editor.AddTicketToPickedCategory());

        [A_XSDActionDependency("Planner.DeleteCategoryWithTickets", "Input", "Asks, then deletes the category last pressed on and all its tickets")]
        public static void DeleteCategoryWithTickets() => Editor()?.ConfirmDeletePickedCategory();

        [A_XSDActionDependency("Planner.AddCategory", "Input", "Opens the popup for a new category")]
        public static void AddCategory() => OpenPopup(static editor => editor.AddCategory());

        [A_XSDActionDependency("Planner.Save", "Input", "Writes the planner back to its file")]
        public static void Save() => Editor()?.Save();

        // Opens a planner popup once the menu it was picked from has closed.
        private static void OpenPopup(Action<PlannerEditorControl> open)
        {
            PlannerEditorControl? editor = Editor();
            if (editor != null) Engine.Post(() => { if (!editor.destroyed) open(editor); });
        }

        internal static PlannerEditorControl? Editor() => Nearest<PlannerEditorControl>();

        private static AppCalendarControl? Calendar() => Nearest<AppCalendarControl>();

        // Nearest one at or above the active control; null while a text box in it is typed in.
        private static T? Nearest<T>() where T : Control
        {
            for (Control? control = UIEngine.activeControl; control != null; control = control.parent as Control)
            {
                if (control is ITextField { isEditing: true }) return null;
                if (control is T found) return found;
            }
            return null;
        }
    }
}
