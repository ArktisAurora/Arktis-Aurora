using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.Core.UI.Text;
using System.Globalization;

namespace ArctisAurora.Core.UI.EditingBar
{
    // The bar over a document or a note.
    internal sealed class DocumentBar : BarFunctions
    {
        private readonly DocumentEditorControl editor;

        // what the note allows, read once a tick
        private bool canWrite;
        private bool canStyle;
        private bool canLayOut;

        // the caret's paragraph and the note's page, read once a tick
        private BlockControl? block;
        private PageLayout? page;

        // the selection's look, what it holds several of, and the selection both were worked out for
        private CaretStyle? style;
        private SelectionMix mix;
        private CaretSlot mixAnchor;
        private CaretSlot mixCaret;
        private int mixVersion = -1;

        // the values shown as text, and what they were made from
        private string? fontAsset;
        private string fontText = string.Empty;
        private int size;
        private string sizeText = string.Empty;
        private (PageSize size, float width, float height)? paper;
        private string paperText = string.Empty;

        public DocumentBar(DocumentEditorControl editor) => this.editor = editor;

        internal override void Refresh(EditingBarControl bar)
        {
            canWrite = editor.IsWritable;
            canStyle = canWrite && editor.TakesStyles;
            canLayOut = canWrite && editor.CanAlign;
            block = editor.CaretBlock;
            page = editor.Page;

            if (!editor.SelectionEnds(out CaretSlot anchor, out CaretSlot caret))
            {
                style = editor.StyleSource;
                mix = SelectionMix.None;
                mixVersion = -1;
            }
            else if (mixVersion != editor.version || !anchor.Equals(mixAnchor) || !caret.Equals(mixCaret))
            {
                style = editor.StyleSource;
                mix = editor.Mix();
                mixVersion = editor.version;
                mixAnchor = anchor;
                mixCaret = caret;
            }

            string font = style?.fontName ?? "default";
            if (fontAsset != font)
            {
                fontAsset = font;
                fontText = FontLibrary.FamilyOf(font);
            }

            int px = (int)MathF.Round(style?.fontSize ?? 0f);
            if (size != px)
            {
                size = px;
                sizeText = px > 0 ? px.ToString(CultureInfo.InvariantCulture) : string.Empty;
            }

            (PageSize, float, float)? shown = page == null ? null : (page.size, page.width, page.height);
            if (paper != shown)
            {
                paper = shown;
                paperText = BarMenus.PaperCaption(page);
            }
        }

        private bool Has(SelectionMix part) => (mix & part) != 0;

        // The value the selection shares: empty when it has several, null for the slot's own name before there is a caret.
        private string? Value(SelectionMix part, string value) => style == null ? null : Has(part) ? string.Empty : value;

        private bool IsAligned(TextAlignment alignment) =>
            canLayOut && !Has(SelectionMix.Alignment) && editor.CaretBlockAlignment == alignment;

        private bool IsNumbered => block?.listKind == ListKind.Bullet && ListMarkers.IsNumbered(block.listMarker ?? ListMarker.Disc);

        private static SlotState One(bool can, bool isOn = false) => new SlotState(can ? SlotUse.One : SlotUse.None, isOn);

        private static SlotState Many(bool can, bool isOn = false, string? text = null, string? colourHex = null) =>
            can ? new SlotState(SlotUse.Many, isOn, text, colourHex) : default;

        internal override SlotState StateOf(BarSlot slot)
        {
            SlotState state = UseOf(slot);
            return editor.IsMarkdown && IsLost(slot) && state.use != SlotUse.None ? state.AsLost() : state;
        }

        // Whether a Markdown file drops what the slot makes.
        private static bool IsLost(BarSlot slot) => slot is BarSlot.Font or BarSlot.TextSize
            or BarSlot.AlignLeft or BarSlot.AlignCentre or BarSlot.AlignRight or BarSlot.Justify
            or BarSlot.LineSpacing or BarSlot.Paragraph or BarSlot.MergeCells or BarSlot.TableSize or BarSlot.PageNumbers;

