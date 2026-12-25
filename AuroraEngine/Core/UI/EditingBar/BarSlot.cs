using ArctisAurora.Core.Registry;

namespace ArctisAurora.Core.UI.EditingBar
{
    // Every tool of the editing bar, by category.
    [A_XSDType("BarTool", "UI")]
    public enum BarSlot
    {
        // always in view
        Undo, Redo, Cut, Copy, Paste, CopyFormatting,

        // Format
        Style, Font, TextSize, Bold, Italic, Underline, Strikethrough, MoreText, TextColour, Highlight, ClearFormatting,
        AlignLeft, AlignCentre, AlignRight, Justify, Bullets, Numbers, Checklist, LessIndent, MoreIndent, LineSpacing, Paragraph,
        NumberFormat, FewerDecimals, MoreDecimals,

        // Insert
        Table, Picture, Shape, TextBox, Chart, Diagram, File, Formula, Symbol, Link, Reference, Footnote, Cite, Contents,
        Caption, Break, Block, Field, Embed, Form, Macro,

        // Table
        RowAbove, RowBelow, ColumnLeft, ColumnRight, DeleteCells, Cells, ClearCells, MergeCells, TableSize, HideCells, GroupCells,
        Freeze, Borders, TableStyle, VerticalAlign, TextDirection, WrapText, CellMargins, TablePlace, ConvertTable,

        // Object
        ObjectSize, Crop, Rotate, ObjectWrap, ObjectPlace, Order, LineUp, GroupObjects, Outline, Effects, Adjust, ObjectStyle,
        ChangeObject, ShapeText, ChartData, ChartParts, DiagramParts, Description,

        // Page
        Paged, Pageless, View, Paper, Portrait, Landscape, Margins, Columns, Header, PageNumbers, Section, Look, LineNumbers,
        Hyphens, PrintArea, RepeatRows, Fit, Print, SheetPage, Layer,

        // Data
        Sum, Function, Names, FillCells, Trace, Recalculate, Sort, Filter, Rules, ColourByValue, CleanUp, Subtotals, PivotTable,
        WhatIf, Csv, OtherFiles, FindByResult,

        // Review
        Spelling, Language, Swaps, WordCount, Accessibility, Comment, Reply, Resolve, CommentBefore, CommentAfter, ShowComments,
        Pen, ChangeBefore, ChangeAfter, Accept, Reject, ShowChanges, Protect, Sign,

        // LaTeX
        Build, BuildOnSave, Engine, Problems, Packages, CommentOut, SyncPreview, PreviewZoom,

        // Planner
        PlannerView, PlannerNew, PlannerShow, PlannerDepth, PlannerOnTop, PlannerArchive, PlannerColour, PlannerZoom, PlannerSpan,
        PlannerStep
    }

    // How many functions the focused editor gives a slot.
    internal enum SlotUse
    {
        None, One, Many
    }

    // What a slot shows for the focused editor and its selection.
    internal readonly struct SlotState : IEquatable<SlotState>
    {
        public readonly SlotUse use;
        public readonly bool isOn;

        // the value shown in place of the slot's own caption, empty where the selection has several; null keeps the caption
        public readonly string? text;

        // the colour a press gives; null for a slot that gives none
        public readonly string? colourHex;

        // whether the file's format drops what the slot makes
        public readonly bool isLost;

        public SlotState(SlotUse use, bool isOn = false, string? text = null, string? colourHex = null, bool isLost = false)
        {
            this.use = use;
            this.isOn = isOn;
            this.text = text;
            this.colourHex = colourHex;
            this.isLost = isLost;
        }

        internal SlotState AsLost() => new SlotState(use, isOn, text, colourHex, true);

        public bool Equals(SlotState other) =>
            use == other.use && isOn == other.isOn && text == other.text && colourHex == other.colourHex && isLost == other.isLost;

        public override bool Equals(object? other) => other is SlotState state && Equals(state);

        public override int GetHashCode() => HashCode.Combine(use, isOn, text, colourHex, isLost);
    }
}
