using ArctisAurora.Core.Filing;
using System.Globalization;
using System.Text;
using System.Xml;

namespace ArctisAurora.Core.UI.Sheets
{
    // Reads an Excel workbook into a sheet; nothing is written back to it.
    public static class SheetXlsx
    {
        public const string extension = ".xlsx";

        // days between Excel's two day zeros, 1900 and 1904
        private const int Days1904 = 1462;

        // Excel's sizes: a character of column width, and a point of row height, in pixels
        private const double CharacterWidth = 7d;
        internal const double PointHeight = 96d / 72d;

        private const int PastUsed = 25;

        // Excel's own limits for a column and a row, in pixels, and the merges taken from a page
        private const double MostWidth = 255d * CharacterWidth;
        private const double MostHeight = 409d * PointHeight;
        private const int MostMerges = 65536;

        // how far a result may be from the stored one, in parts of it, or from a stored 0
        private const double Tolerance = 1e-10;

        // the compound file holding a workbook with a password
        private static ReadOnlySpan<byte> CompoundFile => new byte[] { 0xD0, 0xCF, 0x11, 0xE0 };

        private static readonly XmlReaderSettings settings = new XmlReaderSettings { IgnoreComments = true, IgnoreProcessingInstructions = true };

        private readonly record struct Related(string id, string type, string target);

        private readonly record struct Band(int first, int last, float size);

        private readonly record struct Shared(string raw, int row, int column);

        // What the pages are read with.
        private sealed class Workbook
        {
            public string[] strings = Array.Empty<string>();
            public SheetXlsxStyles styles = new SheetXlsxStyles();
            public bool is1904;
            public readonly Dictionary<string, string> renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public int valuesKept;

            // formulas whose cells hold the stored value until it is compared with theirs
            public readonly List<Unchecked> formulas = new List<Unchecked>(256);
        }

        private readonly record struct Unchecked(SheetPage page, int row, int column, string raw);

        public static bool IsXlsx(string path) => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

        // valuesKept counts the formulas that came as the value Excel stored for them.
        public static SheetDocument Load(string path, out int valuesKept) =>
            Parse(VaultFiles.ReadBytes(path), Path.GetFileNameWithoutExtension(path), out valuesKept);

        // Throws InvalidDataException, saying why, for a file that cannot be read.
        public static SheetDocument Parse(byte[] bytes, string name, out int valuesKept)
        {
            if (bytes.AsSpan().StartsWith(CompoundFile)) throw new InvalidDataException("It is protected by a password or in an older Excel format.");

            try
            {
                return Read(new ZipReader(bytes), name, out valuesKept);
            }
            catch (Exception e) when (e is XmlException or FormatException or OverflowException)
            {
                throw new InvalidDataException("The file is damaged.", e);
            }
        }

        #region ---- workbook ----
        private static SheetDocument Read(ZipReader zip, string name, out int valuesKept)
        {
            string? main = PartOf(Relations(zip, ""), "/officeDocument");
            if (main == null || !zip.Has(main)) throw new InvalidDataException("It is not an Excel workbook.");

            Workbook book = new Workbook();
            List<Related> parts = Relations(zip, main);
            if (PartOf(parts, "/sharedStrings") is string strings) book.strings = ReadStrings(zip, strings);
            if (PartOf(parts, "/styles") is string styles) book.styles = SheetXlsxStyles.Read(zip, styles, PartOf(parts, "/theme"));

            SheetDocument document = new SheetDocument { name = name };
            List<string> sources = ReadPages(zip, main, parts, document, book);
            for (int i = 0; i < sources.Count; i++) ReadPage(zip, sources[i], document.pages[i], book);

            if (document.pages.Count == 0) throw new InvalidDataException("It has no sheets.");
            PutFormulas(document, book);
            valuesKept = book.valuesKept;
            return document;
        }

        // Puts in each formula that gives the value Excel stored for it, worked out from the values stored for the cells it reads.
        private static void PutFormulas(SheetDocument document, Workbook book)
        {
            List<Unchecked> formulas = book.formulas;
            bool[] isSame = new bool[formulas.Count];
            SheetBook.Visit(document);
            try
            {
                for (int i = 0; i < isSame.Length; i++)
                {
                    Unchecked cell = formulas[i];
                    isSame[i] = AreSame(SheetFormula.Parse(cell.raw).Evaluate(SheetBook.calc, cell.page), SheetBook.calc.Value(cell.page, cell.row, cell.column));
                }
            }
            finally
            {
                SheetBook.Leave(document);
            }

            for (int i = 0; i < isSame.Length; i++)
                if (isSame[i]) formulas[i].page.layers[0].Set(formulas[i].row, formulas[i].column, formulas[i].raw);
                else book.valuesKept++;
        }