        private SlotState UseOf(BarSlot slot)
        {
            switch (slot)
            {
                case BarSlot.Undo or BarSlot.Redo or BarSlot.Cut: return One(canWrite);
                case BarSlot.Copy: return One(true);
                case BarSlot.Paste: return Many(canWrite);

                case BarSlot.Style: return Many(canStyle, false, Value(SelectionMix.Style, BarMenus.StyleCaption(editor.CaretBlockStyling)));
                case BarSlot.Font: return Many(canStyle, false, Value(SelectionMix.Font, fontText));
                case BarSlot.TextSize: return Many(canStyle, false, Value(SelectionMix.Size, sizeText));
                case BarSlot.Bold: return One(canStyle, style?.bold == true && !Has(SelectionMix.Bold));
                case BarSlot.Italic: return One(canStyle, style?.italic == true && !Has(SelectionMix.Italic));
                case BarSlot.Underline: return One(canStyle, style?.underline == true && !Has(SelectionMix.Underline));
                case BarSlot.Strikethrough: return One(canStyle, style?.strikethrough == true && !Has(SelectionMix.Strikethrough));
                case BarSlot.MoreText:
                    return Many(canStyle, style?.code == true && !Has(SelectionMix.Code)
                        || style is { script: not TextScript.None } && !Has(SelectionMix.Script));
                case BarSlot.TextColour: return Many(canStyle, false, null, BarMenus.lastColour);
                case BarSlot.Highlight: return Many(canStyle, style?.highlightHex != null && !Has(SelectionMix.Highlight), null, BarMenus.lastHighlight);
                case BarSlot.AlignLeft: return One(canLayOut, IsAligned(TextAlignment.Left));
                case BarSlot.AlignCentre: return One(canLayOut, IsAligned(TextAlignment.Center));
                case BarSlot.AlignRight: return One(canLayOut, IsAligned(TextAlignment.Right));
                case BarSlot.Justify: return One(canLayOut, IsAligned(TextAlignment.Justify));
                case BarSlot.Bullets: return Many(canStyle, block?.listKind == ListKind.Bullet && !IsNumbered);
                case BarSlot.Numbers: return Many(canStyle, IsNumbered);
                case BarSlot.Checklist: return Many(canStyle, block?.listKind is ListKind.Task or ListKind.SortedTask);
                case BarSlot.LessIndent or BarSlot.MoreIndent: return One(canStyle);
                case BarSlot.LineSpacing or BarSlot.Paragraph: return Many(canLayOut && block != null);

                case BarSlot.Table or BarSlot.Contents: return One(canLayOut && !editor.IsMarkdown && editor.IsOutsideTable);
                case BarSlot.Picture: return One(canStyle && editor.path != null);
                case BarSlot.Formula or BarSlot.Block: return Many(canStyle);

                case BarSlot.RowAbove or BarSlot.RowBelow or BarSlot.ColumnLeft or BarSlot.ColumnRight: return One(canWrite && editor.IsInTable);
                case BarSlot.DeleteCells or BarSlot.MergeCells or BarSlot.TableSize: return Many(canWrite && editor.IsInTable);

                case BarSlot.ObjectSize or BarSlot.Rotate or BarSlot.ObjectWrap: return Many(canWrite && editor.HasPictureSelected);

                case BarSlot.Paged: return One(CanPage, page?.mode == PageMode.Paged);
                case BarSlot.Pageless: return One(CanPage, page?.mode == PageMode.Pageless);
                case BarSlot.View: return Many(editor.TakesStyles && page != null);
                case BarSlot.Paper: return Many(CanPage, false, paperText);
                case BarSlot.Portrait: return One(CanPage, page?.landscape == false);
                case BarSlot.Landscape: return One(CanPage, page?.landscape == true);
                case BarSlot.Margins: return Many(CanPage);
                case BarSlot.PageNumbers: return One(CanPage, page?.pageNumbers == true);

                case BarSlot.PlannerView: return Many(editor.IsList, false, PlannerBar.noteName);
                case BarSlot.PlannerShow or BarSlot.PlannerDepth or BarSlot.PlannerOnTop or BarSlot.PlannerArchive or BarSlot.PlannerColour:
                    return Many(canWrite && editor.IsList);

                default: return default;
            }
        }

