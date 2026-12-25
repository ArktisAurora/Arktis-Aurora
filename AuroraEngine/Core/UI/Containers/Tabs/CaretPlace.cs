using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Sheets;

namespace ArctisAurora.Core.UI.Containers.Tabs
{
    public enum CaretPlaceKind : byte
    {
        None,
        Line,
        Paragraph,
        LastParagraph,
        Heading,
        Table,
        Cell,
        Insert
    }

    // Where the caret is in an editor's file.
    public readonly struct CaretPlace : IEquatable<CaretPlace>
    {
        public readonly CaretPlaceKind kind;

        // a line's or paragraph's number, from 1; a cell's row and column, from 0
        public readonly int row;
        public readonly int column;

        // the heading the caret is on or under, the sheet's page or the float's kind; empty for none or a footnote
        public readonly string name;

        private CaretPlace(CaretPlaceKind kind, int row, int column, string name)
        {
            this.kind = kind;
            this.row = row;
            this.column = column;
            this.name = name;
        }

        public static CaretPlace Line(int number) => new CaretPlace(CaretPlaceKind.Line, number, 0, string.Empty);

        public static CaretPlace Paragraph(int number, bool isLast, string heading) =>
            new CaretPlace(isLast ? CaretPlaceKind.LastParagraph : CaretPlaceKind.Paragraph, number, 0, heading);

        public static CaretPlace Heading(string heading) => new CaretPlace(CaretPlaceKind.Heading, 0, 0, heading);

        public static CaretPlace Table(string heading) => new CaretPlace(CaretPlaceKind.Table, 0, 0, heading);

        public static CaretPlace Cell(int row, int column, string page) => new CaretPlace(CaretPlaceKind.Cell, row, column, page);

        public static CaretPlace Insert(PageInsert insert) => new CaretPlace(CaretPlaceKind.Insert, 0, 0, insert.floatKind ?? string.Empty);

        public bool Equals(CaretPlace other) =>
            kind == other.kind && row == other.row && column == other.column && string.Equals(name, other.name);

        public override bool Equals(object? other) => other is CaretPlace place && Equals(place);

        public override int GetHashCode() => HashCode.Combine(kind, row, column, name);

        // As the status bar words it; empty for no caret.
        public override string ToString() => kind switch
        {
            CaretPlaceKind.Line => $"Line {row}",
            CaretPlaceKind.Paragraph => Under($"Paragraph {row}", " of "),
            CaretPlaceKind.LastParagraph => Under("Last paragraph", " of "),
            CaretPlaceKind.Heading => name.Length > 0 ? name : "Heading",
            CaretPlaceKind.Table => Under("Table", " in "),
            CaretPlaceKind.Cell => $"{SheetDocument.Address(row, column)} on {name}",
            CaretPlaceKind.Insert => name.Length > 0 ? char.ToUpperInvariant(name[0]) + name[1..] : "Footnote",
            _ => string.Empty
        };

        private string Under(string what, string joint) => name.Length > 0 ? what + joint + name : what;
    }
}
