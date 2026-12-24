using ArctisAurora.Core.UI.Planner;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.EditingBar
{
    // The bar over the full calendar: undo and redo in the list last edited there.
    internal sealed class AppCalendarBar : BarFunctions
    {
        private readonly AppCalendarControl editor;

        public AppCalendarBar(AppCalendarControl editor) => this.editor = editor;

        internal override SlotState StateOf(BarSlot slot) =>
            slot is BarSlot.Undo or BarSlot.Redo && editor.canUndo ? new SlotState(SlotUse.One) : default;

        internal override void Run(BarSlot slot)
        {
            if (slot == BarSlot.Undo) editor.Undo();
            else if (slot == BarSlot.Redo) editor.Redo();
        }

        internal override void TakeFocus()
        {
            if (!editor.destroyed) UIEngine.SetActiveControl(editor.calendar);
        }
    }
}
