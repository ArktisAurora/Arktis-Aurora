using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.EditingBar
{
    // The bar over a planner.
    internal sealed class PlannerBar : BarFunctions
    {
        // the views in the menu's order
        private static readonly PlannerView[] views = { PlannerView.Board, PlannerView.Calendar, PlannerView.Gantt };

        // the choices' words, by enum value
        private static readonly string[] viewNames = Enum.GetNames<PlannerView>();
        private static readonly string[] zoomNames = Enum.GetNames<PlannerZoom>();
        private static readonly string[] spanNames = Enum.GetNames<CalendarSpan>();
        private static readonly string[] stepNames = { "Back", "Today", "Forward" };

        private readonly PlannerEditorControl editor;

        public PlannerBar(PlannerEditorControl editor) => this.editor = editor;

        internal override SlotState StateOf(BarSlot slot)
        {
            switch (slot)
            {
                case BarSlot.Undo or BarSlot.Redo: return new SlotState(SlotUse.One);
                case BarSlot.PlannerView: return new SlotState(SlotUse.Many, false, viewNames[(int)editor.view]);
                case BarSlot.PlannerNew: return new SlotState(SlotUse.Many);
                case BarSlot.PlannerZoom: return editor.view == PlannerView.Gantt ? new SlotState(SlotUse.Many, false, zoomNames[(int)editor.zoom]) : default;
                case BarSlot.PlannerSpan: return editor.view == PlannerView.Calendar ? new SlotState(SlotUse.Many, false, spanNames[(int)editor.span]) : default;
                case BarSlot.PlannerStep: return editor.view == PlannerView.Calendar ? new SlotState(SlotUse.Many) : default;
                default: return default;
            }
        }

        internal override void Run(BarSlot slot)
        {
            if (slot == BarSlot.Undo) editor.Undo();
            else if (slot == BarSlot.Redo) editor.Redo();
        }

        internal override void TakeFocus()
        {
            if (!editor.destroyed) UIEngine.SetActiveControl(editor);
        }

        internal override List<ContextMenuEntry> Menu(BarSlot slot)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(4);
            switch (slot)
            {
                case BarSlot.PlannerView:
                    for (int i = 0; i < views.Length; i++)
                    {
                        PlannerView view = views[i];
                        entries.Add(Entry(viewNames[(int)view], () => editor.ShowView(view)));
                    }
                    break;
                case BarSlot.PlannerNew:
                    entries.Add(PopupEntry("Ticket", editor.AddTicket));
                    entries.Add(PopupEntry("Category", editor.AddCategory));
                    break;
                case BarSlot.PlannerZoom:
                    for (int i = 0; i < zoomNames.Length; i++)
                    {
                        PlannerZoom zoom = (PlannerZoom)i;
                        entries.Add(Entry(zoomNames[i], () => editor.SetZoom(zoom)));
                    }
                    break;
                case BarSlot.PlannerSpan:
                    for (int i = 0; i < spanNames.Length; i++)
                    {
                        CalendarSpan span = (CalendarSpan)i;
                        entries.Add(Entry(spanNames[i], () => editor.ShowSpan(span)));
                    }
                    break;
                case BarSlot.PlannerStep:
                    entries.Add(new ContextMenuChoices(string.Empty, stepNames, static () => -1, Step));
                    break;
            }
            return entries;
        }

        // A menu row that does nothing once the planner is closed.
        private ContextMenuButton Entry(string text, Action action) =>
            new ContextMenuButton(text, () => { if (!editor.destroyed) action(); });

        // A row that opens a popup, once the menu has closed.
        private ContextMenuButton PopupEntry(string text, Action open) =>
            new ContextMenuButton(text, () => Engine.Post(() => { if (!editor.destroyed) open(); }));

        // Turns the calendar by the choice's place in stepNames.
        private void Step(int choice)
        {
            if (editor.destroyed) return;
            if (choice == 1) editor.GoToday();
            else editor.Step(choice - 1);
        }
    }
}
