using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Imaging;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.Core.UI.Tex;
using ArctisAurora.Core.UI.Text;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Document
{
    // What a file's first page is drawn from: the start of a note, a whole sheet or a whole planner. Read from any
    // thread, without opening the file for editing.
    public readonly struct DocumentHead
    {
        // the most of a text file's metadata block and of one line that is read
        private const int FrontmatterMost = 512;
        private const int LineMost = 2000;

        // a picture whose file does not say how large it is, and a linked cell's value, px
        private const float PictureWidth = 320f;
        private const float PictureHeight = 240f;
        private const float CellWidth = 48f;
        private const float CellHeight = 14f;

        public readonly RichTextDocument? note;
        public readonly SheetDocument? sheet;
        public readonly PlannerDocument? planner;

        private DocumentHead(RichTextDocument note) => this.note = note;

        private DocumentHead(SheetDocument sheet) => this.sheet = sheet;

        private DocumentHead(PlannerDocument planner) => this.planner = planner;

        // Whether a file has a first page to read: one of a known kind that no password or closed vault keeps shut.
        public static bool CanRead(string path)
        {
            if (VaultLock.Refuses(path)) return false;
            if (SheetCsv.IsCsv(path)) return true;

            return FileTypes.KindOf(path) switch
            {
                FileKind.Markdown or FileKind.PlainText or FileKind.Tex => true,
                FileKind.Note or FileKind.Xml or FileKind.Sheet or FileKind.Planner => !HasPassword(path),
                _ => false
            };
        }

        // A file that cannot be opened now counts as having none; Read then says whether it can be read.
        private static bool HasPassword(string path)
        {
            try
            {
                return EncryptedFile.IsEncrypted(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // Reads a file with its vault's key, null outside an encrypted one; a note only up to a number of entries.
        public static DocumentHead Read(string path, byte[]? vaultKey, int entries)
        {
            using Stream stream = OpenRead(path, vaultKey);
            string name = Path.GetFileNameWithoutExtension(path);
            if (SheetCsv.IsCsv(path)) return new DocumentHead(SheetCsv.Load(path));

            switch (FileTypes.KindOf(path))
            {
                case FileKind.Sheet:
                    return new DocumentHead(SheetXml.Parse(XElement.Load(stream, LoadOptions.PreserveWhitespace)));
                case FileKind.Planner:
                    return new DocumentHead(PlannerXml.Parse(XElement.Load(stream, LoadOptions.PreserveWhitespace)));
                case FileKind.Tex:
                    using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        XElement tree = TexLowering.Compile(reader.ReadToEnd().Replace("\r\n", "\n"), out _, null, Path.GetDirectoryName(path), false);
                        return new DocumentHead(Parse(Cut(tree, entries)));
                    }
                case FileKind.Markdown:
                    return new DocumentHead(Parse(Resolved(Cut(MarkdownFormat.Read(Lines(stream, entries), name), entries), path)));
                case FileKind.PlainText:
                    return new DocumentHead(Parse(PlainTextFormat.Read(Lines(stream, entries), name)));
                case FileKind.Note when Entries(stream, entries) is XElement root:
                    return new DocumentHead(Parse(Resolved(Cut(root, entries), path)));
                default:
                    stream.Position = 0;
                    RichTextDocument source = Parse(TexSourceFormat.Read(Lines(stream, entries), name, "xml"));
                    source.sourceLanguage = "xml";
                    return new DocumentHead(source);
            }
        }

        #region ---- reading ----
        // The file's content, without standing in the way of whoever writes it.
        private static Stream OpenRead(string path, byte[]? vaultKey)
        {
            FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> start = stackalloc byte[256];
            int n = file.ReadAtLeast(start, start.Length, false);
            file.Position = 0;
            if (start[..n].IndexOf("<Encrypted"u8) < 0) return file;

            using (file)
            {
                byte[] bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                if (!EncryptedFile.IsEnvelope(bytes)) return new MemoryStream(bytes);
                if (vaultKey == null || !EncryptedFile.IsVaultEnvelope(bytes) || !EncryptedFile.TryReadVault(bytes, vaultKey, out byte[] plain))
                    throw new LockedFileException(path);
                return new MemoryStream(plain);
            }
        }

        // The start of a <Document>: its attributes, its layout and its first entries; null for any other XML.
        private static XElement? Entries(Stream stream, int most)
        {
            using XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                IgnoreWhitespace = true, IgnoreComments = true, IgnoreProcessingInstructions = true, DtdProcessing = DtdProcessing.Ignore
            });
            reader.MoveToContent();
            if (reader.LocalName != "Document") return null;

            XElement root = new XElement("Document");
            while (reader.MoveToNextAttribute())
                if (reader.NamespaceURI.Length == 0) root.SetAttributeValue(reader.LocalName, reader.Value);
            reader.MoveToElement();
            if (reader.IsEmptyElement) return root;

            reader.Read();
            int read = 0;
            while (read < most && reader.NodeType != XmlNodeType.EndElement && !reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    reader.Read();
                    continue;
                }
                XElement entry = (XElement)XNode.ReadFrom(reader);
                root.Add(entry);
                if (entry.Name.LocalName != "DocumentLayout") read++;
            }
            return root;
        }

        // The first lines of a text, those of its metadata block not counted.
        private static string Lines(Stream stream, int most)
        {
            using StreamReader reader = new StreamReader(stream, Encoding.UTF8, true, 4096, true);
            StringBuilder text = new StringBuilder(4096);
            string? fence = null;
            int counted = 0;
            for (int n = 0; counted < most && n < most + FrontmatterMost && NextLine(reader) is string line; n++)
            {
                if (n > 0) text.Append('\n');
                text.Append(line);
                if (n == 0 && line is "---" or "+++") fence = line;
                else if (fence == null) counted++;
                else if (line == fence || fence == "---" && line == "...") fence = null;
            }
            return text.ToString();
        }

        // The next line, cut when it is longer than is read of one; null at the end.
        private static string? NextLine(StreamReader reader)
        {
            if (reader.Peek() < 0) return null;

            StringBuilder line = new StringBuilder(128);
            for (int c = reader.Read(); c >= 0 && c != '\n'; c = reader.Read())
                if (line.Length < LineMost && c != '\r') line.Append((char)c);
            return line.ToString();
        }
        #endregion

        #region ---- cutting ----
        // Drops the entries past a number, and every table's rows past the same.
        private static XElement Cut(XElement root, int most)
        {
            int kept = 0;
            XElement? next;
            for (XElement? entry = root.FirstNode as XElement; entry != null; entry = next)
            {
                next = entry.NextNode as XElement;
                if (entry.Name.LocalName == "DocumentLayout") continue;
                if (kept++ >= most) entry.Remove();
                else if (entry.Name.LocalName == "Table") CutRows(entry, most);
            }
            return root;
        }

        private static void CutRows(XElement table, int most)
        {
            int kept = 0;
            XElement? next;
            for (XElement? row = table.FirstNode as XElement; row != null; row = next)
            {
                next = row.NextNode as XElement;
                if (row.Name.LocalName == "Row" && kept++ >= most) row.Remove();
            }
        }

        private static XElement Resolved(XElement root, string path)
        {
            DocumentXml.ResolvePictures(root, Path.GetDirectoryName(Path.GetFullPath(path))!);
            return root;
        }

        // Builds the note, with every picture sized and in its line, and boxes for the sheets it links to.
        private static RichTextDocument Parse(XElement root)
        {
            RichTextDocument document = DocumentXml.Parse(root);
            document.readOnly = true;
            NoteNode[] nodes = document.blocks;
            for (int i = 0; i < nodes.Length; i++)
            {
                if (nodes[i] is NoteBlock block) Box(block);
                else if (nodes[i] is NoteTable table)
                    foreach (NoteCell[] row in table.rows)
                        foreach (NoteCell cell in row)
                            foreach (NoteBlock held in cell.blocks) Box(held);
            }
            return document;
        }

        private static void Box(NoteBlock block)
        {
            List<StyleSpan> spans = block.run.spans;
            for (int i = 0; i < spans.Count; i++)
            {
                StyleSpan span = spans[i];
                if (span.IsSheet) BoxSheet(ref span);
                else if (span.IsPicture) BoxPicture(ref span);
                else if (span.IsMath && SheetLinks.HasMathLinks(span.mathSource)) span.mathSource = WithoutLinks(span.mathSource);
                else continue;

                spans[i] = span;
            }
        }

        // A linked range as large as its cells are by default, a single cell as large as a short value.
        private static void BoxSheet(ref StyleSpan span)
        {
            span.imageSource = span.sheetRef;
            span.imageWidth = CellWidth;
            span.imageHeight = CellHeight;
            if (SheetLinks.Parse(span.sheetRef, out _, out _, out int top, out int left, out int bottom, out int right) && (top != bottom || left != right))
            {
                span.imageWidth = (right - left + 1) * SheetPage.defaultColumnWidth;
                span.imageHeight = (bottom - top + 1) * SheetPage.defaultRowHeight;
            }
            span.sheetRef = null!;
        }

        // A picture takes its own size where the note gives none; one over or under the text is left out.
        private static void BoxPicture(ref StyleSpan span)
        {
            if (span.wrap is PictureWrap.Behind or PictureWrap.InFront) span.imageWidth = span.imageHeight = 0f;
            else if (span.imageWidth <= 0f || span.imageHeight <= 0f)
            {
                (float width, float height) = SizeOf(span.imageSource);
                if (span.imageWidth > 0f) span.imageHeight = span.imageWidth * height / width;
                else if (span.imageHeight > 0f) span.imageWidth = span.imageHeight * width / height;
                else (span.imageWidth, span.imageHeight) = (width, height);
            }
            span.wrap = PictureWrap.Inline;
        }

        private static (float width, float height) SizeOf(string picture)
        {
            try
            {
                if (ImageFiles.TryIdentify(picture, out int width, out int height) && width > 0 && height > 0) return (width, height);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }

            return (PictureWidth, PictureHeight);
        }

        // A formula with an empty square for each cell it reads.
        private static string WithoutLinks(string source)
        {
            const string link = @"\sheet{";
            StringBuilder plain = new StringBuilder(source.Length);
            int from = 0;
            for (int at = source.IndexOf(link, StringComparison.Ordinal); at >= 0; at = source.IndexOf(link, from, StringComparison.Ordinal))
            {
                int end = source.IndexOf('}', at);
                if (end < 0) break;

                plain.Append(source, from, at - from).Append(@"\square ");
                from = end + 1;
            }
            return plain.Append(source, from, source.Length - from).ToString();
        }
        #endregion
    }
}