        private bool CanPage => canStyle && page != null;

        internal override void Run(BarSlot slot)
        {
            if (!ReferenceEquals(TextInputActions.Editor(), editor)) editor.FocusCaret();

            switch (slot)
            {
                case BarSlot.Undo: editor.Undo(); break;
                case BarSlot.Redo: editor.Redo(); break;
                case BarSlot.Cut: TextInputActions.Cut(); break;
                case BarSlot.Copy: TextInputActions.Copy(); break;
                case BarSlot.Paste: SheetActions.PasteLink(); break;

                case BarSlot.Bold: TextInputActions.Bold(); break;
                case BarSlot.Italic: TextInputActions.Italic(); break;
                case BarSlot.Underline: TextInputActions.Underline(); break;
                case BarSlot.Strikethrough: TextInputActions.Strikethrough(); break;
                case BarSlot.TextColour: editor.ApplyStyle(new StyleDelta(colorHex: BarMenus.lastColour)); break;
                case BarSlot.Highlight: editor.ApplyStyle(new StyleDelta(highlightHex: BarMenus.lastHighlight)); break;
                case BarSlot.AlignLeft: editor.SetAlignment(TextAlignment.Left); break;
                case BarSlot.AlignCentre: editor.SetAlignment(TextAlignment.Center); break;
                case BarSlot.AlignRight: editor.SetAlignment(TextAlignment.Right); break;
                case BarSlot.Justify: editor.SetAlignment(TextAlignment.Justify); break;
                case BarSlot.Bullets: editor.ToggleBullets(BarMenus.lastBullet); break;
                case BarSlot.Numbers: editor.ToggleNumbers(BarMenus.lastNumber); break;
                case BarSlot.Checklist: editor.ToggleTasks(); break;
                case BarSlot.LessIndent: TextInputActions.Outdent(); break;
                case BarSlot.MoreIndent: TextInputActions.Indent(); break;

                case BarSlot.Table: editor.InsertTable(); break;
                case BarSlot.Contents: editor.InsertToc(); break;
                case BarSlot.Picture: TextInputActions.InsertPicture(); break;
                case BarSlot.Formula: editor.InsertFormula(false); break;

                case BarSlot.RowAbove: TextInputActions.InsertRowAbove(); break;
                case BarSlot.RowBelow: TextInputActions.InsertRowBelow(); break;
                case BarSlot.ColumnLeft: TextInputActions.InsertColumnLeft(); break;
                case BarSlot.ColumnRight: TextInputActions.InsertColumnRight(); break;
                case BarSlot.MergeCells: TextInputActions.MergeCellRight(); break;

                case BarSlot.Paged: ChangePage(changed => changed.mode = PageMode.Paged); break;
                case BarSlot.Pageless: ChangePage(changed => changed.mode = PageMode.Pageless); break;
                case BarSlot.Portrait: ChangePage(changed => changed.landscape = false); break;
                case BarSlot.Landscape: ChangePage(changed => changed.landscape = true); break;
                case BarSlot.PageNumbers: ChangePage(changed => changed.pageNumbers = !changed.pageNumbers); break;
            }
        }

        private void ChangePage(Action<PageLayout> change)
        {
            BarMenus.EditPage(editor.Page, page => editor.SetPage(page), change);
            editor.FocusCaret();
        }

        internal override void TakeFocus()
        {
            if (!editor.destroyed) editor.FocusCaret();
        }

