using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Globalization;
using System.Numerics;

namespace ArctisAurora.Core.UI.EditingBar
{
    // The functions behind the bar's slots that have more than one, and what each slot used last.
    public static class BarMenus
    {
        // the colours and list marks used last, in any document or sheet
        internal static string lastColour = DefaultColour;
        internal static string lastHighlight = MarkdownFormat.DefaultHighlightHex;
        internal static ListMarker lastBullet = ListMarker.Disc;
        internal static ListMarker lastNumber = ListMarker.Decimal;

        private const string DefaultColour = "#E06C75";

        // what the size field will accept
        private const int minPx = 6;
        private const int maxPx = 200;

        // metrics of the font list and the page fields
        private const int captionSize = 13;
        private const float fontListWidth = 220f;
        private const float fontListHeight = 360f;
        private const float fontRowHeight = 26f;
        private const int fontRowSize = 14;
        private const float marginFieldWidth = 40f;
        private const int marginCaptionSize = 12;

        // what a font's plain face is called among its variants
        private const string PlainVariant = "Regular";

        // Puts what was used last back to what a launch starts with.
        internal static void ForgetLast()
        {
            lastColour = DefaultColour;
            lastHighlight = MarkdownFormat.DefaultHighlightHex;
            lastBullet = ListMarker.Disc;
            lastNumber = ListMarker.Decimal;
        }

        private static readonly (string caption, TextStyleType type)[] styleOptions =
        {
            ("Text", TextStyleType.Text),
            ("Heading 1", TextStyleType.Heading1),
            ("Heading 2", TextStyleType.Heading2),
            ("Heading 3", TextStyleType.Heading3),
            ("Heading 4", TextStyleType.Heading4),
            ("Heading 5", TextStyleType.Heading5),
            ("Heading 6", TextStyleType.Heading6),
            ("Quote", TextStyleType.Quote),
            ("Code", TextStyleType.Code),
            ("Comment", TextStyleType.Comment),
            ("Horizontal line", TextStyleType.Rule)
        };

        // Default is the colour a fresh span carries, so picking it drops the attribute from the note.
        private static readonly (string caption, string hex)[] colourOptions =
        {
            ("Default", ""),
            ("Gray", "#808080"),
            ("Red", "#E06C75"),
            ("Orange", "#D19A66"),
            ("Yellow", "#E5C07B"),
            ("Green", "#98C379"),
            ("Blue", "#61AFEF"),
            ("Purple", "#C678DD")
        };

        internal static readonly (string caption, string hex)[] highlightOptions =
        {
            ("None", ""),
            ("Yellow", MarkdownFormat.DefaultHighlightHex),
            ("Green", "#C8E6A0"),
            ("Blue", "#B4D7F5"),
            ("Pink", "#F5C2DC"),
            ("Orange", "#F7CFA0"),
            ("Purple", "#D9C4F0")
        };

        private static readonly (string caption, ListMarker marker)[] bulletOptions =
        {
            ("Filled circle", ListMarker.Disc),
            ("Empty circle", ListMarker.Circle),
            ("Filled triangle", ListMarker.Triangle),
            ("Empty triangle", ListMarker.TriangleOutline),
            ("Filled square", ListMarker.Square),
            ("Empty square", ListMarker.SquareOutline)
        };

        private static readonly (string caption, ListMarker marker)[] numberingOptions =
        {
            ("1. 2. 3.", ListMarker.Decimal),
            ("A. B. C.", ListMarker.UpperAlpha),
            ("a. b. c.", ListMarker.LowerAlpha),
            ("i. ii. iii.", ListMarker.LowerRoman),
            ("I. II. III.", ListMarker.UpperRoman)
        };

        // margin presets, mm
        private static readonly (string caption, float mm)[] marginOptions =
        {
            ("Normal", 25.4f),
            ("Narrow", 12.7f),
            ("Wide", 50.8f)
        };

        private static readonly (string caption, string? number)[] numberOptions =
        {
            ("General", null),
            ("Number", "#,##0.00"),
            ("Percent", "0.00%"),
            ("Currency", "€#,##0.00")
        };

        #region ---- text ----
        internal static string StyleCaption(TextStyleType type)
        {
            foreach ((string caption, TextStyleType option) in styleOptions)
                if (option == type) return caption;

            return styleOptions[0].caption;
        }