        private static bool AreSame(SheetValue result, SheetValue stored)
        {
            if (result.kind != SheetValueKind.Number || stored.kind != SheetValueKind.Number)
                return result.kind != SheetValueKind.Number && stored.kind != SheetValueKind.Number && (result.Display() ?? "") == (stored.Display() ?? "");

            double most = Math.Max(Math.Abs(result.number), Math.Abs(stored.number));
            return Math.Abs(result.number - stored.number) <= Tolerance * (stored.number == 0d ? 1d : most);
        }

        // Adds a blank page per worksheet; the parts they are read from.
        private static List<string> ReadPages(ZipReader zip, string main, List<Related> parts, SheetDocument document, Workbook book)
        {
            Dictionary<string, string> worksheets = new Dictionary<string, string>(parts.Count);
            foreach (Related part in parts)
                if (part.type.EndsWith("/worksheet", StringComparison.Ordinal) && zip.Has(part.target)) worksheets[part.id] = part.target;

            List<string> sources = new List<string>(worksheets.Count);
            using XmlReader xml = Open(zip, main);
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (xml.LocalName == "workbookPr") book.is1904 = IsOn(xml.GetAttribute("date1904"));
                if (xml.LocalName != "sheet" || RelationId(xml) is not string id || !worksheets.Remove(id, out string? target)) continue;

                string name = xml.GetAttribute("name") ?? "";
                string free = FreeName(document, name);
                if (free != name) book.renamed[name] = free;
                document.pages.Add(SheetPage.Blank(free));
                sources.Add(target);
            }
            return sources;
        }

        // A name a page can have: no "!", and no other page's.
        private static string FreeName(SheetDocument document, string name)
        {
            name = name.Replace('!', '_');
            if (name.Length == 0) name = "Sheet";
            string free = name;
            for (int n = 2; document.pages.Exists(page => page.name.Equals(free, StringComparison.OrdinalIgnoreCase)); n++)
                free = name + " " + n.ToString(CultureInfo.InvariantCulture);
            return free;
        }

