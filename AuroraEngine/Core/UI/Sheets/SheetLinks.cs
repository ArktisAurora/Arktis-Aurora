using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Search;
using ArctisAurora.Core.UI.Text;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Sheets
{
    // A sheet link laid out for a note: a cell's value on the baseline, or a range's grid from the box's top.
    public sealed class SheetBox
    {
        public float width;
        public float height;
        public bool range;
        public readonly List<SheetBoxCell> cells = new List<SheetBoxCell>();
        public readonly List<LayoutRect> rules = new List<LayoutRect>();
    }

    public readonly record struct SheetBoxCell(string text, LayoutRect rect, float pen, float baseline, bool error);

    // Note links to sheet cells: "file#Page!A1" or "file#Page!A1:B2".
    public static class SheetLinks
    {
        // range geometry, design pixels
        private const float cellInset = 4f;
        private const float ruleWidth = 1f;

        private static readonly Regex xmlLink = new Regex(@"(<Run\b[^>]*?\sSheet="")([^""]*)("")");
        private static readonly Regex mdLink = new Regex(@"(!\[\[)(.*?)(\]\])");
        private static readonly Regex xmlMath = new Regex(@"(<Run\b[^>]*?\sMath="")([^""]*)("")");
        private static readonly Regex mathLink = new Regex(@"\\sheet\{([^}]*)\}");

        public static bool Parse(string reference, out string file, out string page, out int top, out int left, out int bottom, out int right)
        {
            file = page = string.Empty;
            top = left = bottom = right = 0;

            int hash = reference.IndexOf('#');
            int bang = reference.LastIndexOf('!');
            if (hash <= 0 || bang <= hash + 1) return false;

            file = reference[..hash];
            page = reference[(hash + 1)..bang];
            string[] ends = reference[(bang + 1)..].Split(':');
            if (ends.Length > 2 || !SheetDocument.TryParseAddress(ends[0], out top, out left)) return false;
            if (ends.Length == 1)
            {
                (bottom, right) = (top, left);
                return true;
            }
            if (!SheetDocument.TryParseAddress(ends[1], out bottom, out right)) return false;

            (top, bottom) = (Math.Min(top, bottom), Math.Max(top, bottom));
            (left, right) = (Math.Min(left, right), Math.Max(left, right));
            return true;
        }

        public static string Reference(string path, string page, int top, int left, int bottom, int right)
        {
            string reference = Path.GetFileName(path) + "#" + page + "!" + SheetDocument.Address(top, left);
            return top == bottom && left == right ? reference : reference + ":" + SheetDocument.Address(bottom, right);
        }

        // A markdown embed's target is a sheet link when its file part is a sheet.
        public static bool IsLink(string target)
        {
            int hash = target.IndexOf('#');
            return hash > 0 && (SheetDocument.IsSheet(target[..hash].Trim()) || SheetCsv.IsCsv(target[..hash].Trim()));
        }

        #region ---- layout ----
        // Lays a link out in the run's font; zoom scales a range's columns and rows. home is the note holding it.
        public static SheetBox Layout(string? home, string reference, in TextMeasurer.Run run, LineMetrics line, float zoom)
        {
            SheetBox box = new SheetBox();
            if (!Parse(reference, out string file, out string pageName, out int top, out int left, out int bottom, out int right)
                || PageOf(home, file, pageName) is not SheetPage page)
            {
                Inline(box, Missing(home, file), true, run);
                return box;
            }

            if (top == bottom && left == right)
            {
                SheetValue value = SheetBook.calc.Value(page, top, left);
                Inline(box, value.Display(page.Format(top, left).number) ?? string.Empty, value.kind == SheetValueKind.Error, run);
                return box;
            }

            box.range = true;
            float inset = cellInset * zoom;
            float textHeight = (line.ascent + line.descent) * run.fontSize;

            SheetRange shown = new SheetRange(top, left, bottom, right);
            List<SheetRange> merges = new List<SheetRange>();
            page.MergesIn(in shown, merges);

            float y = 0f;
            for (int r = top; r <= bottom; r++)
            {
                float rowHeight = page.RowHeight(r) * zoom;
                float x = 0f;
                for (int c = left; c <= right; c++)
                {
                    float columnWidth = page.ColumnWidth(c) * zoom;
                    float width = columnWidth;
                    float height = rowHeight;
                    if (merges.Count > 0 && page.MergeAt(r, c, out SheetRange merge))
                    {
                        if (r != merge.top || c != merge.left)
                        {
                            x += columnWidth;
                            continue;
                        }
                        width = (page.ColumnLeft(Math.Min(right, merge.right) + 1) - page.ColumnLeft(c)) * zoom;
                        height = (page.RowTop(Math.Min(bottom, merge.bottom) + 1) - page.RowTop(r)) * zoom;
                    }
                    float baseline = y + (height - textHeight) * 0.5f + line.ascent * run.fontSize;
                    SheetValue value = SheetBook.calc.Value(page, r, c);
                    string? text = value.Display(page.Format(r, c).number);
                    if (!string.IsNullOrEmpty(text))
                    {
                        float advance = Advance(text, run);
                        float pen = value.kind == SheetValueKind.Number && advance <= width - inset * 2f
                            ? x + width - inset - advance
                            : x + inset;
                        box.cells.Add(new SheetBoxCell(text, new LayoutRect(x, y, width, height), pen, baseline,
                                                       value.kind == SheetValueKind.Error));
                    }
                    x += columnWidth;
                }
                box.width = x;
                y += rowHeight;
            }
            box.height = y;

            // a rule before each column and row, broken where it would run through a merge
            float ruleX = 0f;
            for (int c = left; c <= right; c++)
            {
                float from = 0f;
                for (int r = top; c > left && SheetRange.NextCrossing(merges, true, c - 1, r, out int start, out int end) && start <= bottom; r = end + 1)
                {
                    float gap = (page.RowTop(start) - page.RowTop(top)) * zoom;
                    if (gap > from) box.rules.Add(new LayoutRect(ruleX, from, ruleWidth, gap - from));
                    from = (page.RowTop(end + 1) - page.RowTop(top)) * zoom;
                }
                if (from < box.height) box.rules.Add(new LayoutRect(ruleX, from, ruleWidth, box.height - from));
                ruleX += page.ColumnWidth(c) * zoom;
            }
            box.rules.Add(new LayoutRect(box.width - ruleWidth, 0f, ruleWidth, box.height));

            float ruleY = 0f;
            for (int r = top; r <= bottom; r++)
            {
                float from = 0f;
                for (int c = left; r > top && SheetRange.NextCrossing(merges, false, r - 1, c, out int start, out int end) && start <= right; c = end + 1)
                {
                    float gap = (page.ColumnLeft(start) - page.ColumnLeft(left)) * zoom;
                    if (gap > from) box.rules.Add(new LayoutRect(from, ruleY, gap - from, ruleWidth));
                    from = (page.ColumnLeft(end + 1) - page.ColumnLeft(left)) * zoom;
                }
                if (from < box.width) box.rules.Add(new LayoutRect(from, ruleY, box.width - from, ruleWidth));
                ruleY += page.RowHeight(r) * zoom;
            }
            box.rules.Add(new LayoutRect(0f, box.height - ruleWidth, box.width, ruleWidth));
            return box;
        }

        private static void Inline(SheetBox box, string text, bool error, in TextMeasurer.Run run)
        {
            box.width = Advance(text, run);
            if (text.Length > 0) box.cells.Add(new SheetBoxCell(text, LayoutRect.Empty, 0f, 0f, error));
        }

        private static float Advance(string text, in TextMeasurer.Run run)
        {
            float advance = 0f;
            for (int i = 0; i < text.Length; i++)
                advance += TextMeasurer.MeasureAdvance(text[i], run) + (i + 1 < text.Length ? TextMeasurer.Kern(text[i], text[i + 1], run) : 0f);
            return advance;
        }

        private static string Missing(string? home, string? file) =>
            string.IsNullOrEmpty(file) ? SheetFormula.reference
            : SheetBook.vaultMissing?.Invoke(home, file) == true ? SheetFormula.vault
            : SheetBook.IsLocked(home, file) ? SheetFormula.locked : SheetFormula.reference;

        private static SheetPage? PageOf(string? home, string file, string name)
        {
            SheetDocument? document = SheetBook.Resolve(home, file);
            if (document == null) return null;
            foreach (SheetPage page in document.pages)
                if (page.name.Equals(name, StringComparison.OrdinalIgnoreCase)) return page;
            return null;
        }

        // The link's values as plain text: one value, or rows of tab-separated values.
        public static string Plain(string? home, string reference)
        {
            if (!Parse(reference, out string file, out string pageName, out int top, out int left, out int bottom, out int right)
                || PageOf(home, file, pageName) is not SheetPage page)
                return Missing(home, file);

            StringBuilder text = new StringBuilder();
            for (int r = top; r <= bottom; r++)
            {
                if (r > top) text.Append(Environment.NewLine);
                for (int c = left; c <= right; c++)
                {
                    if (c > left) text.Append('\t');
                    text.Append(SheetBook.calc.Value(page, r, c).Display());
                }
            }
            return text.ToString();
        }
        #endregion

        #region ---- math ----
        public static bool HasMathLinks(string? source) => source != null && source.Contains(@"\sheet{", StringComparison.Ordinal);

        // A formula with each \sheet{…} replaced by the cell's value as TeX.
        public static string ExpandMath(string? home, string source) => mathLink.Replace(source, match => MathValue(home, match.Groups[1].Value));

        private static string MathValue(string? home, string reference)
        {
            if (!Parse(reference, out string file, out string pageName, out int top, out int left, out int bottom, out int right)
                || PageOf(home, file, pageName) is not SheetPage page)
                return @"\text{" + Missing(home, file) + "}";
            if (top != bottom || left != right) return @"\text{" + SheetFormula.value + "}";

            SheetValue value = SheetBook.calc.Value(page, top, left);
            if (value.kind == SheetValueKind.Number) return "{" + value.Display() + "}";
            string text = (value.Display() ?? string.Empty).Replace("\\", string.Empty).Replace("{", string.Empty).Replace("}", string.Empty);
            return @"\text{" + text + "}";
        }

        public static IEnumerable<string> MathReferences(string source) => mathLink.Matches(source).Select(match => match.Groups[1].Value);

        // A formula with the \sheet{…} references the rename answers for rewritten.
        public static string RenameMath(string source, Func<string, string?> rename) =>
            mathLink.Replace(source, match => rename(match.Groups[1].Value) is string renamed ? @"\sheet{" + renamed + "}" : match.Value);
        #endregion

        #region ---- rename ----
        // Rewrites every link to a renamed sheet: in open notes, and in each note file that holds one.
        // follow answers for a moved file's links as in NoteLinks.Renamed.
        public static void Renamed(string oldPath, string newPath, IEnumerable<string> notes, Func<string, string, string?>? follow = null)
        {
            oldPath = Path.GetFullPath(oldPath);
            newPath = Path.GetFullPath(newPath);
            bool pageFollows = SheetCsv.IsCsv(oldPath) && SheetCsv.IsCsv(newPath);
            string oldName = pageFollows ? SheetBook.BaseName(oldPath) : "";
            string newName = pageFollows ? SheetBook.BaseName(newPath) : "";

            string? Rename(string note, string reference)
            {
                int hash = reference.IndexOf('#');
                int bang = reference.LastIndexOf('!');
                if (hash <= 0) return null;

                string? file = follow != null ? follow(note, reference[..hash])
                    : SheetBook.Points(note, reference[..hash], oldPath) ? SheetBook.Renamed(reference[..hash], oldPath, newPath) : null;
                if (file == null) return null;
                if (pageFollows && bang > hash && reference[(hash + 1)..bang].Equals(oldName, StringComparison.OrdinalIgnoreCase))
                    return file + "#" + newName + reference[bang..];
                return file + reference[hash..];
            }

            RewriteNotes(notes, Rename);
        }

        // Links to a page of the sheet at sheetPath follow its new name.
        public static void PageRenamed(string sheetPath, string oldName, string newName, IEnumerable<string> notes)
        {
            sheetPath = Path.GetFullPath(sheetPath);

            string? Rename(string note, string reference)
            {
                int hash = reference.IndexOf('#');
                int bang = reference.LastIndexOf('!');
                if (hash <= 0 || bang <= hash || !SheetBook.Points(note, reference[..hash], sheetPath)) return null;
                if (!reference[(hash + 1)..bang].Equals(oldName, StringComparison.OrdinalIgnoreCase)) return null;
                return reference[..(hash + 1)] + newName + reference[bang..];
            }

            RewriteNotes(notes, Rename);
        }

        // Links into a page of the sheet at sheetPath follow its rows or columns that moved, as SheetFormula.ShiftCells moves them.
        public static void Shifted(string sheetPath, string page, bool column, int at, int count, IEnumerable<string> notes)
        {
            sheetPath = Path.GetFullPath(sheetPath);
            int from = count < 0 ? at - count : at;

            string? Shift(string note, string reference)
            {
                int hash = reference.IndexOf('#');
                int bang = reference.LastIndexOf('!');
                if (hash <= 0 || bang <= hash || !SheetBook.Points(note, reference[..hash], sheetPath)) return null;
                if (!reference[(hash + 1)..bang].Equals(page, StringComparison.OrdinalIgnoreCase)) return null;

                string[] ends = reference[(bang + 1)..].Split(':');
                bool any = false;
                for (int k = 0; k < ends.Length; k++)
                {
                    if (!SheetDocument.TryParseAddress(ends[k], out int row, out int col) || row < 0 || col < 0) return null;
                    if ((column ? col : row) < from) continue;
                    ends[k] = column ? SheetDocument.Address(row, col + count) : SheetDocument.Address(row + count, col);
                    any = true;
                }
                return any ? reference[..(bang + 1)] + string.Join(":", ends) : null;
            }

            RewriteNotes(notes, Shift);
        }

        // Links into a page of the sheet at sheetPath once count of its rows or columns from at are deleted, as SheetFormula.DeleteCells
        // rewrites them; each note changed is a part of step.
        internal static void Deleted(string sheetPath, string page, bool column, int at, int count, IEnumerable<string> notes, LinkedStep step, string label)
        {
            string? Delete(string note, string reference)
            {
                if (!Parse(reference, out string file, out string named, out int top, out int left, out int bottom, out int right)) return null;
                if (top < 0 || left < 0 || !named.Equals(page, StringComparison.OrdinalIgnoreCase) || !SheetBook.Points(note, file, sheetPath)) return null;

                (int top, int left, int bottom, int right) before = (top, left, bottom, right);
                string cells = reference[..(reference.LastIndexOf('!') + 1)];
                bool isLeft = column ? SheetFormula.DeleteBands(ref left, ref right, at, count) : SheetFormula.DeleteBands(ref top, ref bottom, at, count);
                if (!isLeft) return cells + SheetFormula.reference;
                if (before == (top, left, bottom, right)) return null;
                bool isRange = reference.IndexOf(':', cells.Length) >= 0;
                return cells + SheetDocument.Address(top, left) + (isRange ? ":" + SheetDocument.Address(bottom, right) : "");
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string listed in notes)
            {
                string note = Path.GetFullPath(listed);
                if (!seen.Add(note) || !File.Exists(note)) continue;
                if (EncryptedFile.IsEncrypted(note))
                {
                    RewriteNote(note, reference => Delete(note, reference));
                    continue;
                }

                bool markdown = FileTypes.KindOf(note) == FileKind.Markdown;
                DocumentEditSession? open = NoteSessions.Find(note);
                byte[] before = open != null ? OpenCopy.Find(note)!.Value.Save(false)! : VaultFiles.ReadBytes(note);
                if (Rewritten(before, markdown, (text, isMarkdown) => RenamedText(text, isMarkdown, reference => Delete(note, reference))) is not byte[] after) continue;

                if (open == null)
                {
                    VaultFiles.WriteBytes(note, after);
                    step.Add(note, before, after);
                    continue;
                }
                ContentEdit edit = new ContentEdit(open.document, note, before, after);
                using (open.undo.Begin(label))
                {
                    edit.Redo();
                    open.undo.Push(edit);
                    open.undo.Push(new LinkedEdit(step, note));
                }
                open.MarkDirty();
                step.Add(note, before, OpenCopy.Find(note)!.Value.Save(false));
            }
        }

        private static void RewriteNotes(IEnumerable<string> notes, Func<string, string, string?> rename)
        {
            foreach (string note in notes)
                RewriteNote(note, reference => rename(note, reference));
        }

        private static void RewriteNote(string note, Func<string, string?> rename)
        {
            if (TabViewControl.FindOpenDocument(note, out _) is TabItemControl item)
                TabViewControl.EditorOf(item)?.RenameSheetLinks(rename);
            RewriteFile(note, "Update sheet links in", (text, markdown) => RenamedText(text, markdown, rename));
        }

        // Changes only what the rewrite changes; every other byte, the BOM included, is written back as read.
        internal static void RewriteFile(string path, string prompt, Func<string, bool, string?> rewrite)
        {
            if (!File.Exists(path)) return;
            if (EncryptedFile.IsEncrypted(path))
            {
                if (TabViewControl.FindOpenDocument(path, out _) is not TabItemControl open || TabViewControl.EditorOf(open) == null)
                    UnlockPrompts.Ask(path, prompt, key =>
                    {
                        if (EncryptedFile.TryRead(path, key, out byte[] plain) && Rewritten(plain, false, rewrite) is byte[] changed)
                            EncryptedFile.Write(path, key, changed);
                    });
                return;
            }

            byte[] bytes = VaultFiles.ReadBytes(path);
            if (Rewritten(bytes, FileTypes.KindOf(path) == FileKind.Markdown, rewrite) is not byte[] rewrittenBytes) return;
            VaultFiles.WriteBytes(path, rewrittenBytes);
        }

        // The file's bytes with the rewrite applied, BOM kept; null when nothing changed.
        internal static byte[]? Rewritten(byte[] bytes, bool markdown, Func<string, bool, string?> rewrite)
        {
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            int skip = bom ? 3 : 0;
            if (rewrite(Encoding.UTF8.GetString(bytes, skip, bytes.Length - skip), markdown) is not string rewritten) return null;

            byte[] body = Encoding.UTF8.GetBytes(rewritten);
            return bom ? [.. bytes.AsSpan(0, 3), .. body] : body;
        }

        // A note's text with its sheet links and \sheet{} formulas renamed; null when nothing changed.
        private static string? RenamedText(string text, bool markdown, Func<string, string?> rename)
        {
            bool any = false;
            string rewritten = (markdown ? mdLink : xmlLink).Replace(text, match =>
            {
                string raw = match.Groups[2].Value;
                string reference = markdown ? raw : XElement.Parse($"<a v=\"{raw}\"/>").Attribute("v")!.Value;
                if (markdown && !IsLink(reference)) return match.Value;

                string? renamed = rename(reference);
                if (renamed == null) return match.Value;

                any = true;
                return match.Groups[1].Value + (markdown ? renamed : Escaped(renamed)) + match.Groups[3].Value;
            });

            if (markdown)
            {
                string math = RenameMath(rewritten, rename);
                any |= math != rewritten;
                rewritten = math;
            }
            else
                rewritten = xmlMath.Replace(rewritten, match =>
                {
                    string source = XElement.Parse($"<a v=\"{match.Groups[2].Value}\"/>").Attribute("v")!.Value;
                    string renamed = RenameMath(source, rename);
                    if (renamed == source) return match.Value;

                    any = true;
                    return match.Groups[1].Value + Escaped(renamed) + match.Groups[3].Value;
                });
            return any ? rewritten : null;
        }

        // An attribute value as XML writes it, line breaks included.
        internal static string Escaped(string value) => new XAttribute("v", value).ToString()[3..^1];
        #endregion
    }
}
