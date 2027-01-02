using ArctisAurora.Core.Filing;
using ArctisAurora.Core.UI.Text;
using System.Globalization;
using System.Text;
using System.Xml;

namespace ArctisAurora.Core.UI.Sheets
{
    // The cell formats of an Excel workbook, by the index its cells name them with.
    public sealed class SheetXlsxStyles
    {
        private const int ThemeColors = 12;

        private readonly record struct Font(string name, double points, bool bold);

        // Excel's first 64 colours, by index; the first eight come twice
        private static readonly uint[] palette =
        {
            0x000000, 0xFFFFFF, 0xFF0000, 0x00FF00, 0x0000FF, 0xFFFF00, 0xFF00FF, 0x00FFFF,
            0x000000, 0xFFFFFF, 0xFF0000, 0x00FF00, 0x0000FF, 0xFFFF00, 0xFF00FF, 0x00FFFF,
            0x800000, 0x008000, 0x000080, 0x808000, 0x800080, 0x008080, 0xC0C0C0, 0x808080,
            0x9999FF, 0x993366, 0xFFFFCC, 0xCCFFFF, 0x660066, 0xFF8080, 0x0066CC, 0xCCCCFF,
            0x000080, 0xFF00FF, 0xFFFF00, 0x00FFFF, 0x800080, 0x800000, 0x008080, 0x0000FF,
            0x00CCFF, 0xCCFFFF, 0xCCFFCC, 0xFFFF99, 0x99CCFF, 0xFF99CC, 0xCC99FF, 0xFFCC99,
            0x3366FF, 0x33CCCC, 0x99CC00, 0xFFCC00, 0xFF9900, 0xFF6600, 0x666699, 0x969696,
            0x003366, 0x339966, 0x003300, 0x333300, 0x993300, 0x993366, 0x333399, 0x333333
        };

        private SheetFormat[] formats = Array.Empty<SheetFormat>();

        public SheetFormat Format(int index) => index >= 0 && index < formats.Length ? formats[index] : default;

        public static SheetXlsxStyles Read(ZipReader zip, string part, string? theme)
        {
            uint[] colors = theme != null && zip.Has(theme) ? ReadTheme(zip, theme) : new uint[ThemeColors];
            Dictionary<int, string> codes = new Dictionary<int, string>();
            List<Font> fonts = new List<Font>(16);
            List<string?> fills = new List<string?>(16);
            List<SheetBorders> borders = new List<SheetBorders>(16);
            List<SheetFormat> formats = new List<SheetFormat>(64);

            using XmlReader xml = SheetXlsx.Open(zip, part);
            string section = "";
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (xml.Depth == 1)
                {
                    section = xml.LocalName;
                    continue;
                }
                if (xml.Depth != 2) continue;

                switch (section)
                {
                    case "numFmts":
                        codes[SheetXlsx.Whole(xml.GetAttribute("numFmtId"))] = xml.GetAttribute("formatCode") ?? "";
                        break;
                    case "fonts":
                        fonts.Add(ReadFont(xml));
                        break;
                    case "fills":
                        fills.Add(ReadFill(xml, colors));
                        break;
                    case "borders":
                        borders.Add(ReadBorders(xml));
                        break;
                    case "cellXfs":
                        formats.Add(ReadFormat(xml, codes, fonts, fills, borders));
                        break;
                }
            }
            return new SheetXlsxStyles { formats = formats.ToArray() };
        }

        #region ---- formats ----
        private static SheetFormat ReadFormat(XmlReader xml, Dictionary<int, string> codes, List<Font> fonts, List<string?> fills, List<SheetBorders> borders)
        {
            int number = SheetXlsx.Whole(xml.GetAttribute("numFmtId"));
            int font = SheetXlsx.Whole(xml.GetAttribute("fontId"));
            int fill = SheetXlsx.Whole(xml.GetAttribute("fillId"));
            int border = SheetXlsx.Whole(xml.GetAttribute("borderId"));

            Font normal = fonts.Count > 0 ? fonts[0] : new Font("", 0d, false);
            Font used = font >= 0 && font < fonts.Count ? fonts[font] : normal;
            string? asset = used.name.Length == 0 || used.name == normal.name ? null : FontLibrary.AssetFor(used.name);
            int size = used.points == normal.points ? 0 : (int)Math.Round(used.points * SheetXlsx.PointHeight);

            return new SheetFormat(used.bold, fill >= 0 && fill < fills.Count ? fills[fill] : null,
                NumberFormat(codes.TryGetValue(number, out string? code) ? code : BuiltIn(number)), false, asset, size,
                border >= 0 && border < borders.Count ? borders[border] : default);
        }

