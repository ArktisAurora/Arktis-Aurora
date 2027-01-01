using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Planner;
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
        internal static SheetLine lastLine = SheetLine.Thin;

        private const string DefaultColour = "#E06C75";

        // what the size field will accept
        private const int minPx = 6;
        private const int maxPx = 200;

        // metrics of the font list
        private const int captionSize = 13;
        private const float fontListWidth = 220f;
        private const float fontListHeight = 360f;
        private const float fontRowHeight = 26f;
        private const int fontRowSize = 14;

        // pixels at 100% zoom to a point
        private const float PxPerPt = 96f / 72f;

        // what a font's plain face is called among its variants
        private const string PlainVariant = "Regular";

        // Puts what was used last back to what a launch starts with.
        internal static void ForgetLast()
        {
            lastColour = DefaultColour;
            lastHighlight = MarkdownFormat.DefaultHighlightHex;
            lastBullet = ListMarker.Disc;
            lastNumber = ListMarker.Decimal;
            lastLine = SheetLine.Thin;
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
        private static readonly string[] marginNames = { "Normal", "Narrow", "Wide" };
        private static readonly float[] marginSizes = { 25.4f, 12.7f, 50.8f };

        // line heights, as multiples of the font size
        private static readonly string[] lineHeightNames = { "1", "1.15", "1.5", "2" };
        private static readonly float[] lineHeights = { 1f, 1.15f, 1.5f, 2f };

        private static readonly string[] checkedEnds = { "Bottom", "Top" };

        private static readonly (string caption, string? number)[] numberOptions =
        {
            ("General", null),
            ("Number", "#,##0.00"),
            ("Percent", "0.00%"),
            ("Currency", "€#,##0.00")
        };

        private static readonly (string caption, SheetEdges edges)[] borderOptions =
        {
            ("All", SheetEdges.All),
            ("Outside", SheetEdges.Outside),
            ("Inside", SheetEdges.Inside),
            ("Top", SheetEdges.Top),
            ("Bottom", SheetEdges.Bottom),
            ("Left", SheetEdges.Left),
            ("Right", SheetEdges.Right)
        };

        private static readonly string[] lineNames = { "Thin", "Thick" };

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
            entries.Add(new ContextMenuContent(FontList(asset => PickFont(editor, asset)), true));
            return entries;
        }

        internal static List<ContextMenuEntry> FontEntries(SheetEditorControl editor) => new List<ContextMenuEntry>(1)
        {
            new ContextMenuContent(FontList(asset => editor.On(() => editor.SetFont(asset))), true)
        };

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
        private static ScrollableControl FontList(Action<string> pick)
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
                rows.AddChild(FontRow(family, asset, () => pick(picked)));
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
                        () => FontLibrary.Import(picked, pick)));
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
            return SizeField(current, px =>
            {
                if (isRange) editor.ApplyStyleTo(from, to, new StyleDelta(fontSize: px));
                else editor.ArmStyle(new StyleDelta(fontSize: px));
            }, () => Leave(editor));
        }

        // A field for the selected cells' size; the sheet gets the keyboard back once the key that closed it is through.
        internal static List<ContextMenuEntry> TextSizeEntries(SheetEditorControl editor, string current) =>
            SizeField(current, editor.SetTextSize, () =>
            {
                ContextMenus.Close();
                UIEngine.SetActiveControl(null!);
                Engine.Post(() =>
                {
                    if (!editor.destroyed) editor.On(static () => { });
                });
            });

        private static List<ContextMenuEntry> SizeField(string current, Action<int> pick, Action leave)
        {
            Control panel = Control.ParseXML("text-size");
            TextBoxControl field = (TextBoxControl)panel.FindByName("TextSize.Field");
            field.text = current;
            field.onCancel = leave;
            field.onCommit = value =>
            {
                if (int.TryParse(value, out int px) && px >= minPx && px <= maxPx) pick(px);
                leave();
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

        #region ---- list ----
        private static readonly string[] showNames = { "Always", "Dated only" };
        private static readonly string[] depthNames = { "One entry", "1", "2", "3", "All" };
        private static readonly string[] archiveNames = { "End of day", "When ticked" };
        private static readonly string[] dayNames = { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };

        internal static List<ContextMenuEntry> ListShowEntries(DocumentEditorControl editor) =>
            ListShowEntries(() => editor.activeDocument.list, editor.SetList);

        // The settings a planner has too, over whichever holds them.
        internal static List<ContextMenuEntry> ListShowEntries(Func<NoteListSettings> list, Action<NoteListSettings> set) => new List<ContextMenuEntry>(1)
        {
            new ContextMenuChoices("In the app calendar", showNames, () => list().isDatedOnly ? 1 : 0,
                index => set(list() with { show = index == 1 ? "Dated" : "Always" }))
        };

        internal static List<ContextMenuEntry> ListDepthEntries(DocumentEditorControl editor) => new List<ContextMenuEntry>(1)
        {
            new ContextMenuChoices("Down to level", depthNames, () => editor.activeDocument.list.depthStep,
                index => editor.SetList(editor.activeDocument.list with { depth = NoteListSettings.depths[index] }))
        };

        internal static List<ContextMenuEntry> ListOnTopEntries(DocumentEditorControl editor) =>
            ListOnTopEntries(() => editor.activeDocument.list, editor.SetList);

        internal static List<ContextMenuEntry> ListOnTopEntries(Func<NoteListSettings> list, Action<NoteListSettings> set)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(dayNames.Length);
            for (int i = 0; i < dayNames.Length; i++)
            {
                int day = i;
                entries.Add(new ContextMenuCheck(dayNames[i], () => list().IsOnTop(day),
                    _ => set(list() with { onTop = list().FlipDay(day) })));
            }
            return entries;
        }

        internal static List<ContextMenuEntry> ListArchiveEntries(DocumentEditorControl editor) => new List<ContextMenuEntry>(1)
        {
            new ContextMenuChoices("Done tasks leave", archiveNames, () => (int)editor.activeDocument.list.archiveTime,
                index => editor.SetList(editor.activeDocument.list with { archive = ((ArchiveTime)index).ToString() }))
        };

        internal static List<ContextMenuEntry> ListColourEntries(DocumentEditorControl editor) =>
            ListColourEntries(() => editor.activeDocument.list, editor.SetList);

        internal static List<ContextMenuEntry> ListColourEntries(Func<NoteListSettings> list, Action<NoteListSettings> set) => new List<ContextMenuEntry>(1)
        {
            new ContextMenuContent(Picker(list().colorHex, hex => set(list() with { color = hex })))
        };
        #endregion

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

        // The kinds of checklist and, in one that sorts itself, where ticked items go in every such list.
        internal static List<ContextMenuEntry> ChecklistEntries(DocumentEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(4)
            {
                new ContextMenuButton("Checklist", editor.ToggleTasks),
                new ContextMenuButton("Ticked items to the bottom", editor.ToggleSortedTasks)
            };
            if (editor.CaretBlock?.listKind != ListKind.SortedTask) return entries;

            SortedTasksSetting sorted = SettingsRegistry.Get<UISettings>().sortedTasks;
            entries.Add(new ContextMenuLine());
            entries.Add(new ContextMenuChoices("Ticked items go", checkedEnds, () => (int)sorted.checkedEnd, index =>
            {
                sorted.checkedEnd = (SortedTasksSetting.CheckedEnd)index;
                SettingsRegistry.Commit();
                editor.SortCaretChecklist();
            }));
            return entries;
        }
        #endregion

        #region ---- fields ----
        // A field in a unit: value and set work in pixels, shown and typed as so many of the unit, perUnit pixels each.
        private static ContextMenuField Measure(string caption, string unit, float perUnit, Func<float?> value, Action<float> set, float least = 0f) =>
            new ContextMenuField(caption,
                () => value() is float px ? (px / perUnit).ToString("0.##", CultureInfo.InvariantCulture) + unit : string.Empty,
                typed =>
                {
                    if (IsNumber(typed, unit, out float amount) && amount >= least) set(amount * perUnit);
                });

        private static ContextMenuField Millimetres(string caption, Func<float?> value, Action<float> set, float least = 0f) =>
            Measure(caption, " mm", PageLayout.PxPerMm, value, set, least);

        // A typed number, with its unit or without.
        private static bool IsNumber(string typed, string unit, out float amount)
        {
            ReadOnlySpan<char> number = typed.AsSpan().Trim();
            ReadOnlySpan<char> suffix = unit.AsSpan().Trim();
            if (suffix.Length > 0 && number.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) number = number[..^suffix.Length];
            return float.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out amount) && float.IsFinite(amount);
        }

        // The option a value is, or -1.
        private static int IndexOf(float[] options, float? value)
        {
            for (int i = 0; i < options.Length; i++)
                if (value is float v && MathF.Abs(options[i] - v) < 0.001f) return i;

            return -1;
        }
        #endregion

        #region ---- paragraphs ----
        // What every paragraph of a run has; null when they differ.
        private static float? Shared(DocumentEditorControl editor, int first, int last, Func<NoteBlock, float> get)
        {
            List<NoteBlock> blocks = editor.activeDocument.Blocks();
            if (last >= blocks.Count) return null;

            float value = get(blocks[first]);
            for (int b = first + 1; b <= last; b++)
                if (get(blocks[b]) != value) return null;

            return value;
        }

        // Both panels act on the paragraphs selected when they opened: a box takes the caret from the note.
        internal static List<ContextMenuEntry> LineSpacingEntries(DocumentEditorControl editor)
        {
            if (!editor.SelectedParagraphs(out int first, out int last)) return new List<ContextMenuEntry>();

            return new List<ContextMenuEntry>
            {
                new ContextMenuChoices("", lineHeightNames,
                    () => IndexOf(lineHeights, Shared(editor, first, last, block => block.lineHeight ?? editor.activeDocument.layout.lineHeight)),
                    index => editor.ChangeParagraphs(first, last, block => block.lineHeight = lineHeights[index])),
                new ContextMenuLine(),
                Measure("Before", " pt", PxPerPt,
                    () => Shared(editor, first, last, block => block.spaceBefore ?? editor.activeDocument.layout.blockSpacing),
                    px => editor.ChangeParagraphs(first, last, block => block.spaceBefore = px))
            };
        }

        // A hanging indent is a first line that starts left of the others, so Left is where the leftmost line starts.
        internal static List<ContextMenuEntry> ParagraphEntries(DocumentEditorControl editor)
        {
            if (!editor.SelectedParagraphs(out int first, out int last)) return new List<ContextMenuEntry>();

            ContextMenuField Indent(string caption, Func<NoteBlock, float> get, Action<NoteBlock, float> set) =>
                Millimetres(caption, () => Shared(editor, first, last, get), px => editor.ChangeParagraphs(first, last, block => set(block, px)));

            ContextMenuCheck Check(string caption, Func<NoteBlock, bool> get, Action<NoteBlock, bool> set) =>
                new ContextMenuCheck(caption, () => Shared(editor, first, last, block => get(block) ? 1f : 0f) == 1f,
                    isOn => editor.ChangeParagraphs(first, last, block => set(block, isOn)));

            return new List<ContextMenuEntry>
            {
                new ContextMenuTitle("Indents"),
                Indent("Left", block => block.leftIndent - Hanging(block), (block, px) => block.leftIndent = px + Hanging(block)),
                Indent("Right", block => block.rightIndent, (block, px) => block.rightIndent = px),
                Indent("First line", block => MathF.Max(0f, block.firstIndent), (block, px) => SetFirstLine(block, px, 0f)),
                Indent("Hanging", Hanging, (block, px) => SetFirstLine(block, 0f, px)),
                new ContextMenuLine(),
                Check("Keep with next", block => block.keepWithNext, (block, isOn) => block.keepWithNext = isOn),
                Check("Keep lines together", block => block.keepTogether, (block, isOn) => block.keepTogether = isOn),
                Check("Starts a new page", block => block.pageBreak != PageBreak.None, (block, isOn) => block.pageBreak = isOn ? PageBreak.Page : PageBreak.None)
            };
        }

        private static float Hanging(NoteBlock block) => MathF.Max(0f, -block.firstIndent);

        // Moves in the first line, or every line but the first; the one not given goes.
        private static void SetFirstLine(NoteBlock block, float firstLine, float hanging)
        {
            float left = block.leftIndent - Hanging(block);
            block.firstIndent = firstLine - hanging;
            block.leftIndent = left + hanging;
        }
        #endregion

        #region ---- tables and pictures ----
        internal static List<ContextMenuEntry> TableSizeEntries(DocumentEditorControl editor) => new List<ContextMenuEntry>
        {
            Millimetres("Column width", () => editor.CaretColumnWidth is > 0f and float width ? width : null, editor.SetCaretColumnWidth)
        };

        internal static List<ContextMenuEntry> PictureSizeEntries(DocumentEditorControl editor)
        {
            Vector2? Size() => editor.PictureLook(out Vector2 size, out _, out _) ? size : null;
            Vector2? Native() => editor.PictureLook(out _, out Vector2 native, out _) && native.X > 0f ? native : null;

            return new List<ContextMenuEntry>
            {
                Millimetres("Width", () => Size()?.X, px => { if (Size() is Vector2 size) editor.SetPictureSize(new Vector2(px, size.Y)); }),
                Millimetres("Height", () => Size()?.Y, px => { if (Size() is Vector2 size) editor.SetPictureSize(new Vector2(size.X, px)); }),
                Measure("Scale", "%", 1f, () => Size()?.X / Native()?.X * 100f,
                    percent => { if (Native() is Vector2 native) editor.SetPictureSize(native * percent / 100f, true); }, 1f)
            };
        }

        internal static List<ContextMenuEntry> RotateEntries(DocumentEditorControl editor)
        {
            float Angle() => editor.PictureLook(out _, out _, out float degrees) ? degrees : 0f;

            return new List<ContextMenuEntry>
            {
                new ContextMenuButton("Left 90 degrees", () => editor.SetPictureRotation(Angle() - 90f)),
                new ContextMenuButton("Right 90 degrees", () => editor.SetPictureRotation(Angle() + 90f)),
                Measure("Angle in degrees", "", 1f, () => Angle(), editor.SetPictureRotation, float.MinValue)
            };
        }
        #endregion

        #region ---- page ----
        internal static string PaperCaption(PageLayout? page) =>
            page == null ? string.Empty
            : page.size == PageSize.Custom ? $"{Mm(page.width)} x {Mm(page.height)}"
            : page.size.ToString();

        // The paper sizes, then the paper's own width and height, which make a size of the user's own.
        internal static List<ContextMenuEntry> PaperEntries(Func<PageLayout?> current, Action<PageLayout> set)
        {
            Vector2? Paper() => current()?.SizePx();

            return new List<ContextMenuEntry>
            {
                PaperChoices(current, set, PageSize.A0, PageSize.A6),
                PaperChoices(current, set, PageSize.B4, PageSize.B5),
                PaperChoices(current, set, PageSize.Letter, PageSize.Executive),
                new ContextMenuLine(),
                Millimetres("Width", () => Paper()?.X, px => SetCustomSize(current(), set, Mm(px / PageLayout.PxPerMm), Mm(Paper()!.Value.Y / PageLayout.PxPerMm))),
                Millimetres("Height", () => Paper()?.Y, px => SetCustomSize(current(), set, Mm(Paper()!.Value.X / PageLayout.PxPerMm), Mm(px / PageLayout.PxPerMm)))
            };
        }

        // One row of the paper sizes from first to last.
        private static ContextMenuChoices PaperChoices(Func<PageLayout?> current, Action<PageLayout> set, PageSize first, PageSize last)
        {
            string[] names = new string[last - first + 1];
            for (int i = 0; i < names.Length; i++) names[i] = (first + i).ToString();

            return new ContextMenuChoices("", names,
                () => current()?.size is PageSize size && size >= first && size <= last ? size - first : -1,
                index => EditPage(current(), set, page => page.size = first + index));
        }

        // The zoom of every open file, then what the view alone shows.
        internal static List<ContextMenuEntry> ViewPanel(DocumentEditorControl editor, PageLayout current)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(20)
            {
                Measure("Zoom", "%", 1f, () => DocumentEditorControl.DocumentZoom * 100f, DocumentEditorControl.SetZoom, 1f),
                new ContextMenuLine()
            };
            entries.AddRange(ViewEntries(editor, current));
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

        // Sets a custom paper size from two millimetre strings; false when either is not a positive number or no text fits.
        public static bool SetCustomSize(DocumentEditorControl editor, string width, string height) =>
            SetCustomSize(editor.Page, page => editor.SetPage(page), width, height);

        private static bool SetCustomSize(PageLayout? current, Action<PageLayout> set, string width, string height)
        {
            if (current == null
                || !float.TryParse(width, NumberStyles.Float, CultureInfo.InvariantCulture, out float w)
                || !float.TryParse(height, NumberStyles.Float, CultureInfo.InvariantCulture, out float h)
                || w <= 0f || h <= 0f) return false;

            PageLayout page = current.Clone();
            page.size = PageSize.Custom;
            page.width = w;
            page.height = h;
            page.landscape = false;
            if (!CanBecome(current, page)) return false;

            set(page);
            return true;
        }

        // The presets, then a field per side.
        internal static List<ContextMenuEntry> MarginEntries(Func<PageLayout?> current, Action<PageLayout> set)
        {
            ContextMenuField Side(string caption, Func<PageLayout, float> get, Action<PageLayout, float> write) =>
                Measure(caption, " mm", 1f, () => current() is PageLayout page ? get(page) : null, mm => EditPage(current(), set, page => write(page, mm)));

            return new List<ContextMenuEntry>
            {
                new ContextMenuChoices("", marginNames,
                    () => current() is PageLayout page && page.marginTop == page.marginBottom && page.marginLeft == page.marginRight
                        && page.marginTop == page.marginLeft ? IndexOf(marginSizes, page.marginTop) : -1,
                    index => EditPage(current(), set, page => page.marginTop = page.marginBottom = page.marginLeft = page.marginRight = marginSizes[index])),
                new ContextMenuLine(),
                Side("Top", page => page.marginTop, (page, mm) => page.marginTop = mm),
                Side("Bottom", page => page.marginBottom, (page, mm) => page.marginBottom = mm),
                Side("Left", page => page.marginLeft, (page, mm) => page.marginLeft = mm),
                Side("Right", page => page.marginRight, (page, mm) => page.marginRight = mm)
            };
        }

        private static string Mm(float mm) => mm.ToString("0.#", CultureInfo.InvariantCulture);

        // Changes a copy, so an inherited editor-wide page is never written through.
        internal static void EditPage(PageLayout? current, Action<PageLayout> set, Action<PageLayout> change)
        {
            if (current == null) return;

            PageLayout page = current.Clone();
            change(page);
            if (CanBecome(current, page)) set(page);
        }

        // Whether a page may take a new layout: not one that leaves no room for text, unless it had none before.
        private static bool CanBecome(PageLayout current, PageLayout page) => page.HasTextRoom() || !current.HasTextRoom();
        #endregion

        #region ---- print ----
        internal static List<ContextMenuEntry> PrintAreaEntries(SheetEditorControl editor) => new List<ContextMenuEntry>(2)
        {
            new ContextMenuButton("Print the selection", () => editor.On(() => editor.SetPrintArea(true))),
            new ContextMenuButton("Print everything", () => editor.On(() => editor.SetPrintArea(false)))
        };

        internal static List<ContextMenuEntry> RepeatEntries(SheetEditorControl editor) => new List<ContextMenuEntry>(3)
        {
            new ContextMenuButton("Rows at the top", () => editor.On(() => editor.Repeat(false))),
            new ContextMenuButton("Columns at the left", () => editor.On(() => editor.Repeat(true))),
            new ContextMenuButton("None", () => editor.On(editor.RepeatNothing))
        };

        // A percentage, or how many sheets of paper to fit in; setting one clears the other.
        internal static List<ContextMenuEntry> FitEntries(SheetEditorControl editor)
        {
            static float? Shown(int value) => value > 0 ? value : null;

            return new List<ContextMenuEntry>(3)
            {
                Measure("Scale", "%", 1f, () => editor.printing.IsFitted ? null : editor.printing.scale,
                    percent => editor.SetPrint(print =>
                    {
                        print.scale = (int)MathF.Min(percent, SheetPrint.mostScale);
                        print.pagesWide = print.pagesTall = 0;
                    }), SheetPrint.leastScale),
                Measure("Pages wide", "", 1f, () => Shown(editor.printing.pagesWide), pages => editor.SetPrint(print =>
                {
                    print.pagesWide = (int)MathF.Min(pages, SheetPrint.mostPages);
                    print.scale = 100;
                })),
                Measure("Pages tall", "", 1f, () => Shown(editor.printing.pagesTall), pages => editor.SetPrint(print =>
                {
                    print.pagesTall = (int)MathF.Min(pages, SheetPrint.mostPages);
                    print.scale = 100;
                }))
            };
        }

        internal static List<ContextMenuEntry> PrintEntries(SheetEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(3) { new ContextMenuButton("Print...", () => editor.On(TextInputActions.Print)) };
            if (editor.document.isCsv) return entries;

            entries.Add(new ContextMenuLine());
            entries.Add(new ContextMenuCheck("Grid lines", () => editor.printing.hasGridLines, isOn => editor.SetPrint(print => print.hasGridLines = isOn)));
            return entries;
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

        // General, Number, Percent and Currency, then the active cell's format as its code.
        internal static List<ContextMenuEntry> NumberEntries(SheetEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(numberOptions.Length + 2);
            foreach ((string caption, string? number) in numberOptions)
            {
                string? picked = number;
                entries.Add(new ContextMenuButton(caption, () => editor.On(() => editor.SetNumberFormat(picked))));
            }

            entries.Add(new ContextMenuLine());
            entries.Add(new ContextMenuField("Custom code",
                () => editor.page.Format(editor.activeRow, editor.activeColumn).number ?? string.Empty,
                typed =>
                {
                    string code = typed.Trim();
                    if (code.Length == 0) editor.SetNumberFormat(null);
                    else if (IsNumberCode(code)) editor.SetNumberFormat(code);
                }));
            return entries;
        }

        // Whether numbers can be written by a code.
        private static bool IsNumberCode(string code)
        {
            try
            {
                0d.ToString(code, CultureInfo.InvariantCulture);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        // The sizes of the selected columns and rows.
        internal static List<ContextMenuEntry> BandSizeEntries(SheetEditorControl editor) => new List<ContextMenuEntry>
        {
            Millimetres("Row height", () => editor.BandSize(false), px => editor.SetBandSize(false, px)),
            Millimetres("Column width", () => editor.BandSize(true), px => editor.SetBandSize(true, px))
        };

        // Which edges of the selection get a line, then the line the next one is drawn with.
        internal static List<ContextMenuEntry> BorderEntries(SheetEditorControl editor)
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(11);
            foreach ((string caption, SheetEdges edges) in borderOptions)
            {
                SheetEdges picked = edges;
                entries.Add(new ContextMenuButton(caption, () => editor.On(() => editor.SetBorders(picked, lastLine))));
            }
            entries.Insert(3, new ContextMenuButton("None", () => editor.On(() => editor.SetBorders(SheetEdges.All, SheetLine.None))));
            entries.Insert(4, new ContextMenuLine());
            entries.Add(new ContextMenuLine());
            entries.Add(new ContextMenuChoices(string.Empty, lineNames, () => (int)lastLine - 1, index => lastLine = (SheetLine)(index + 1)));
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
