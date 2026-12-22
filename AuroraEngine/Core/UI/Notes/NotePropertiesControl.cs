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

    // One row of a note's properties.
    public readonly struct PropertyItem : IListItem
    {
        public readonly PropertyEditor editor;
        public readonly string caption;
        public readonly string text;
        public readonly string options;
        public readonly bool isChecked;

        // what its value changes: apply refuses a text by returning false
        public readonly Func<string, bool>? apply;
        public readonly Action<bool>? toggled;

        // its place in the list, as a hand-written note can repeat a key
        public object Key { get; }

        public bool isPalette => editor == PropertyEditor.Palette;
        public bool isField => editor == PropertyEditor.Field;
        public bool isCheck => editor == PropertyEditor.Check;
        public bool isUserText => editor == PropertyEditor.UserText;
        public bool isUserField => editor == PropertyEditor.UserField;
        public bool isUserLink => editor == PropertyEditor.UserLink;
        public bool isUserCheck => editor == PropertyEditor.UserCheck;

        public PropertyItem(int place, PropertyEditor editor, string caption, string text = "", string options = "", bool isChecked = false,
            Func<string, bool>? apply = null, Action<bool>? toggled = null)
        {
            Key = place;
            this.editor = editor;
            this.caption = caption;
            this.text = text;
            this.options = options;
            this.isChecked = isChecked;
            this.apply = apply;
            this.toggled = toggled;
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

        // the rows shown
        private readonly List<PropertyItem> rows = new List<PropertyItem>(16);

        // what a press on a user key's two buttons does
        private readonly Func<PointerEvent, bool> remove;
        private readonly Func<PointerEvent, bool> open;

        public override bool takesActiveControl => false;

        public NotePropertiesControl(DocumentEditorControl editor, bool markdown)
        {
            this.editor = editor;
            this.markdown = markdown;
            remove = Remove;
            open = Open;
            ParseXML("note-properties", this);
            Refresh();
        }

        // Shows the note's properties as they are now.
        public void Refresh()
        {
            Collect();
            Fill<PropertyItem>(CollectionsMarshal.AsSpan(rows));
            for (int i = 0; i < rows.Count; i++)
                Wire((Control)children[i], rows[i]);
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
            AddNumber("Line height", layout.lineHeight, 0.5f, (l, v) => l.lineHeight = v);
            AddNumber("Block spacing", layout.blockSpacing, 0f, (l, v) => l.blockSpacing = v);
            AddNumber("List indent", layout.listIndent, 0f, (l, v) => l.listIndent = v);
            Add(PropertyEditor.Field, "List markers", string.Join(", ", layout.listLevels.ConvertAll(static l => l.marker)), SetListMarkers);
            rows.Add(new PropertyItem(rows.Count, PropertyEditor.Check, "Read only", isChecked: document.readOnly, toggled: editor.SetReadOnly));

            if (!markdown) return;

            foreach (Frontmatter.Entry entry in Frontmatter.Entries(document.frontmatter))
                if (!MarkdownFormat.IsProperty(entry.key)) AddUserKey(entry);

            Add(PropertyEditor.Field, "Add property", string.Empty, AddProperty);
        }

        private void Add(PropertyEditor kind, string caption, string text, Func<string, bool>? apply = null) =>
            rows.Add(new PropertyItem(rows.Count, kind, caption, text, apply: apply));

        private void AddNumber(string caption, float current, float min, Action<DocumentLayout, float> change) =>
            Add(PropertyEditor.Field, caption, current.ToString(CultureInfo.InvariantCulture), value =>
            {
                if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) || parsed < min)
                    return false;

                DocumentLayout layout = editor.activeDocument.layout.Clone();
                change(layout, parsed);
                editor.SetLayout(layout);
                return true;
            });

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
                rows.Add(new PropertyItem(rows.Count, PropertyEditor.UserCheck, key, isChecked: entry.value == "true",
                    toggled: value => editor.SetFrontmatterValue(key, value ? "true" : "false")));
                return;
            }

            Add(openLink != null && IsLink(entry.value.Trim()) ? PropertyEditor.UserLink : PropertyEditor.UserField, key, entry.value,
                value => { editor.SetFrontmatterValue(key, value); return true; });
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
        // Points a row's parts at what its item changes.
        private void Wire(Control row, in PropertyItem item)
        {
            Entity? value = row.FindByName("NoteProperties.Value");
            if (value is DropdownControl palette)
            {
                palette.onPicked = picked => editor.SetPalette(picked == noPalette ? null : picked);
                ShowHandOver(palette);
            }
            else if (value is CheckBoxControl box)
            {
                box.onChanged = item.toggled;
                ShowHandOver(box);
            }
            else if (value is TextBoxControl field) WireField(field, item.text, item.apply!);

            WireButton(row, "NoteProperties.Open", open);
            WireButton(row, "NoteProperties.Remove", remove);
        }

        private static void WireButton(Control row, string part, Func<PointerEvent, bool> pressed)
        {
            if (row.FindByName(part) is not ButtonControl button) return;

            button.RegisterOnRelease(pressed);
            ShowHandOver(button);
        }

        // Applies on Enter or when the focus leaves the field; a value apply refuses is put back.
        private void WireField(TextBoxControl field, string shown, Func<string, bool> apply)
        {
            void Apply(string value)
            {
                if (value == shown) return;
                if (apply(value)) shown = value;
                field.text = shown;
            }

            field.onCommit = value =>
            {
                Apply(value);
                editor.FocusCaret();
            };
            field.onCancel = editor.FocusCaret;
            field.onBlur = () => Apply(field.text);
        }

        private bool AddProperty(string key)
        {
            key = key.Trim();
            if (key.Length == 0 || key.IndexOfAny(new[] { ':', '=', '#', '[' }) >= 0 || MarkdownFormat.IsProperty(key)) return false;
            if (Frontmatter.Entries(editor.activeDocument.frontmatter).Any(e => string.Equals(e.key, key, StringComparison.OrdinalIgnoreCase)))
                return false;

            editor.SetFrontmatterValue(key, string.Empty);
            Engine.Post(Refresh);
            return true;
        }

        private bool Remove(PointerEvent e)
        {
            if (!ItemList.TryItem(e.target, out PropertyItem item)) return true;

            editor.SetFrontmatterValue(item.caption, null);
            Engine.Post(Refresh);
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
            foreach (string name in value.Split(',').Select(n => n.Trim()).Where(n => n.Length > 0))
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
