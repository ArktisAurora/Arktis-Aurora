using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Tex;
using ArctisAurora.Core.UI.Text;
using System.Globalization;

namespace ArctisAurora.Core.UI.EditingBar
{
    // The bar over a LaTeX paper.
    internal sealed class TexBar : BarFunctions
    {
        // the preview's zoom choices, percent
        private static readonly int[] zoomSteps = { 50, 75, 90, 100, 125, 150, 200 };

        private readonly TexEditorControl editor;

        // the values shown as text, and what they were made from
        private int problems = -1;
        private string problemsText = string.Empty;
        private int zoom;
        private string? zoomText;

        public TexBar(TexEditorControl editor) => this.editor = editor;

        internal override void Refresh(EditingBarControl bar)
        {
            if (problems != editor.errorTotal)
            {
                problems = editor.errorTotal;
                problemsText = problems switch { 0 => "No errors", 1 => "1 error", _ => $"{problems} errors" };
            }

            int percent = editor.preview.zoomOverride is float own ? (int)MathF.Round(own * 100f) : 0;
            if (zoom != percent)
            {
                zoom = percent;
                zoomText = percent > 0 ? percent.ToString(CultureInfo.InvariantCulture) + "%" : null;
            }
        }

        internal override SlotState StateOf(BarSlot slot)
        {
            switch (slot)
            {
                case BarSlot.Undo or BarSlot.Redo or BarSlot.Cut or BarSlot.Paste:
                    return editor.source.IsWritable ? new SlotState(SlotUse.One) : default;
                case BarSlot.Copy or BarSlot.Build or BarSlot.SyncPreview: return new SlotState(SlotUse.One);
                case BarSlot.BuildOnSave: return new SlotState(SlotUse.One, editor.live);
                case BarSlot.Problems: return new SlotState(problems > 0 ? SlotUse.One : SlotUse.None, editor.ShowsErrors, problemsText);
                case BarSlot.PreviewZoom: return new SlotState(SlotUse.Many, false, zoomText);
                default: return default;
            }
        }

        internal override void Run(BarSlot slot)
        {
            switch (slot)
            {
                case BarSlot.Build: editor.Recompile(); return;
                case BarSlot.BuildOnSave: editor.SetLive(!editor.live); return;
                case BarSlot.Problems: editor.ToggleErrors(); return;
                case BarSlot.SyncPreview: editor.SyncPreview(); return;
            }

            if (!ReferenceEquals(TextInputActions.Editor(), editor.source)) editor.source.FocusCaret();
            switch (slot)
            {
                case BarSlot.Undo: editor.source.Undo(); break;
                case BarSlot.Redo: editor.source.Redo(); break;
                case BarSlot.Cut: TextInputActions.Cut(); break;
                case BarSlot.Copy: TextInputActions.Copy(); break;
                case BarSlot.Paste: TextInputActions.Paste(); break;
            }
        }

        internal override void TakeFocus()
        {
            if (!editor.destroyed) editor.source.FocusCaret();
        }

        internal override List<ContextMenuEntry> Menu(BarSlot slot)
        {
            if (slot != BarSlot.PreviewZoom) return base.Menu(slot);

            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(zoomSteps.Length);
            for (int i = 0; i < zoomSteps.Length; i++)
            {
                int step = zoomSteps[i];
                entries.Add(new ContextMenuButton($"{step}%", () => editor.SetPreviewZoom(step)));
            }
            return entries;
        }
    }
}
