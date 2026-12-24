using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.EditingBar
{
    // The bar over a planner, or over a list note shown as one.
    internal sealed class PlannerBar : BarFunctions
    {
        // the views in the menu's order
        private static readonly PlannerView[] views = { PlannerView.Board, PlannerView.Calendar, PlannerView.Gantt };

        // the choices' words, by enum value
        private static readonly string[] viewNames = Enum.GetNames<PlannerView>();
        private static readonly string[] zoomNames = Enum.GetNames<PlannerZoom>();
        private static readonly string[] spanNames = Enum.GetNames<CalendarSpan>();
        private static readonly string[] stepNames = { "Back", "Today", "Forward" };
        private static readonly string[] archiveNames = { "End of day", "When ticked" };

        private readonly PlannerEditorControl editor;

        public PlannerBar(PlannerEditorControl editor) => this.editor = editor;

        internal override SlotState StateOf(BarSlot slot)
        {
            switch (slot)
            {
                case BarSlot.Undo or BarSlot.Redo: return new SlotState(SlotUse.One);
                case BarSlot.PlannerView: return new SlotState(SlotUse.Many, false, viewNames[(int)editor.view]);
                case BarSlot.PlannerNew or BarSlot.PlannerArchive or BarSlot.PlannerShow or BarSlot.PlannerOnTop or BarSlot.PlannerColour
                    when editor.note?.IsWritable != false: return new SlotState(SlotUse.Many);
                case BarSlot.PlannerDepth: return editor.note?.IsWritable == true ? new SlotState(SlotUse.Many) : default;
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
            if (editor.note is { destroyed: false } note) note.FocusCaret();
            else if (!editor.destroyed) UIEngine.SetActiveControl(editor);
        }

        internal override List<ContextMenuEntry> Menu(BarSlot slot)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(4);
            switch (slot)
            {
                case BarSlot.PlannerView when editor.note != null: return NoteViews(editor.note);
                case BarSlot.PlannerView:
                    for (int i = 0; i < views.Length; i++)
                    {
                        PlannerView view = views[i];
                        entries.Add(Entry(viewNames[(int)view], () => editor.TurnTo(view)));
                    }
                    break;
                case BarSlot.PlannerNew when editor.note != null:
                    entries.Add(PopupEntry("Task", editor.AddTicket));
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
                case BarSlot.PlannerShow when editor.note != null: return BarMenus.ListShowEntries(editor.note);
                case BarSlot.PlannerDepth when editor.note != null: return BarMenus.ListDepthEntries(editor.note);
                case BarSlot.PlannerOnTop when editor.note != null: return BarMenus.ListOnTopEntries(editor.note);
                case BarSlot.PlannerColour when editor.note != null: return BarMenus.ListColourEntries(editor.note);
                case BarSlot.PlannerArchive when editor.note != null: return BarMenus.ListArchiveEntries(editor.note);
                case BarSlot.PlannerShow: return BarMenus.ListShowEntries(() => editor.document.list, SetList);
                case BarSlot.PlannerOnTop: return BarMenus.ListOnTopEntries(() => editor.document.list, SetList);
                case BarSlot.PlannerColour: return BarMenus.ListColourEntries(() => editor.document.list, SetList);
                case BarSlot.PlannerArchive:
                    entries.Add(new ContextMenuChoices("Done tickets leave", archiveNames, () => (int)editor.document.archiveTime, SetArchiveTime));
                    break;
            }
            return entries;
        }

        // what the View slot reads while a list note shows as itself
        internal const string noteName = "Note";

        // A list note's views: the note itself, then a planner's.
        internal static List<ContextMenuEntry> NoteViews(DocumentEditorControl note)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(views.Length + 1);
            entries.Add(new ContextMenuButton(noteName, () => { if (!note.destroyed) note.TurnTo(null); }));
            for (int i = 0; i < views.Length; i++)
            {
                PlannerView view = views[i];
                entries.Add(new ContextMenuButton(viewNames[(int)view], () => { if (!note.destroyed) note.TurnTo(view); }));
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

        private void SetList(NoteListSettings settings)
        {
            if (!editor.destroyed) editor.SetList(settings);
        }

        private void SetArchiveTime(int choice)
        {
            if (!editor.destroyed) editor.SetArchiveTime((ArchiveTime)choice);
        }
    }
}
