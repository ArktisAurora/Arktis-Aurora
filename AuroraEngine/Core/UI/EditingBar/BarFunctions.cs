using ArctisAurora.Core.UI.Menus;

namespace ArctisAurora.Core.UI.EditingBar
{
    // What one editor does with the bar's slots.
    public abstract class BarFunctions
    {
        // Reads the selection once, before the slots ask for their states.
        internal virtual void Refresh(EditingBarControl bar) { }

        internal abstract SlotState StateOf(BarSlot slot);

        // A press on the slot itself.
        internal abstract void Run(BarSlot slot);

        // Every function the editor gives a slot that has more than one.
        internal virtual List<ContextMenuEntry> Menu(BarSlot slot) => new List<ContextMenuEntry>();

        // Gives the caret back to the editor after a panel had it.
        internal abstract void TakeFocus();
    }
}
