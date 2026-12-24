using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Notes
{
    // What a task chip says.
    public enum TaskChipKind : byte
    {
        None, Late, Today, Later, DoneTime, Count, Caption
    }

    // A deadline, a done time, the archive's count or a day over archived tasks.
    public readonly record struct TaskChip(TaskChipKind kind, string text) : IListItem
    {
        public object Key => nameof(TaskChip);

        public bool isLate => kind == TaskChipKind.Late;
        public bool isToday => kind == TaskChipKind.Today;
        public bool isLater => kind == TaskChipKind.Later;
        public bool isCount => kind == TaskChipKind.Count;

        public bool isDeadline => kind is TaskChipKind.Late or TaskChipKind.Today or TaskChipKind.Later;

        // The chip of a task's time; none for a task without one.
        public static TaskChip Of(in TimeRange time, DateTime now)
        {
            if (time.shape == TimeShape.None) return default;

            DeadlineChip due = DeadlineChip.Of(time, now);
            return new TaskChip(due.isLate ? TaskChipKind.Late : due.isToday ? TaskChipKind.Today : TaskChipKind.Later, due.text);
        }
    }

    // Shows one TaskChip; a press on a deadline opens its task's times.
    [A_XSDType("TaskChip", "UI")]
    public sealed class TaskChipControl : StackPanelControl
    {
        private readonly TaskChip chip;

        public override bool takesActiveControl => false;

        public TaskChipControl() => ControlParts.Build(this);

        internal TaskChipControl(in TaskChip chip, float scale) : this()
        {
            this.chip = chip;
            hitTestable = chip.isDeadline;
            Fill<TaskChip>(new[] { chip });
            TaskTickControl.Scale(this, scale);
        }

        internal TaskChipKind Kind => chip.kind;

        public override bool OnPointerPress(PointerEvent e) => chip.isDeadline;

        public override bool OnPointerRelease(PointerEvent e)
        {
            if (!chip.isDeadline || e.button != PointerEvent.leftButton || parent is not BlockControl block) return false;

            TaskTimePopup.Open(block, new Vector2(arrangedRect.x, arrangedRect.Bottom));
            return true;
        }
    }

    // A tick box as it is drawn: whether it is ticked, and the list's colour, null for the accent.
    public readonly record struct TaskTick(bool isTicked, string? color) : IListItem
    {
        public object Key => nameof(TaskTick);

        public bool isColoured => isTicked && color != null;
    }

    // A list task's checkbox.
    [A_XSDType("TaskTick", "UI")]
    public sealed class TaskTickControl : StackPanelControl
    {
        private readonly TaskTick tick;
        private readonly Action<bool>? onChanged;
        private readonly float scale;

        public override bool takesActiveControl => false;

        public TaskTickControl() => ControlParts.Build(this);

        internal TaskTickControl(in TaskTick tick, float scale, Action<bool> onChanged) : this()
        {
            this.tick = tick;
            this.onChanged = onChanged;
            this.scale = scale;
            Fill<TaskTick>(new[] { tick });
            Scale(this, scale);
        }

        // Whether it is drawn as this tick at this zoom.
        internal bool Shows(in TaskTick other, float scale) => tick == other && this.scale == scale;

        public override bool OnPointerPress(PointerEvent e) => true;

        public override bool OnPointerRelease(PointerEvent e)
        {
            if (e.button == PointerEvent.leftButton) Engine.Post(() => { if (!destroyed) onChanged?.Invoke(!tick.isTicked); });
            return true;
        }

        // Scales a control's boxes and its text for a document zoom.
        internal static void Scale(Control control, float scale)
        {
            control.ScaleBy(scale);
            ScaleText(control, scale);
        }

        private static void ScaleText(Control control, float scale)
        {
            if (control is TextRunControl text) text.textZoom = scale;
            for (int i = 0; i < control.children.Count; i++)
                if (control.children[i] is Control child) ScaleText(child, scale);
        }
    }

    // A note task's start and end in a popup; Enter applies them as one step, Esc or an outside click drops them.
    internal sealed class TaskTimePopup
    {
        private const string popup = "task-time";

        private readonly DocumentEditorControl editor;
        private readonly BlockControl block;
        private readonly Control content;
        private readonly TextBoxControl start;
        private readonly TextBoxControl end;
        private bool done;

        public static void Open(BlockControl block, Vector2 point)
        {
            if (block.Editor() is { IsWritable: true, IsList: true } editor) new TaskTimePopup(editor, block).Show(point);
        }

        private TaskTimePopup(DocumentEditorControl editor, BlockControl block)
        {
            this.editor = editor;
            this.block = block;
            content = Control.ParseXML(popup);
            start = (TextBoxControl)content.FindByName("Start");
            end = (TextBoxControl)content.FindByName("End");
        }

        private void Show(Vector2 point)
        {
            Box(start, PlannerTicketPopup.Format(block.note.time, false));
            Box(end, PlannerTicketPopup.Format(block.note.time, true));
            content.FindByName("Apply").RegisterOnPress(e =>
            {
                if (e.button != PointerEvent.leftButton) return false;
                Engine.Post(Finish);
                return true;
            });
            ContextMenus.Open(new List<ContextMenuEntry> { new ContextMenuContent(content) }, block, point, onClosed: Cancel);
            UIEngine.SetActiveControl(end);
            end.Focus();
        }

        private void Box(TextBoxControl box, string text)
        {
            box.text = text;
            box.onCommit = _ => Finish();
            box.onCancel = Cancel;
        }

        private void Finish()
        {
            if (done) return;
            Close();
            if (!editor.destroyed) editor.SetTaskTime(block, PlannerTicketPopup.Parse(start.text, end.text, block.note.time));
        }

        private void Cancel()
        {
            if (!done) Close();
        }

        private void Close()
        {
            done = true;
            ContextMenus.Close();
            if (!editor.destroyed) editor.FocusCaret();
        }
    }
}