        private static Font ReadFont(XmlReader xml)
        {
            string name = "";
            double points = 0d;
            bool bold = false;
            int depth = xml.Depth;
            if (!xml.IsEmptyElement)
                while (xml.Read() && xml.Depth > depth)
                {
                    if (xml.NodeType != XmlNodeType.Element) continue;
                    string? value = xml.GetAttribute("val");
                    if (xml.LocalName == "b") bold = value == null || SheetXlsx.IsOn(value);
                    else if (xml.LocalName == "sz") points = SheetXlsx.Number(value);
                    else if (xml.LocalName == "name") name = value ?? "";
                }
            return new Font(name, points, bold);
        }

        // A solid fill's colour; patterns are left out.
        private static string? ReadFill(XmlReader xml, uint[] theme)
        {
            string? fill = null;
            bool isSolid = false;
            int depth = xml.Depth;
            if (!xml.IsEmptyElement)
                while (xml.Read() && xml.Depth > depth)
                {
                    if (xml.NodeType != XmlNodeType.Element) continue;
                    if (xml.LocalName == "patternFill") isSolid = xml.GetAttribute("patternType") == "solid";
                    else if (xml.LocalName == "fgColor" && isSolid) fill = ReadColor(xml, theme);
                }
            return fill;
        }

        private static SheetBorders ReadBorders(XmlReader xml)
        {
            SheetBorders borders = default;
            int depth = xml.Depth;
            if (!xml.IsEmptyElement)
                while (xml.Read() && xml.Depth > depth)
                {
                    if (xml.NodeType != XmlNodeType.Element) continue;
                    SheetLine line = xml.GetAttribute("style") switch
                    {
                        null or "none" => SheetLine.None,
                        "medium" or "thick" or "double" or "mediumDashed" or "mediumDashDot" or "mediumDashDotDot" or "slantDashDot" => SheetLine.Thick,
                        _ => SheetLine.Thin
                    };
                    if (xml.LocalName == "top") borders = borders with { top = line };
                    else if (xml.LocalName is "right" or "end") borders = borders with { right = line };
                    else if (xml.LocalName == "bottom") borders = borders with { bottom = line };
                    else if (xml.LocalName is "left" or "start") borders = borders with { left = line };
                }
            return borders;
        }
        #endregion

        #region ---- colours ----
        // The theme's colours in the order cells count them: light and dark change places in the first two pairs.
        private static uint[] ReadTheme(ZipReader zip, string part)
        {
            uint[] colors = new uint[ThemeColors];
            int index = -1;
            int slots = -1;
            using XmlReader xml = SheetXlsx.Open(zip, part);
            while (xml.Read())
            {
                if (xml.NodeType == XmlNodeType.EndElement && xml.LocalName == "clrScheme") break;
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (xml.LocalName == "clrScheme") slots = xml.Depth + 1;
                else if (slots >= 0 && xml.Depth == slots) index++;
                else if (slots >= 0 && xml.Depth == slots + 1 && index >= 0 && index < ThemeColors
                    && TryHex(xml.LocalName == "sysClr" ? xml.GetAttribute("lastClr") : xml.GetAttribute("val"), out uint color))
                    colors[index < 4 ? index ^ 1 : index] = color;
            }
            return colors;
        }

        private static string? ReadColor(XmlReader xml, uint[] theme)
        {
            uint color;
            if (xml.GetAttribute("rgb") is string rgb)
            {
                if (!TryHex(rgb.Length == 8 ? rgb[2..] : rgb, out color)) return null;
            }
            else if (xml.GetAttribute("theme") is string slot)
            {
                int index = SheetXlsx.Whole(slot);
                if (index < 0 || index >= theme.Length) return null;
                color = theme[index];
            }
            else
            {
                if (xml.GetAttribute("indexed") is not string number) return null;
                int index = SheetXlsx.Whole(number);
                if (index < 0 || index >= palette.Length) return null;
                color = palette[index];
            }
            return "#" + Tinted(color, SheetXlsx.Number(xml.GetAttribute("tint"))).ToString("X6", CultureInfo.InvariantCulture);
        }