        // The editor is held by each entry: by the time one runs, the caret's note may be another.
        internal static List<ContextMenuEntry> StyleEntries(DocumentEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(styleOptions.Length);
            foreach ((string caption, TextStyleType type) in styleOptions)
            {
                TextStyleType picked = type;
                entries.Add(new ContextMenuButton(caption, picked == TextStyleType.Rule
                    ? editor.InsertRule
                    : () => editor.SetBlockStyling(picked)));
            }
            return entries;
        }

        // The variants of the caret's font, then every font.
        internal static List<ContextMenuEntry> FontEntries(DocumentEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(3);
            List<ContextMenuEntry> variants = VariantEntries(editor);
            if (variants.Count > 1)
            {
                ContextMenuSubmenu weight = new ContextMenuSubmenu { text = "Weight" };
                weight.entries.AddRange(variants);
                entries.Add(weight);
                entries.Add(new ContextMenuLine());
            }
            entries.Add(new ContextMenuContent(FontList(editor)));
            return entries;
        }

        internal static List<ContextMenuEntry> VariantEntries(DocumentEditorControl editor)
        {
            string[] variants = FontLibrary.VariantsOf(editor.StyleSource?.fontName ?? "default");
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(variants.Length);
            for (int v = 0; v < variants.Length; v++)
            {
                string picked = v == 0 ? string.Empty : variants[v];
                entries.Add(new ContextMenuButton(v == 0 ? PlainVariant : picked, () =>
                {
                    editor.ApplyStyle(new StyleDelta(variant: picked));
                    editor.FocusCaret();
                }));
            }
            return entries;
        }

        // Imported families in their own fonts, then the installed ones in their previews.
        internal static ScrollableControl FontList(DocumentEditorControl editor)
        {
            StackPanelControl rows = new StackPanelControl
            {
                orientation = StackPanelControl.Orientation.Vertical,
                alpha = 0f,
                horizontalAlignment = HorizontalAlignment.Stretch
            };

            List<(string asset, string family)> imported = FontLibrary.Imported();
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string asset, string family) in imported)
            {
                names.Add(family);
                string picked = asset;
                rows.AddChild(FontRow(family, asset, () => PickFont(editor, picked)));
            }

            rows.AddChild(FontHeader("More fonts"));
            IReadOnlyList<InstalledFamily>? installed = FontCatalog.Families;
            if (installed == null) rows.AddChild(FontHeader("Finding installed fonts…"));
            else
                foreach (InstalledFamily family in installed)
                {
                    if (names.Contains(family.name)) continue;
                    string? preview = FontLibrary.PreviewOf(family.name);
                    InstalledFamily picked = family;
                    rows.AddChild(FontRow(preview ?? family.name, preview != null ? FontPreviews.AssetName : "default",
                        () => FontLibrary.Import(picked, asset => PickFont(editor, asset))));
                }