        private static string[] ReadStrings(ZipReader zip, string part)
        {
            List<string> strings = new List<string>(256);
            using XmlReader xml = Open(zip, part);
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "si") strings.Add(ReadText(xml));
            return strings.ToArray();
        }

        // The text of a string's runs, without its reading aids; the reader ends on the string's last tag.
        private static string ReadText(XmlReader xml)
        {
            if (xml.IsEmptyElement) return "";

            string text = "";
            StringBuilder? joined = null;
            int depth = xml.Depth;
            while (xml.Read() && xml.Depth > depth)
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (xml.LocalName == "rPh") SkipInside(xml);
                else if (xml.LocalName == "t") Join(ref text, ref joined, Unescaped(Content(xml)));
            }
            return joined?.ToString() ?? text;
        }
        #endregion

        #region ---- pages ----
        private static void ReadPage(ZipReader zip, string part, SheetPage page, Workbook book)
        {
            List<Band> columns = new List<Band>(16);
            Dictionary<int, Shared> shared = new Dictionary<int, Shared>();
            int row = -1;
            int column = -1;

            using XmlReader xml = Open(zip, part);
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                switch (xml.LocalName)
                {
                    case "pane":
                        ReadPane(xml, page);
                        break;
                    case "col":
                        if (ReadBand(xml) is Band band) columns.Add(band);
                        break;
                    case "row":
                        row = xml.GetAttribute("r") is string number ? Whole(number) - 1 : row + 1;
                        column = -1;
                        if (row < 0 || row >= SheetFormula.maxRows) throw new InvalidDataException("The file is damaged.");
                        ReadRowHeight(xml, page, row);
                        break;
                    case "c":
                        if (xml.GetAttribute("r") is not string at) column++;
                        else if (!SheetDocument.TryParseAddress(at, out row, out column) || row < 0 || column < 0) throw new InvalidDataException("The file is damaged.");
                        if (row < 0 || row >= SheetFormula.maxRows || column >= SheetFormula.maxColumns) throw new InvalidDataException("The file is damaged.");
                        ReadCell(xml, page, row, column, book, shared);
                        break;
                    case "mergeCell":
                        ReadMerge(xml, page);
                        break;
                }
            }
            SetColumnWidths(page, columns);
        }

        private static void ReadPane(XmlReader xml, SheetPage page)
        {
            if (xml.GetAttribute("state") is not ("frozen" or "frozenSplit")) return;

            page.frozenColumns = Math.Clamp((int)Number(xml.GetAttribute("xSplit")), 0, SheetFormula.maxColumns - 1);
            page.frozenRows = Math.Clamp((int)Number(xml.GetAttribute("ySplit")), 0, SheetFormula.maxRows - 1);
        }

        private static Band? ReadBand(XmlReader xml)
        {
            double width = Number(xml.GetAttribute("width"));
            int first = Whole(xml.GetAttribute("min")) - 1;
            int last = Math.Min(Whole(xml.GetAttribute("max")), SheetFormula.maxColumns) - 1;
            return width > 0d && first >= 0 && last >= first ? new Band(first, last, (float)Math.Round(Math.Min(width * CharacterWidth, MostWidth))) : null;
        }

        // A band of columns reaching far past the cells is cut short after them.
        private static void SetColumnWidths(SheetPage page, List<Band> columns)
        {
            int most = page.Used().columns + PastUsed;
            foreach (Band band in columns)
                for (int c = band.first; c <= band.last && c < most; c++)
                    page.columnWidths[c] = band.size;
        }

        // A height set by hand, or one a row grew to past the default.
        private static void ReadRowHeight(XmlReader xml, SheetPage page, int row)
        {
            float height = (float)Math.Round(Math.Min(Number(xml.GetAttribute("ht")) * PointHeight, MostHeight));
            if (height > 0f && (IsOn(xml.GetAttribute("customHeight")) || height > SheetPage.defaultRowHeight)) page.rowHeights[row] = height;
        }

        private static void ReadMerge(XmlReader xml, SheetPage page)
        {
            string at = xml.GetAttribute("ref") ?? "";
            int colon = at.IndexOf(':');
            if (colon < 0 || !SheetDocument.TryParseAddress(at[..colon], out int top, out int left)
                || !SheetDocument.TryParseAddress(at[(colon + 1)..], out int bottom, out int right)
                || top < 0 || left < 0 || bottom < top || right < left) return;

            SheetRange merge = new SheetRange(top, left, bottom, right);
            if (merge.IsCell || page.merges.Count == MostMerges) return;
            for (int i = 0; i < page.merges.Count; i++)
                if (page.merges[i].DoesIntersect(in merge)) return;
            page.merges.Add(merge);
        }
        #endregion

        #region ---- cells ----
        private static void ReadCell(XmlReader xml, SheetPage page, int row, int column, Workbook book, Dictionary<int, Shared> shared)
        {
            SheetFormat format = book.styles.Format(Whole(xml.GetAttribute("s")));
            if (format != default) page.SetFormat(row, column, format);

            string type = xml.GetAttribute("t") ?? "n";
            if (xml.IsEmptyElement) return;

            string? formula = null;
            string? value = null;
            string? inline = null;
            bool isFormula = false;
            int depth = xml.Depth;
            while (xml.Read() && xml.Depth > depth)
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                switch (xml.LocalName)
                {
                    case "f":
                        isFormula = true;
                        formula = ReadFormula(xml, row, column, book, shared);
                        break;
                    case "v":
                        value = Content(xml);
                        break;
                    case "is":
                        inline = ReadText(xml);
                        break;
                    default:
                        SkipInside(xml);
                        break;
                }
            }

            bool isMoved = book.is1904 && SheetXlsxStyles.DoesShowDay(format.number);
            string stored = inline != null ? AsText(inline) : value == null ? "" : Stored(type, value, isMoved, book);
            bool hasNoValue = isFormula && formula != null && value == null;
            page.layers[0].Set(row, column, hasNoValue ? formula : stored);
            if (!isFormula || hasNoValue) return;

            if (formula != null && SheetFormula.CanCompute(formula)) book.formulas.Add(new Unchecked(page, row, column, formula));
            else book.valuesKept++;
        }

        // The formula as Thorium writes it; null for an array's or a data table's.
        private static string? ReadFormula(XmlReader xml, int row, int column, Workbook book, Dictionary<int, Shared> shared)
        {
            string type = xml.GetAttribute("t") ?? "normal";
            string? index = xml.GetAttribute("si");
            string text = Content(xml);
            if (type is "array" or "dataTable") return null;

            if (type == "shared" && text.Length == 0)
                return shared.TryGetValue(Whole(index), out Shared master) ? SheetFormula.MoveRelative(master.raw, row - master.row, column - master.column) : null;

            string raw = "=" + text;
            if (book.renamed.Count > 0) raw = SheetFormula.RenamePage(raw, (file, page) => file == null && book.renamed.TryGetValue(page, out string? to) ? to : null);
            if (type == "shared") shared[Whole(index)] = new Shared(raw, row, column);
            return raw;
        }

        // A stored value as it would be typed.
        private static string Stored(string type, string value, bool isMoved, Workbook book)
        {
            switch (type)
            {
                case "s":
                    int index = Whole(value);
                    return index >= 0 && index < book.strings.Length ? AsText(book.strings[index]) : "";
                case "str":
                    return AsText(Unescaped(value));
                case "b":
                case "e":
                    return value;
                case "d":
                    return Typed(DateTime.Parse(value, CultureInfo.InvariantCulture).ToOADate());
                default:
                    if (value.Length == 0) return "";
                    double number = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    return Typed(isMoved ? number + Days1904 : number);
            }
        }

        private static string Typed(double number) => number.ToString("G15", CultureInfo.InvariantCulture);

        // Text that would read as a number or a formula is written as a formula giving it.
        private static string AsText(string text) =>
            SheetFormula.IsFormula(text) || SheetValue.FromRaw(text).kind == SheetValueKind.Number ? "=\"" + text.Replace("\"", "\"\"") + "\"" : text;
        #endregion

        #region ---- parts ----
        // A part's relations, the package's own for none.
        private static List<Related> Relations(ZipReader zip, string part)
        {
            int slash = part.LastIndexOf('/') + 1;
            string folder = part[..slash];
            List<Related> related = new List<Related>(16);
            string source = folder + "_rels/" + part[slash..] + ".rels";
            if (!zip.Has(source)) return related;

            using XmlReader xml = Open(zip, source);
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "Relationship" && xml.GetAttribute("TargetMode") != "External")
                    related.Add(new Related(xml.GetAttribute("Id") ?? "", xml.GetAttribute("Type") ?? "", Resolved(folder, xml.GetAttribute("Target") ?? "")));
            return related;
        }

        // A target from the archive's root, "../" followed.
        private static string Resolved(string folder, string target)
        {
            if (target.StartsWith('/')) return target[1..];

            List<string> parts = new List<string>(8);
            foreach (string part in (folder + target).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                if (part != "..") parts.Add(part);
                else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            }
            return string.Join('/', parts);
        }

        private static string? PartOf(List<Related> related, string type)
        {
            foreach (Related part in related)
                if (part.type.EndsWith(type, StringComparison.Ordinal)) return part.target;
            return null;
        }

        internal static XmlReader Open(ZipReader zip, string part) =>
            zip.TryRead(part, out byte[] data) ? XmlReader.Create(new MemoryStream(data), settings) : throw new InvalidDataException("The file is damaged.");

        private static string? RelationId(XmlReader xml)
        {
            string? id = null;
            while (xml.MoveToNextAttribute())
                if (xml.LocalName == "id" && xml.NamespaceURI.EndsWith("/relationships", StringComparison.Ordinal)) id = xml.Value;
            xml.MoveToElement();
            return id;
        }

        // An element's text; the reader ends on its last tag.
        private static string Content(XmlReader xml)
        {
            if (xml.IsEmptyElement) return "";

            string text = "";
            StringBuilder? joined = null;
            int depth = xml.Depth;
            while (xml.Read() && xml.Depth > depth)
                if (xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                    Join(ref text, ref joined, xml.Value);
            return joined?.ToString() ?? text;
        }

        // Adds a piece of text; only a second one needs the builder.
        private static void Join(ref string text, ref StringBuilder? joined, string piece)
        {
            if (joined != null) joined.Append(piece);
            else if (text.Length == 0) text = piece;
            else joined = new StringBuilder(text).Append(piece);
        }

        private static void SkipInside(XmlReader xml)
        {
            if (xml.IsEmptyElement) return;
            int depth = xml.Depth;
            while (xml.Read() && xml.Depth > depth) { }
        }

        // "_x000D_" as the character it stands for, dropped when XML cannot hold it.
        private static string Unescaped(string text)
        {
            int at = text.IndexOf("_x", StringComparison.Ordinal);
            if (at < 0) return text;

            StringBuilder plain = new StringBuilder(text.Length);
            int from = 0;
            for (; at >= 0; at = text.IndexOf("_x", at, StringComparison.Ordinal))
            {
                if (at + 6 < text.Length && text[at + 6] == '_'
                    && ushort.TryParse(text.AsSpan(at + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code))
                {
                    plain.Append(text, from, at - from);
                    if (XmlConvert.IsXmlChar((char)code)) plain.Append((char)code);
                    at = from = at + 7;
                }
                else at += 2;
            }
            return plain.Append(text, from, text.Length - from).ToString();
        }

        internal static bool IsOn(string? value) => value is "1" or "true" or "on";

        internal static double Number(string? value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : 0d;

        internal static int Whole(string? value) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : 0;
        #endregion
    }
}
