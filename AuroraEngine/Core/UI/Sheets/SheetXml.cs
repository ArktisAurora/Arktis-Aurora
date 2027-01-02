using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Document;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Sheets
{
    // <Sheet Name Fixed><Page Name Rows Columns FrozenRows FrozenColumns><Column At Width/><Row At Height/><Format At Bold Fill Number/>
    // <Filter At Hidden><Keep Column Test Value Other><Shown>text</Shown></Keep></Filter><Print Size Landscape Area Scale/><Layer Name Visible><Cell At>text</Cell></Layer></Page></Sheet>
    public static class SheetXml
    {
        public static SheetDocument Load(string path, PasswordKey? key = null)
        {
            SheetDocument document = Parse(EncryptedFile.LoadXml(path, LoadOptions.PreserveWhitespace, ref key).Root ?? throw new Exception($"Sheet '{path}' is empty."));
            document.encryption = key;
            return document;
        }

        public static void Save(SheetDocument document, string path)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            VaultFiles.SaveXml(new XDocument(new XDeclaration("1.0", "utf-8", null), ToXml(document)), path, document.encryption, null);
        }

        #region ---- read ----
        public static SheetDocument Parse(XElement root)
        {
            SheetDocument document = new SheetDocument
            {
                name = (string?)root.Attribute("Name"),
                fixedSize = (string?)root.Attribute("Fixed") == "true"
            };

            foreach (XElement element in root.Elements())
            {
                if (element.Name.LocalName == "Page") document.pages.Add(ReadPage(element, document.fixedSize));
                else document.extra.Add(new XElement(element));
            }

            if (document.pages.Count == 0) document.pages.Add(SheetPage.Blank("Sheet 1"));
            return document;
        }

        private static SheetPage ReadPage(XElement element, bool fixedSize)
        {
            SheetPage page = new SheetPage { name = (string?)element.Attribute("Name") ?? "" };
            if (fixedSize)
            {
                page.rows = Count(element, "Rows") ?? SheetPage.defaultSize;
                page.columns = Count(element, "Columns") ?? SheetPage.defaultSize;
            }
            page.frozenRows = Count(element, "FrozenRows") ?? 0;
            page.frozenColumns = Count(element, "FrozenColumns") ?? 0;

            foreach (XElement child in element.Elements())
            {
                switch (child.Name.LocalName)
                {
                    case "Column":
                        if (SheetDocument.TryParseAddress((string?)child.Attribute("At") ?? "", out _, out int column)
                            && column >= 0 && Number(child, "Width") is float width)
                            page.columnWidths[column] = width;
                        else page.extra.Add(new XElement(child));
                        break;
                    case "Row":
                        if (SheetDocument.TryParseAddress((string?)child.Attribute("At") ?? "", out int row, out _)
                            && row >= 0 && Number(child, "Height") is float height)
                            page.rowHeights[row] = height;
                        else page.extra.Add(new XElement(child));
                        break;
                    case "Format":
                        if (SheetDocument.TryParseAddress((string?)child.Attribute("At") ?? "", out int formatRow, out int formatColumn)
                            && formatRow >= 0 && formatColumn >= 0)
                            page.SetFormat(formatRow, formatColumn, new SheetFormat(
                                (string?)child.Attribute("Bold") == "true",
                                Fill(child),
                                (string?)child.Attribute("Number"),
                                (string?)child.Attribute("Findable") == "true",
                                (string?)child.Attribute("Font"),
                                Count(child, "Size") ?? 0,
                                new SheetBorders(Line(child, "BorderTop"), Line(child, "BorderRight"), Line(child, "BorderBottom"), Line(child, "BorderLeft"))));
                        else page.extra.Add(new XElement(child));
                        break;
                    case "Merge":
                        if (TryRange((string?)child.Attribute("At") ?? "", out SheetRange merge) && !IsOverlapping(page, in merge)) page.merges.Add(merge);
                        else page.extra.Add(new XElement(child));
                        break;
                    case "Filter":
                        if (page.filter == null && ReadFilter(child) is SheetFilter filter) page.filter = filter;
                        else page.extra.Add(new XElement(child));
                        break;
                    case "Print":
                        if (page.print == null && ReadPrint(child) is SheetPrint print) page.print = print;
                        else page.extra.Add(new XElement(child));
                        break;
                    case "Layer":
                        page.layers.Add(ReadLayer(child));
                        break;
                    default:
                        page.extra.Add(new XElement(child));
                        break;
                }
            }

            if (page.layers.Count == 0) page.layers.Add(new SheetLayer { name = "Layer 1" });
            (int rows, int columns) used = page.Used();
            page.Extend(used.rows, used.columns);
            return page;
        }

        private static SheetLayer ReadLayer(XElement element)
        {
            SheetLayer layer = new SheetLayer
            {
                name = (string?)element.Attribute("Name") ?? "",
                visible = (string?)element.Attribute("Visible") != "false"
            };

            foreach (XElement child in element.Elements())
            {
                if (child.Name.LocalName == "Cell"
                    && SheetDocument.TryParseAddress((string?)child.Attribute("At") ?? "", out int row, out int column)
                    && row >= 0 && column >= 0)
                    layer.Set(row, column, child.Value);
                else layer.extra.Add(new XElement(child));
            }

            return layer;
        }

        // Null when any of it does not read, so it is kept as it came.
        private static SheetFilter? ReadFilter(XElement element)
        {
            if (!TryRange((string?)element.Attribute("At") ?? "", out SheetRange range) || range.top == range.bottom) return null;

            SheetCondition?[] conditions = new SheetCondition?[range.right - range.left + 1];
            foreach (XElement child in element.Elements())
            {
                if (child.Name.LocalName != "Keep"
                    || !SheetDocument.TryParseAddress((string?)child.Attribute("Column") ?? "", out _, out int column)
                    || column < range.left || column > range.right
                    || !Enum.TryParse((string?)child.Attribute("Test") ?? nameof(SheetTest.None), out SheetTest test)) return null;

                List<string> shown = new List<string>();
                foreach (XElement value in child.Elements("Shown")) shown.Add(value.Value);
                conditions[column - range.left] = new SheetCondition(test, (string?)child.Attribute("Value") ?? "",
                    (string?)child.Attribute("Other") ?? "", shown.Count > 0 ? shown.ToArray() : null);
            }

            return TryRows((string?)element.Attribute("Hidden") ?? "", in range, out List<SheetRows> hidden)
                ? new SheetFilter(range, conditions, new SheetHiddenRows(hidden))
                : null;
        }

        // Null when any of it does not read, so it is kept as it came.
        private static SheetPrint? ReadPrint(XElement element)
        {
            SheetPrint print = new SheetPrint
            {
                scale = Count(element, "Scale") ?? 100,
                pagesWide = Count(element, "PagesWide") ?? 0,
                pagesTall = Count(element, "PagesTall") ?? 0,
                hasGridLines = (string?)element.Attribute("GridLines") == "true"
            };
            if (print.scale < SheetPrint.leastScale || print.scale > SheetPrint.mostScale) return null;

            PageLayout paper = print.paper;
            if ((string?)element.Attribute("Size") is string size)
            {
                if (!Enum.TryParse(size, out PageSize named) || !Enum.IsDefined(named)) return null;
                paper.size = named;
            }
            paper.landscape = (string?)element.Attribute("Landscape") == "true";
            paper.width = Number(element, "Width") ?? paper.width;
            paper.height = Number(element, "Height") ?? paper.height;
            paper.marginTop = Margin(element, "MarginTop") ?? paper.marginTop;
            paper.marginBottom = Margin(element, "MarginBottom") ?? paper.marginBottom;
            paper.marginLeft = Margin(element, "MarginLeft") ?? paper.marginLeft;
            paper.marginRight = Margin(element, "MarginRight") ?? paper.marginRight;
            if (!paper.HasTextRoom()) return null;

            if ((string?)element.Attribute("Area") is string area)
            {
                if (!TryCells(area, out SheetRange range) || range.top < 0 || range.left < 0) return null;
                print.area = range;
            }
            if ((string?)element.Attribute("RepeatRows") is string rows)
            {
                if (!TryCells(rows, out SheetRange range) || range.top < 0 || range.right >= 0) return null;
                print.repeatRows = new SheetRows(range.top, range.bottom);
            }
            if ((string?)element.Attribute("RepeatColumns") is string columns)
            {
                if (!TryCells(columns, out SheetRange range) || range.left < 0 || range.bottom >= 0) return null;
                print.repeatColumns = new SheetRows(range.left, range.right);
            }
            return print;
        }

        // A margin may be 0.
        private static float? Margin(XElement element, string attribute) =>
            float.TryParse((string?)element.Attribute(attribute), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && value >= 0f
                ? value
                : null;

        // "4:9 12" as runs of rows under a range's first, from the top down.
        private static bool TryRows(string text, in SheetRange range, out List<SheetRows> runs)
        {
            string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            runs = new List<SheetRows>(parts.Length);
            int above = range.top;
            foreach (string part in parts)
            {
                int colon = part.IndexOf(':');
                string start = colon < 0 ? part : part[..colon];
                string end = colon < 0 ? part : part[(colon + 1)..];
                if (!int.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out int first)
                    || !int.TryParse(end, NumberStyles.None, CultureInfo.InvariantCulture, out int last)
                    || --first <= above || --last < first || last > range.bottom) return false;
                SheetHiddenRows.Append(runs, first, last);
                above = last;
            }
            return true;
        }

        private static float? Number(XElement element, string attribute) =>
            float.TryParse((string?)element.Attribute(attribute), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && value > 0f
                ? value
                : null;

        private static int? Count(XElement element, string attribute) =>
            int.TryParse((string?)element.Attribute(attribute), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
                ? value
                : null;

        private static SheetLine Line(XElement element, string attribute) => (string?)element.Attribute(attribute) switch
        {
            "Thin" => SheetLine.Thin,
            "Thick" => SheetLine.Thick,
            _ => SheetLine.None
        };

        // "A1:B3" from its top left to its bottom right; a single cell is no range.
        private static bool TryRange(string text, out SheetRange range) =>
            TryCells(text, out range) && range.top >= 0 && range.left >= 0 && !range.IsCell;

        // Two addresses of cells, rows or columns, the second not before the first; what neither names is -1.
        private static bool TryCells(string text, out SheetRange range)
        {
            range = default;
            int colon = text.IndexOf(':');
            if (colon < 0 || !SheetDocument.TryParseAddress(text[..colon], out int top, out int left)
                || !SheetDocument.TryParseAddress(text[(colon + 1)..], out int bottom, out int right)) return false;
            range = new SheetRange(top, left, bottom, right);
            return bottom >= top && right >= left && top >= 0 == bottom >= 0 && left >= 0 == right >= 0;
        }

        private static bool IsOverlapping(SheetPage page, in SheetRange range)
        {
            foreach (SheetRange merge in page.merges)
                if (merge.DoesIntersect(in range)) return true;
            return false;
        }

        // A fill as #RRGGBB or RRGGBB; anything else is dropped.
        private static string? Fill(XElement element)
        {
            string? fill = (string?)element.Attribute("Fill");
            if (fill == null) return null;
            string digits = fill.StartsWith('#') ? fill[1..] : fill;
            return digits.Length == 6 && digits.All(char.IsAsciiHexDigit) ? fill : null;
        }
        #endregion

        #region ---- write ----
        // Cells in row-major order.
        public static XElement ToXml(SheetDocument document)
        {
            XElement root = new XElement("Sheet");
            if (document.name != null) root.SetAttributeValue("Name", document.name);
            if (document.fixedSize) root.SetAttributeValue("Fixed", "true");

            foreach (SheetPage page in document.pages)
            {
                XElement pageElement = new XElement("Page", new XAttribute("Name", page.name));
                if (document.fixedSize)
                {
                    pageElement.SetAttributeValue("Rows", page.rows.ToString(CultureInfo.InvariantCulture));
                    pageElement.SetAttributeValue("Columns", page.columns.ToString(CultureInfo.InvariantCulture));
                }

                if (page.frozenRows > 0) pageElement.SetAttributeValue("FrozenRows", page.frozenRows.ToString(CultureInfo.InvariantCulture));
                if (page.frozenColumns > 0) pageElement.SetAttributeValue("FrozenColumns", page.frozenColumns.ToString(CultureInfo.InvariantCulture));

                foreach (KeyValuePair<int, float> column in page.columnWidths.OrderBy(c => c.Key))
                    pageElement.Add(new XElement("Column",
                        new XAttribute("At", SheetDocument.ColumnName(column.Key)),
                        new XAttribute("Width", column.Value.ToString(CultureInfo.InvariantCulture))));

                foreach (KeyValuePair<int, float> row in page.rowHeights.OrderBy(r => r.Key))
                    pageElement.Add(new XElement("Row",
                        new XAttribute("At", (row.Key + 1).ToString(CultureInfo.InvariantCulture)),
                        new XAttribute("Height", row.Value.ToString(CultureInfo.InvariantCulture))));

                foreach (KeyValuePair<long, SheetFormat> format in page.formats.OrderBy(f => f.Key))
                {
                    XElement formatElement = new XElement("Format",
                        new XAttribute("At", SheetDocument.Address(SheetDocument.RowOf(format.Key), SheetDocument.ColumnOf(format.Key))));
                    if (format.Value.bold) formatElement.SetAttributeValue("Bold", "true");
                    formatElement.SetAttributeValue("Fill", format.Value.fill);
                    formatElement.SetAttributeValue("Number", format.Value.number);
                    if (format.Value.isFindable) formatElement.SetAttributeValue("Findable", "true");
                    formatElement.SetAttributeValue("Font", format.Value.font);
                    if (format.Value.size > 0) formatElement.SetAttributeValue("Size", format.Value.size.ToString(CultureInfo.InvariantCulture));
                    SheetBorders borders = format.Value.borders;
                    if (borders.top != SheetLine.None) formatElement.SetAttributeValue("BorderTop", borders.top.ToString());
                    if (borders.right != SheetLine.None) formatElement.SetAttributeValue("BorderRight", borders.right.ToString());
                    if (borders.bottom != SheetLine.None) formatElement.SetAttributeValue("BorderBottom", borders.bottom.ToString());
                    if (borders.left != SheetLine.None) formatElement.SetAttributeValue("BorderLeft", borders.left.ToString());
                    pageElement.Add(formatElement);
                }

                foreach (SheetRange merge in page.merges)
                    pageElement.Add(new XElement("Merge", new XAttribute("At", AddressOf(in merge))));

                if (page.filter != null) pageElement.Add(WriteFilter(page.filter));
                if (page.print != null) pageElement.Add(WritePrint(page.print));

                foreach (SheetLayer layer in page.layers)
                {
                    XElement layerElement = new XElement("Layer", new XAttribute("Name", layer.name));
                    if (!layer.visible) layerElement.SetAttributeValue("Visible", "false");

                    foreach (KeyValuePair<long, SheetCell> cell in layer.cells.OrderBy(c => c.Key))
                        layerElement.Add(new XElement("Cell",
                            new XAttribute("At", SheetDocument.Address(SheetDocument.RowOf(cell.Key), SheetDocument.ColumnOf(cell.Key))),
                            cell.Value.raw));

                    layerElement.Add(layer.extra.Select(e => new XElement(e)));
                    pageElement.Add(layerElement);
                }

                pageElement.Add(page.extra.Select(e => new XElement(e)));
                root.Add(pageElement);
            }

            root.Add(document.extra.Select(e => new XElement(e)));
            return root;
        }

        private static string AddressOf(in SheetRange range) =>
            SheetDocument.Address(range.top, range.left) + ":" + SheetDocument.Address(range.bottom, range.right);

        internal static XElement WritePrint(SheetPrint print)
        {
            static string Text(float mm) => mm.ToString(CultureInfo.InvariantCulture);

            PageLayout paper = print.paper;
            XElement element = new XElement("Print", new XAttribute("Size", paper.size.ToString()));
            if (paper.size == PageSize.Custom)
            {
                element.SetAttributeValue("Width", Text(paper.width));
                element.SetAttributeValue("Height", Text(paper.height));
            }
            if (paper.landscape) element.SetAttributeValue("Landscape", "true");
            element.SetAttributeValue("MarginTop", Text(paper.marginTop));
            element.SetAttributeValue("MarginBottom", Text(paper.marginBottom));
            element.SetAttributeValue("MarginLeft", Text(paper.marginLeft));
            element.SetAttributeValue("MarginRight", Text(paper.marginRight));
            if (print.area is SheetRange area) element.SetAttributeValue("Area", AddressOf(in area));
            if (print.repeatRows is SheetRows rows) element.SetAttributeValue("RepeatRows", $"{rows.first + 1}:{rows.last + 1}");
            if (print.repeatColumns is SheetRows columns)
                element.SetAttributeValue("RepeatColumns", SheetDocument.ColumnName(columns.first) + ":" + SheetDocument.ColumnName(columns.last));
            if (print.scale != 100) element.SetAttributeValue("Scale", print.scale);
            if (print.pagesWide > 0) element.SetAttributeValue("PagesWide", print.pagesWide);
            if (print.pagesTall > 0) element.SetAttributeValue("PagesTall", print.pagesTall);
            if (print.hasGridLines) element.SetAttributeValue("GridLines", "true");
            return element;
        }

        private static XElement WriteFilter(SheetFilter filter)
        {
            XElement element = new XElement("Filter", new XAttribute("At", AddressOf(in filter.range)));
            SheetRows[] runs = filter.hidden.runs;
            if (runs.Length > 0)
            {
                StringBuilder hidden = new StringBuilder();
                for (int i = 0; i < runs.Length; i++)
                {
                    if (i > 0) hidden.Append(' ');
                    hidden.Append(runs[i].first + 1);
                    if (runs[i].last > runs[i].first) hidden.Append(':').Append(runs[i].last + 1);
                }
                element.SetAttributeValue("Hidden", hidden.ToString());
            }

            for (int i = 0; i < filter.conditions.Length; i++)
            {
                if (filter.conditions[i] is not SheetCondition condition) continue;

                XElement keep = new XElement("Keep", new XAttribute("Column", SheetDocument.ColumnName(filter.range.left + i)));
                if (condition.test != SheetTest.None) keep.SetAttributeValue("Test", condition.test.ToString());
                if (condition.value.Length > 0) keep.SetAttributeValue("Value", condition.value);
                if (condition.other.Length > 0) keep.SetAttributeValue("Other", condition.other);
                if (condition.shown != null)
                    foreach (string shown in condition.shown) keep.Add(new XElement("Shown", shown));
                element.Add(keep);
            }
            return element;
        }
        #endregion
    }
}