            ScrollableControl list = new ScrollableControl
            {
                alpha = 0f,
                preferredWidth = fontListWidth,
                preferredHeight = Math.Min(fontListHeight, rows.children.Count * fontRowHeight)
            };
            list.AddChild(rows);
            return list;
        }

        private static void PickFont(DocumentEditorControl editor, string asset)
        {
            editor.ApplyStyle(new StyleDelta(fontName: asset));
            editor.FocusCaret();
        }

        private static FontRowButton FontRow(string text, string font, Action pick)
        {
            FontRowButton row = new FontRowButton
            {
                preferredHeight = fontRowHeight,
                horizontalAlignment = HorizontalAlignment.Stretch,
                padding = new Thickness(4f, 10f, 4f, 10f),
                cornerRadius = new CornerRadii(4f),
                stateBinding = "menu-row",
                edgeRole = PaletteRole.Accent
            };
            row.AddChild(new LabelControl
            {
                text = text,
                fontName = font,
                fontSize = fontRowSize,
                horizontalPosition = 0f,
                verticalPosition = 0.5f,
                hitTestable = false
            });
            row.pressed = () =>
            {
                ContextMenus.Close();
                pick();
            };
            return row;
        }

        private static LabelControl FontHeader(string text) => new LabelControl
        {
            text = text,
            fontSize = captionSize,
            role = PaletteRole.MutedInk,
            preferredHeight = fontRowHeight,
            horizontalPosition = 0f,
            padding = new Thickness(4f, 10f, 4f, 10f)
        };

        // A field for any size, acting on what was selected when it opened. It takes the caret, so the note gets it back.
        internal static List<ContextMenuEntry> TextSizeEntries(DocumentEditorControl editor, string current)
        {
            bool isRange = editor.SelectedRange(out DocumentAddress from, out DocumentAddress to);
            Control panel = Control.ParseXML("text-size");
            TextBoxControl field = (TextBoxControl)panel.FindByName("TextSize.Field");
            field.text = current;
            field.onCancel = () => Leave(editor);
            field.onCommit = value =>
            {
                if (int.TryParse(value, out int px) && px >= minPx && px <= maxPx)
                {
                    if (isRange) editor.ApplyStyleTo(from, to, new StyleDelta(fontSize: px));
                    else editor.ArmStyle(new StyleDelta(fontSize: px));
                }
                Leave(editor);
            };
            Engine.Post(() =>
            {
                if (field.destroyed) return;
                UIEngine.SetActiveControl(field);
                field.Focus();
            });
            return new List<ContextMenuEntry> { new ContextMenuContent(panel) };
        }

        private static void Leave(DocumentEditorControl editor)
        {
            ContextMenus.Close();
            if (!editor.destroyed) editor.FocusCaret();
        }

        internal static List<ContextMenuEntry> ColourEntries(DocumentEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(colourOptions.Length + 2);
            foreach ((string caption, string hex) in colourOptions)
            {
                string picked = hex;
                entries.Add(new ContextMenuButton(caption, () => PickColour(editor, picked)));
            }
            entries.Add(new ContextMenuLine());
            entries.Add(new ContextMenuContent(Picker(editor.StyleSource?.colorHex, hex => PickColour(editor, hex))));
            return entries;
        }

        private static void PickColour(DocumentEditorControl editor, string hex)
        {
            if (hex.Length > 0) lastColour = hex;
            editor.ApplyStyle(new StyleDelta(colorHex: hex));
            editor.FocusCaret();
        }

        internal static List<ContextMenuEntry> HighlightEntries(DocumentEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(highlightOptions.Length + 2);
            foreach ((string caption, string hex) in highlightOptions)
            {
                string picked = hex;
                entries.Add(new ContextMenuButton(caption, () => PickHighlight(editor, picked)));
            }
            entries.Add(new ContextMenuLine());
            entries.Add(new ContextMenuContent(Picker(editor.StyleSource?.highlightHex ?? MarkdownFormat.DefaultHighlightHex, hex => PickHighlight(editor, hex))));
            return entries;
        }

        private static void PickHighlight(DocumentEditorControl editor, string hex)
        {
            if (hex.Length > 0) lastHighlight = hex;
            editor.ApplyStyle(new StyleDelta(highlightHex: hex));
            editor.FocusCaret();
        }

        private static ColorPickerControl Picker(string? current, Action<string> pick)
        {
            ColorPickerControl picker = new ColorPickerControl { padding = new Thickness(4f) };
            if (current != null) picker.hex = current;
            picker.onPicked = pick;
            return picker;
        }

        internal static List<ContextMenuEntry> BulletEntries(DocumentEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(bulletOptions.Length);
            foreach ((string caption, ListMarker marker) in bulletOptions)
            {
                ListMarker picked = marker;
                entries.Add(new ContextMenuButton(caption, () =>
                {
                    lastBullet = picked;
                    if (editor.CaretBlock?.listKind == ListKind.Bullet) editor.SetListMarker(picked);
                    else editor.ToggleBullets(picked);
                    editor.FocusCaret();
                }));
            }
            return entries;
        }

        internal static List<ContextMenuEntry> NumberingEntries(DocumentEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(numberingOptions.Length + 2);
            foreach ((string caption, ListMarker marker) in numberingOptions)
            {
                ListMarker picked = marker;
                entries.Add(new ContextMenuButton(caption, () =>
                {
                    lastNumber = picked;
                    if (editor.CaretBlock?.listKind == ListKind.Bullet) editor.SetListMarker(picked);
                    else editor.ToggleNumbers(picked);
                    editor.FocusCaret();
                }));
            }
            entries.Add(new ContextMenuLine());
            entries.Add(new ContextMenuButton("Carry on from the list above", editor.ContinueNumbering));
            return entries;
        }

        internal static List<ContextMenuEntry> WrapEntries(DocumentEditorControl editor) => new List<ContextMenuEntry>
        {
            new ContextMenuButton("In line with text", () => editor.SetPictureWrap(PictureWrap.Inline)),
            new ContextMenuButton("Square", () => editor.SetPictureWrap(PictureWrap.Square)),
            new ContextMenuButton("Tight", () => editor.SetPictureWrap(PictureWrap.Tight)),
            new ContextMenuButton("Top and bottom", () => editor.SetPictureWrap(PictureWrap.TopAndBottom)),
            new ContextMenuButton("Behind text", () => editor.SetPictureWrap(PictureWrap.Behind)),
            new ContextMenuButton("In front of text", () => editor.SetPictureWrap(PictureWrap.InFront)),
            new ContextMenuLine(),
            new ContextMenuButton("Around its bounding box", () => editor.SetPictureCollision(PictureCollision.Box)),
            new ContextMenuButton("Around its own shape", () => editor.SetPictureCollision(PictureCollision.Shape))
        };
        #endregion

        #region ---- page ----
        internal static string PaperCaption(PageLayout? page) =>
            page == null ? string.Empty
            : page.size == PageSize.Custom ? $"{Mm(page.width)} x {Mm(page.height)}"
            : page.size.ToString();

        // The paper sizes, then the custom size fields.
        internal static List<ContextMenuEntry> PaperEntries(DocumentEditorControl editor, PageLayout current)
        {
            PageSize[] sizes = Enum.GetValues<PageSize>();
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(sizes.Length);
            for (int i = 0; i < sizes.Length; i++)
            {
                if (sizes[i] == PageSize.Custom) continue;

                PageSize picked = sizes[i];
                entries.Add(PageEntry(editor, current, picked.ToString(), page => page.size = picked));
            }

            entries.Add(new ContextMenuContent(CustomSizeFields(editor, current)));
            return entries;
        }

        // The paper sizes and an orientation flip, for the view alone.
        internal static List<ContextMenuEntry> ViewEntries(DocumentEditorControl editor, PageLayout current)
        {
            PageSize[] sizes = Enum.GetValues<PageSize>();
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(sizes.Length);
            for (int i = 0; i < sizes.Length; i++)
            {
                if (sizes[i] == PageSize.Custom) continue;

                PageSize picked = sizes[i];
                entries.Add(new ContextMenuButton(picked.ToString(), () => ViewPage(editor, current, page => page.size = picked)));
            }

            entries.Add(new ContextMenuButton(current.landscape ? "Portrait" : "Landscape",
                () => ViewPage(editor, current, page => page.landscape = !page.landscape)));
            return entries;
        }

        private static void ViewPage(DocumentEditorControl editor, PageLayout current, Action<PageLayout> change)
        {
            PageLayout page = current.Clone();
            change(page);
            editor.ViewPage(page);
        }

        // Width and height in millimetres; Enter in either sets them as a custom paper size.
        private static StackPanelControl CustomSizeFields(DocumentEditorControl editor, PageLayout current)
        {
            Vector2 mm = current.SizePx() / PageLayout.PxPerMm;
            TextBoxControl width = SizeField(mm.X);
            TextBoxControl height = SizeField(mm.Y);
            width.onCommit = height.onCommit = _ =>
            {
                SetCustomSize(editor, width.text, height.text);
                editor.FocusCaret();
            };

            StackPanelControl row = new StackPanelControl { orientation = StackPanelControl.Orientation.Horizontal, Spacing = 4f, padding = new Thickness(4f) };
            row.AddChild(Caption("Custom"));
            row.AddChild(width);
            row.AddChild(Caption("x"));
            row.AddChild(height);
            row.AddChild(Caption("mm"));
            return row;
        }

        private static LabelControl Caption(string text) => new LabelControl
        {
            fontSize = captionSize,
            role = PaletteRole.MutedInk,
            hitTestable = false,
            text = text
        };

        private static TextBoxControl SizeField(float mm) => new TextBoxControl
        {
            preferredWidth = 56f,
            preferredHeight = 24f,
            fontSize = captionSize,
            text = Mm(mm)
        };

        // Sets a custom paper size from two millimetre strings; false when either is not a positive number.
        public static bool SetCustomSize(DocumentEditorControl editor, string width, string height)
        {
            PageLayout? current = editor.Page;
            if (current == null
                || !float.TryParse(width, NumberStyles.Float, CultureInfo.InvariantCulture, out float w)
                || !float.TryParse(height, NumberStyles.Float, CultureInfo.InvariantCulture, out float h)
                || w <= 0f || h <= 0f) return false;

            PageLayout page = current.Clone();
            page.size = PageSize.Custom;
            page.width = w;
            page.height = h;
            page.landscape = false;
            editor.SetPage(page);
            return true;
        }

        // The presets, then a field per side.
        internal static List<ContextMenuEntry> MarginEntries(DocumentEditorControl editor, PageLayout current)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(marginOptions.Length + 2);
            foreach ((string caption, float mm) in marginOptions)
            {
                float picked = mm;
                entries.Add(PageEntry(editor, current, caption,
                    page => page.marginTop = page.marginBottom = page.marginLeft = page.marginRight = picked));
            }

            entries.Add(new ContextMenuLine());
            StackPanelControl row = new StackPanelControl { orientation = StackPanelControl.Orientation.Horizontal, Spacing = 4f, padding = new Thickness(4f) };
            foreach ((string side, Func<PageLayout, float> get, Action<PageLayout, float> set) in MarginSides())
            {
                row.AddChild(new LabelControl
                {
                    text = side,
                    fontSize = marginCaptionSize,
                    role = PaletteRole.MutedInk,
                    verticalPosition = 0.5f
                });
                TextBoxControl field = MarginField(() => editor, set);
                field.text = Mm(get(current));
                row.AddChild(field);
            }
            entries.Add(new ContextMenuContent(row));
            return entries;
        }

        internal static (string, Func<PageLayout, float>, Action<PageLayout, float>)[] MarginSides() => new (string, Func<PageLayout, float>, Action<PageLayout, float>)[]
        {
            ("T", page => page.marginTop, (page, mm) => page.marginTop = mm),
            ("B", page => page.marginBottom, (page, mm) => page.marginBottom = mm),
            ("L", page => page.marginLeft, (page, mm) => page.marginLeft = mm),
            ("R", page => page.marginRight, (page, mm) => page.marginRight = mm)
        };

        // A millimetre field; Enter sets that side of the target's page, anything unparseable changes nothing.
        internal static TextBoxControl MarginField(Func<DocumentEditorControl?> target, Action<PageLayout, float> set)
        {
            TextBoxControl field = new TextBoxControl
            {
                preferredWidth = marginFieldWidth,
                preferredHeight = 22f,
                fontSize = marginCaptionSize,
                role = PaletteRole.Field
            };
            field.onCommit = text =>
            {
                DocumentEditorControl? editor = target();
                PageLayout? current = editor?.Page;
                if (editor == null || current == null) return;

                if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float mm) && mm >= 0f)
                    ChangePage(editor, current, page => set(page, mm));
                else editor.FocusCaret();
            };
            return field;
        }

        internal static string Mm(float mm) => mm.ToString("0.#", CultureInfo.InvariantCulture);

        private static ContextMenuButton PageEntry(DocumentEditorControl editor, PageLayout current, string caption,
            Action<PageLayout> change) => new ContextMenuButton(caption, () => ChangePage(editor, current, change));

        // Changes a copy, so an inherited editor-wide page is never written through.
        internal static void ChangePage(DocumentEditorControl editor, PageLayout current, Action<PageLayout> change)
        {
            PageLayout page = current.Clone();
            change(page);
            editor.SetPage(page);
            editor.FocusCaret();
        }
        #endregion

        #region ---- cells ----
        internal static List<ContextMenuEntry> FillEntries(SheetEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(highlightOptions.Length);
            foreach ((string caption, string hex) in highlightOptions)
            {
                string picked = hex;
                entries.Add(new ContextMenuButton(caption, () =>
                {
                    if (picked.Length > 0) lastHighlight = picked;
                    editor.On(() => editor.SetFill(picked));
                }));
            }
            return entries;
        }

        // General, Number, Percent and Currency for whichever sheet the target is when an entry runs.
        internal static List<ContextMenuEntry> NumberEntries(Func<SheetEditorControl?> target)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(numberOptions.Length);
            foreach ((string caption, string? number) in numberOptions)
            {
                string? picked = number;
                entries.Add(new ContextMenuButton(caption, () =>
                {
                    SheetEditorControl? editor = target();
                    if (editor?.document != null) editor.On(() => editor.SetNumberFormat(picked));
                }));
            }
            return entries;
        }

        internal static string NumberCaption(string? number)
        {
            foreach ((string caption, string? option) in numberOptions)
                if (option == number) return caption;

            return "Custom";
        }
        #endregion

        // A font list row; acts on press and leaves the active control where it was.
        private sealed class FontRowButton : ButtonControl
        {
            public Action? pressed;

            public override bool takesActiveControl => false;

            public override bool OnPointerPress(PointerEvent e)
            {
                base.OnPointerPress(e);
                if (e.button == PointerEvent.leftButton) pressed?.Invoke();
                return true;
            }
        }
    }
}