        internal override List<ContextMenuEntry> Menu(BarSlot slot)
        {
            if (!ReferenceEquals(TextInputActions.Editor(), editor)) editor.FocusCaret();

            switch (slot)
            {
                case BarSlot.Paste:
                    return new List<ContextMenuEntry>
                    {
                        new ContextMenuButton("A live link to the cells", SheetActions.PasteLink),
                        new ContextMenuButton("Without the link", TextInputActions.Paste)
                    };
                case BarSlot.Style: return BarMenus.StyleEntries(editor);
                case BarSlot.Font: return BarMenus.FontEntries(editor);
                case BarSlot.TextSize: return BarMenus.TextSizeEntries(editor, Has(SelectionMix.Size) ? string.Empty : sizeText);
                case BarSlot.MoreText:
                    return new List<ContextMenuEntry>
                    {
                        new ContextMenuButton("Subscript", TextInputActions.Subscript),
                        new ContextMenuButton("Superscript", TextInputActions.Superscript),
                        new ContextMenuLine(),
                        new ContextMenuButton("Inline code", TextInputActions.InlineCode)
                    };
                case BarSlot.TextColour: return BarMenus.ColourEntries(editor);
                case BarSlot.Highlight: return BarMenus.HighlightEntries(editor);
                case BarSlot.Bullets: return BarMenus.BulletEntries(editor);
                case BarSlot.Numbers: return BarMenus.NumberingEntries(editor);
                case BarSlot.Checklist: return BarMenus.ChecklistEntries(editor);
                case BarSlot.LineSpacing: return BarMenus.LineSpacingEntries(editor);
                case BarSlot.Paragraph: return BarMenus.ParagraphEntries(editor);
                case BarSlot.Formula:
                    return new List<ContextMenuEntry>
                    {
                        new ContextMenuButton("Inline", () => editor.InsertFormula(false)),
                        new ContextMenuButton("On its own line", () => editor.InsertFormula(true))
                    };
                case BarSlot.Block:
                    return new List<ContextMenuEntry>
                    {
                        new ContextMenuButton("Quote", () => editor.SetBlockStyling(TextStyleType.Quote)),
                        new ContextMenuButton("Code", () => editor.SetBlockStyling(TextStyleType.Code)),
                        new ContextMenuButton("Divider", editor.InsertRule)
                    };
                case BarSlot.DeleteCells:
                    return new List<ContextMenuEntry>
                    {
                        new ContextMenuButton("Row", TextInputActions.DeleteRow),
                        new ContextMenuButton("Column", TextInputActions.DeleteColumn),
                        new ContextMenuButton("Table", TextInputActions.DeleteTable)
                    };
                case BarSlot.MergeCells:
                    return new List<ContextMenuEntry>
                    {
                        new ContextMenuButton("Merge with the cell to the right", TextInputActions.MergeCellRight),
                        new ContextMenuButton("Merge with the cell below", TextInputActions.MergeCellDown),
                        new ContextMenuButton("Split", TextInputActions.SplitCell)
                    };
                case BarSlot.TableSize: return BarMenus.TableSizeEntries(editor);
                case BarSlot.ObjectSize: return BarMenus.PictureSizeEntries(editor);
                case BarSlot.Rotate: return BarMenus.RotateEntries(editor);
                case BarSlot.ObjectWrap: return BarMenus.WrapEntries(editor);
                case BarSlot.View:
                    return editor.ViewedPage is PageLayout viewed ? BarMenus.ViewPanel(editor, viewed) : base.Menu(slot);
                case BarSlot.Paper: return BarMenus.PaperEntries(() => editor.Page, page => editor.SetPage(page));
                case BarSlot.Margins: return BarMenus.MarginEntries(() => editor.Page, page => editor.SetPage(page));
                case BarSlot.PlannerView: return PlannerBar.NoteViews(editor);
                case BarSlot.PlannerShow: return BarMenus.ListShowEntries(editor);
                case BarSlot.PlannerDepth: return BarMenus.ListDepthEntries(editor);
                case BarSlot.PlannerOnTop: return BarMenus.ListOnTopEntries(editor);
                case BarSlot.PlannerArchive: return BarMenus.ListArchiveEntries(editor);
                case BarSlot.PlannerColour: return BarMenus.ListColourEntries(editor);
                default: return base.Menu(slot);
            }
        }
    }
}