        private static bool TryHex(string? text, out uint color)
        {
            color = 0;
            return text != null && text.Length == 6 && uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out color);
        }

        // Lightness moved toward white by a tint above 0, toward black by one below; hue and saturation stay.
        private static uint Tinted(uint color, double tint)
        {
            if (tint == 0d) return color;

            double r = (color >> 16 & 255) / 255d;
            double g = (color >> 8 & 255) / 255d;
            double b = (color & 255) / 255d;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double l = (max + min) / 2d;
            double chroma = max - min;
            double s = chroma == 0d ? 0d : chroma / (1d - Math.Abs(2d * l - 1d));
            double to = Math.Clamp(tint < 0d ? l * (1d + tint) : l + (1d - l) * tint, 0d, 1d);
            double scale = chroma == 0d ? 0d : s * (1d - Math.Abs(2d * to - 1d)) / chroma;

            return Channel(r) << 16 | Channel(g) << 8 | Channel(b);

            uint Channel(double v) => (uint)Math.Round(Math.Clamp(to + (v - l) * scale, 0d, 1d) * 255d);
        }
        #endregion

        #region ---- number formats ----
        // The codes Excel leaves out of the file; 14 and 22 are the system's own short date.
        private static string BuiltIn(int number) => number switch
        {
            1 => "0",
            2 => "0.00",
            3 => "#,##0",
            4 => "#,##0.00",
            9 => "0%",
            10 => "0.00%",
            11 => "0.00E+00",
            14 => CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern,
            15 => "d-mmm-yy",
            16 => "d-mmm",
            17 => "mmm-yy",
            18 => "h:mm AM/PM",
            19 => "h:mm:ss AM/PM",
            20 => "h:mm",
            21 => "h:mm:ss",
            22 => CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern + " h:mm",
            37 or 38 => "#,##0;(#,##0)",
            39 or 40 => "#,##0.00;(#,##0.00)",
            41 or 42 => "#,##0;-#,##0;\"-\"",
            43 or 44 => "#,##0.00;-#,##0.00;\"-\"",
            45 => "mm:ss",
            46 => "[h]:mm:ss",
            47 => "mm:ss.0",
            48 => "##0.0E+0",
            _ => ""
        };

        // An Excel number code as Thorium's; null for General, text and what cannot be written.
        public static string? NumberFormat(string code)
        {
            string plain = WithoutBrackets(code, out bool hasElapsed);
            if (plain.Length == 0 || plain == "@" || plain.Contains("General", StringComparison.OrdinalIgnoreCase)) return null;
            return hasElapsed || IsDate(plain) ? DateCode(plain) : NumberCode(plain);
        }

        // Whether a format of ours shows a day, month or year, and not a time alone.
        internal static bool DoesShowDay(string? format)
        {
            if (format == null || !SheetDate.IsFormat(format)) return false;

            for (int i = SheetDate.prefix.Length; i < format.Length; i++)
            {
                int after = AfterLiteral(format, i);
                if (after > i) i = after - 1;
                else if (format[i] is 'y' or 'M' or 'd') return true;
            }
            return false;
        }

        // Colours, conditions and languages dropped, a currency kept as text, elapsed time kept.
        private static string WithoutBrackets(string code, out bool hasElapsed)
        {
            hasElapsed = false;
            StringBuilder plain = new StringBuilder(code.Length);
            for (int i = 0; i < code.Length; i++)
            {
                int after = AfterLiteral(code, i);
                if (after > i)
                {
                    plain.Append(code, i, after - i);
                    i = after - 1;
                    continue;
                }

                int close = code[i] == '[' ? code.IndexOf(']', i) : -1;
                if (close < 0)
                {
                    if (code[i] != '[') plain.Append(code[i]);
                    continue;
                }

                string inside = code[(i + 1)..close];
                if (inside.StartsWith('$'))
                {
                    int dash = inside.IndexOf('-');
                    string symbol = inside[1..(dash < 0 ? inside.Length : dash)];
                    if (symbol.Length > 0) plain.Append('"').Append(symbol).Append('"');
                }
                else if (inside.Length > 0 && inside.Trim('h', 'H', 'm', 'M', 's', 'S').Length == 0)
                {
                    plain.Append('[').Append(char.ToLowerInvariant(inside[0])).Append(']');
                    hasElapsed = true;
                }
                i = close;
            }
            return plain.ToString();
        }

        // Past a quoted text, an escaped character, a space as wide as one or a repeated one; the same place where there is none.
        private static int AfterLiteral(string code, int at)
        {
            if (code[at] == '"')
            {
                int close = code.IndexOf('"', at + 1);
                return close < 0 ? code.Length : close + 1;
            }
            return code[at] is '\\' or '_' or '*' ? Math.Min(at + 2, code.Length) : at;
        }

        // A literal as .NET writes it: nothing for the spacing ones.
        private static void AppendLiteral(StringBuilder into, string code, int at, int after)
        {
            if (code[at] is '_' or '*' || after - at < 2) return;
            into.Append(code, at, after - at);
            if (code[at] == '"' && code[after - 1] != '"') into.Append('"');
        }

        private static bool IsDate(string code)
        {
            for (int i = 0; i < code.Length; i++)
            {
                int after = AfterLiteral(code, i);
                if (after > i) i = after - 1;
                else if (char.ToLowerInvariant(code[i]) is 'y' or 'm' or 'd' or 'h' or 's') return true;
            }
            return false;
        }

        // Up to three sections; null for a fraction.
        private static string? NumberCode(string code)
        {
            StringBuilder format = new StringBuilder(code.Length + 4);
            int sections = 1;
            int start = 0;
            for (int i = 0; i < code.Length; i++)
            {
                int after = AfterLiteral(code, i);
                if (after > i)
                {
                    AppendLiteral(format, code, i, after);
                    i = after - 1;
                    continue;
                }

                char c = code[i];
                if (c == ';')
                {
                    if (format.Length == start) format.Append("\"\"");
                    if (++sections > 3) return format.ToString();
                    format.Append(';');
                    start = format.Length;
                }
                else if (c == '/') return null;
                else if (c == '?') format.Append('#');
                else if (c is '0' or '#' or '.' or ',' or '%' or '+' or '-' or ' ' or '(' or ')' or 'E' or 'e') format.Append(c);
                else format.Append('\\').Append(c);
            }
            if (format.Length == start && sections > 1) format.Append("\"\"");
            return format.ToString();
        }

        // The first section, its letters as .NET's: an "m" by hours or seconds is minutes.
        private static string DateCode(string code)
        {
            StringBuilder format = new StringBuilder(SheetDate.prefix, code.Length + 16);
            bool hasHalves = code.Contains("AM/PM", StringComparison.OrdinalIgnoreCase) || code.Contains("A/P", StringComparison.OrdinalIgnoreCase);
            bool isAfterHours = false;
            for (int i = 0; i < code.Length && code[i] != ';'; i++)
            {
                int after = AfterLiteral(code, i);
                if (after > i)
                {
                    AppendLiteral(format, code, i, after);
                    i = after - 1;
                    continue;
                }

                char c = char.ToLowerInvariant(code[i]);
                if (c == '[')
                {
                    format.Append(code, i, 3);
                    isAfterHours = code[i + 1] == 'h';
                    i += 2;
                    continue;
                }
                if (c == 'a' && string.Compare(code, i, "AM/PM", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    format.Append("tt");
                    i += 4;
                    continue;
                }
                if (c == 'a' && string.Compare(code, i, "A/P", 0, 3, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    format.Append('t');
                    i += 2;
                    continue;
                }
                if (c == '.' && i + 1 < code.Length && code[i + 1] == '0')
                {
                    format.Append('.');
                    while (i + 1 < code.Length && code[i + 1] == '0')
                    {
                        format.Append('f');
                        i++;
                    }
                    continue;
                }
                if (c is not ('y' or 'm' or 'd' or 'h' or 's'))
                {
                    if (char.IsAsciiLetter(c) || c is '\'' or '%') format.Append('\\');
                    format.Append(code[i]);
                    continue;
                }

                int run = 1;
                while (i + run < code.Length && char.ToLowerInvariant(code[i + run]) == c) run++;
                i += run - 1;
                if (c == 'y') format.Append('y', run > 2 ? 4 : 2);
                else if (c == 'd') format.Append('d', Math.Min(run, 4));
                else if (c == 'h') format.Append(hasHalves ? 'h' : 'H', Math.Min(run, 2));
                else if (c == 's') format.Append('s', Math.Min(run, 2));
                else if (run < 3 && (isAfterHours || IsBeforeSeconds(code, i + 1))) format.Append('m', run);
                else format.Append('M', run == 5 ? 3 : Math.Min(run, 4));
                if (c != 'm' || run < 3) isAfterHours = c == 'h';
            }
            return format.ToString();
        }

        // Whether the next date letter is a second's.
        private static bool IsBeforeSeconds(string code, int from)
        {
            for (int i = from; i < code.Length; i++)
            {
                int after = AfterLiteral(code, i);
                if (after > i) i = after - 1;
                else if (code[i] == '[') return char.ToLowerInvariant(code[i + 1]) == 's';
                else if (char.ToLowerInvariant(code[i]) is char c and ('y' or 'm' or 'd' or 'h' or 's')) return c == 's';
            }
            return false;
        }
        #endregion
    }
}
