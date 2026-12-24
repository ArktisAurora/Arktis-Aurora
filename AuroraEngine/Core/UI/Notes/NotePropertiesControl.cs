using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using Silk.NET.GLFW;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.UI.Notes
{
    // What a property's row shows its value in; the user's own keys can be removed.
    public enum PropertyEditor : byte
    {
        Text, Palette, Field, Check, UserText, UserField, UserLink, UserCheck
    }

    // What a property's value changes; UserKey is the key its caption names, NewKey adds one.
    public enum PropertyChange : byte
    {
        None, LineHeight, BlockSpacing, ListIndent, ListMarkers, ReadOnly, UserKey, NewKey
    }

    // One row of a note's properties.
    public readonly struct PropertyItem : IListItem
    {
        public readonly PropertyEditor editor;
        public readonly PropertyChange change;
        public readonly string caption;
        public readonly string text;
        public readonly string options;
        public readonly bool isChecked;

        // its place in the list
        public readonly int place;
        public object Key { get; }

        public bool isPalette => editor == PropertyEditor.Palette;
        public bool isField => editor == PropertyEditor.Field;
        public bool isCheck => editor == PropertyEditor.Check;
        public bool isUserText => editor == PropertyEditor.UserText;
        public bool isUserField => editor == PropertyEditor.UserField;
        public bool isUserLink => editor == PropertyEditor.UserLink;
        public bool isUserCheck => editor == PropertyEditor.UserCheck;

        public PropertyItem(int place, PropertyEditor editor, string caption, string text = "", string options = "", bool isChecked = false,
            PropertyChange change = PropertyChange.None)
        {
            Key = place;
            this.place = place;
            this.editor = editor;
            this.change = change;
            this.caption = caption;
            this.text = text;
            this.options = options;
            this.isChecked = isChecked;
        }
    }

    // A note's properties as rows: dates, palette, layout, and a Markdown note's other frontmatter keys.
    [A_XSDType("NoteProperties", "UI")]
    public sealed class NotePropertiesControl : StackPanelControl
    {
        [A_XSDElementProperty("NoPalette", "UI", "What the palette picker calls a note without a palette of its own.")]
        public string noPalette = "";

        private readonly DocumentEditorControl editor;
        private readonly bool markdown;

        // the rows shown, and by place the text each field's note holds
        private readonly List<PropertyItem> rows = new List<PropertyItem>(16);
        private string[] shown = Array.Empty<string>();

        // what a press on a user key's two buttons does
        private readonly Func<PointerEvent, bool> remove;
        private readonly Func<PointerEvent, bool> open;

        // the same for every row, and the refresh a changed list posts
        private readonly Action<string> pickPalette;
        private readonly Action leave;
        private readonly Action refresh;

        public override bool takesActiveControl => false;

        public NotePropertiesControl(DocumentEditorControl editor, bool markdown)
        {
            this.editor = editor;
            this.markdown = markdown;
            remove = Remove;
            open = Open;
            pickPalette = picked => editor.SetPalette(picked == noPalette ? null : picked);
            leave = editor.FocusCaret;
            refresh = () => { if (!destroyed) Refresh(); };
            ParseXML("note-properties", this);
            Refresh();
        }

        // Shows the note's properties as they are now.
        public void Refresh()
        {
            Collect();
            if (shown.Length < rows.Count) shown = new string[rows.Count];
            for (int i = 0; i < rows.Count; i++) shown[i] = rows[i].text;
            Fill<PropertyItem>(CollectionsMarshal.AsSpan(rows));
            for (int i = 0; i < rows.Count; i++)
                Wire((Control)children[i]);
        }

        // How the host opens a [[note]] or web link; null shows links as plain values.
        public static Func<string?, string, bool>? openLink;

        public override bool OnPointerPress(PointerEvent e) => true;

        public override bool OnPointerTap(PointerEvent e) => true;

        #region ---- items ----
        private void Collect()
        {
            rows.Clear();
            RichTextDocument document = editor.activeDocument;
            Add(PropertyEditor.Text, "Created", Date(document.created));
            Add(PropertyEditor.Text, "Modified", Date(document.modified));
            rows.Add(new PropertyItem(rows.Count, PropertyEditor.Palette, "Palette", document.palette ?? noPalette,
                noPalette + "," + string.Join(",", Palettes.Names)));

            DocumentLayout layout = document.layout;
            Add(PropertyEditor.Field, "Line height", layout.lineHeight.ToString(CultureInfo.InvariantCulture), PropertyChange.LineHeight);
            Add(PropertyEditor.Field, "Block spacing", layout.blockSpacing.ToString(CultureInfo.InvariantCulture), PropertyChange.BlockSpacing);
            Add(PropertyEditor.Field, "List indent", layout.listIndent.ToString(CultureInfo.InvariantCulture), PropertyChange.ListIndent);
            Add(PropertyEditor.Field, "List markers", string.Join(", ", layout.listLevels.ConvertAll(static l => l.marker)), PropertyChange.ListMarkers);
            rows.Add(new PropertyItem(rows.Count, PropertyEditor.Check, "Read only", isChecked: document.readOnly, change: PropertyChange.ReadOnly));

            if (!markdown) return;

            foreach (Frontmatter.Entry entry in Frontmatter.Entries(document.frontmatter))
                if (!MarkdownFormat.IsProperty(entry.key)) AddUserKey(entry);

            Add(PropertyEditor.Field, "Add property", string.Empty, PropertyChange.NewKey);
        }

        private void Add(PropertyEditor kind, string caption, string text, PropertyChange change = PropertyChange.None) =>
            rows.Add(new PropertyItem(rows.Count, kind, caption, text, change: change));

        // A box for true or false, a field with Open for a link, a field otherwise; a TOML table is text that stays.
        private void AddUserKey(in Frontmatter.Entry entry)
        {
            string key = entry.key;
            if (!entry.editable)
            {
                Add(key.StartsWith('[') ? PropertyEditor.Text : PropertyEditor.UserText, key, entry.value);
                return;
            }

            if (!entry.list && entry.value is "true" or "false")
            {
                rows.Add(new PropertyItem(rows.Count, PropertyEditor.UserCheck, key, isChecked: entry.value == "true", change: PropertyChange.UserKey));
                return;
            }

            Add(openLink != null && IsLink(entry.value.Trim()) ? PropertyEditor.UserLink : PropertyEditor.UserField, key, entry.value,
                PropertyChange.UserKey);
        }

        private static bool IsLink(string value) =>
            (value.StartsWith("[[") && value.EndsWith("]]") && value.IndexOf("]]") == value.Length - 2)
            || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        private static string Date(string? stamp) =>
            DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset time)
                ? $"{DateFormats.Date(time.LocalDateTime)} {DateFormats.Time(time.LocalDateTime)}"
                : stamp ?? "-";
        #endregion

        #region ---- editing ----
        // Gives a row's parts their handlers; a field or a box keeps those it got when it was built.
        private void Wire(Control row)
        {
            Entity? value = row.FindByName("NoteProperties.Value");
            if (value is DropdownControl palette)
            {
                palette.onPicked = pickPalette;
                ShowHandOver(palette);
            }
            else if (value is CheckBoxControl { onChanged: null } box) WireBox(box);
            else if (value is TextBoxControl { onCommit: null } field) WireField(field);

            WireButton(row, "NoteProperties.Open", open);
            WireButton(row, "NoteProperties.Remove", remove);
        }

        private static void WireButton(Control row, string part, Func<PointerEvent, bool> pressed)
        {
            if (row.FindByName(part) is not ButtonControl button) return;

            button.RegisterOnRelease(pressed);
            ShowHandOver(button);
        }

        private void WireBox(CheckBoxControl box)
        {
            box.onChanged = value => Toggle(box, value);
            ShowHandOver(box);
        }

        // Applies on Enter or when the focus leaves the field.
        private void WireField(TextBoxControl field)
        {
            field.onCommit = value =>
            {
                Apply(field, value);
                editor.FocusCaret();
            };
            field.onCancel = leave;
            field.onBlur = () => Apply(field, field.text);
        }

        private void Toggle(CheckBoxControl box, bool value)
        {
            if (!ItemList.TryItem(box, out PropertyItem item)) return;

            if (item.change == PropertyChange.ReadOnly) editor.SetReadOnly(value);
            else if (item.change == PropertyChange.UserKey) editor.SetFrontmatterValue(item.caption, value ? "true" : "false");
        }

        // Changes what a field's row stands for; a refused value is put back.
        private void Apply(TextBoxControl field, string value)
        {
            if (!ItemList.TryItem(field, out PropertyItem item)) return;

            string before = shown[item.place];
            if (value == before) return;

            shown[item.place] = value;
            bool isTaken = Apply(item, value);
            if (!isTaken) shown[item.place] = before;
            field.text = isTaken ? value : before;
        }

        private bool Apply(in PropertyItem item, string value)
        {
            switch (item.change)
            {
                case PropertyChange.LineHeight: return SetNumber(item.change, value, 0.5f);
                case PropertyChange.BlockSpacing:
                case PropertyChange.ListIndent: return SetNumber(item.change, value, 0f);
                case PropertyChange.ListMarkers: return SetListMarkers(value);
                case PropertyChange.NewKey: return AddProperty(value);
                case PropertyChange.UserKey:
                    editor.SetFrontmatterValue(item.caption, value);
                    return true;
                default: return false;
            }
        }

        private bool SetNumber(PropertyChange change, string value, float min)
        {
            if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) || parsed < min) return false;

            DocumentLayout layout = editor.activeDocument.layout.Clone();
            if (change == PropertyChange.LineHeight) layout.lineHeight = parsed;
            else if (change == PropertyChange.BlockSpacing) layout.blockSpacing = parsed;
            else layout.listIndent = parsed;
            editor.SetLayout(layout);
            return true;
        }

        private bool AddProperty(string key)
        {
            key = key.Trim();
            if (key.Length == 0 || key.IndexOfAny(new[] { ':', '=', '#', '[' }) >= 0 || MarkdownFormat.IsProperty(key)) return false;
            foreach (Frontmatter.Entry entry in Frontmatter.Entries(editor.activeDocument.frontmatter))
                if (string.Equals(entry.key, key, StringComparison.OrdinalIgnoreCase)) return false;

            editor.SetFrontmatterValue(key, string.Empty);
            Engine.Post(refresh);
            return true;
        }

        private bool Remove(PointerEvent e)
        {
            if (!ItemList.TryItem(e.target, out PropertyItem item)) return true;

            editor.SetFrontmatterValue(item.caption, null);
            Engine.Post(refresh);
            return true;
        }

        private bool Open(PointerEvent e)
        {
            if (ItemList.TryItem(e.target, out PropertyItem item)) openLink?.Invoke(editor.path, item.text.Trim());
            return true;
        }

        private bool SetListMarkers(string value)
        {
            List<ListLevel> levels = new List<ListLevel>();
            foreach (string name in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Enum.TryParse(name, true, out ListMarker marker) || !Enum.IsDefined(marker)) return false;
                levels.Add(new ListLevel { marker = marker });
            }

            DocumentLayout layout = editor.activeDocument.layout.Clone();
            layout.listLevels = levels;
            editor.SetLayout(layout);
            return true;
        }
        #endregion

        #region ---- cursor ----
        private static readonly Func<PointerEvent, bool> showHand = e => ShowCursor(e.target, CursorShape.Hand);
        private static readonly Func<PointerEvent, bool> showArrow = e => ShowCursor(e.target, CursorShape.Arrow);

        // The hand cursor while the pointer is over a pressable part.
        private static void ShowHandOver(ButtonControl control)
        {
            control.RegisterOnEnter(showHand);
            control.RegisterOnExit(showArrow);
        }

        private static bool ShowCursor(Control over, CursorShape shape)
        {
            UIEngine.WindowOf(over)?.os.ChangeCursor(shape);
            return false;
        }

        // A row, or the part of one that holds its value. A press on a row's gap leaves the caret's note active.
        [A_XSDType("PropertyRow", "UI")]
        public sealed class PropertyRow : StackPanelControl
        {
            public override bool takesActiveControl => false;

            // A text cursor over a field, the arrow elsewhere in the row.
            public override bool OnPointerEnter(PointerEvent e)
            {
                ShowCursor(this, IsInField(e.target) ? CursorShape.IBeam : CursorShape.Arrow);
                return base.OnPointerEnter(e);
            }

            public override bool OnPointerExit(PointerEvent e)
            {
                ShowCursor(this, CursorShape.Arrow);
                return base.OnPointerExit(e);
            }

            private bool IsInField(Control? control)
            {
                for (; control != null && !ReferenceEquals(control, this); control = control.parent as Control)
                    if (control is TextBoxControl) return true;

                return false;
            }
        }
        #endregion
    }
}
