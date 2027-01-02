using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.Core.UI.Text;
using System.Text;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Search
{
    // The text search reads in each kind of document, and hits replaced in it, with or without an editor.
    internal static class DocumentPieces
    {
        #region ---- files ----
        // Whether search looks into files of this kind.
        internal static bool HasText(string path) =>
            SheetCsv.IsCsv(path) || FileTypes.KindOf(path) is FileKind.Note or FileKind.Markdown or FileKind.PlainText or FileKind.Tex or FileKind.Xml or FileKind.Sheet or FileKind.Planner;

        // A file's bytes, without standing in the way of whoever writes it.
        internal static byte[] ReadBytes(string path)
        {
            using FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }

        // Under a password or a vault's key.
        internal static bool IsSealed(byte[] bytes) => bytes.AsSpan(0, Math.Min(bytes.Length, 256)).IndexOf("<Encrypted"u8) >= 0 && EncryptedFile.IsEnvelope(bytes);

        // The document a file's bytes hold, read from any thread.
        internal static object Parse(byte[] bytes, string path)
        {
            if (SheetCsv.IsCsv(path)) return SheetCsv.Parse(bytes, path);

            string name = Path.GetFileNameWithoutExtension(path);
            switch (FileTypes.KindOf(path))
            {
                case FileKind.Sheet: return SheetXml.Parse(XElement.Load(new MemoryStream(bytes), LoadOptions.PreserveWhitespace));
                case FileKind.Planner: return PlannerXml.Parse(XElement.Load(new MemoryStream(bytes), LoadOptions.PreserveWhitespace));
                case FileKind.Tex: return RichTextDocument.SourceFromBytes(bytes, name, "latex");
                case FileKind.Xml: return RichTextDocument.SourceFromBytes(bytes, name, "xml");
                case FileKind.Markdown: return DocumentXml.Parse(Resolved(MarkdownFormat.Read(TextOf(bytes), name), path));
                case FileKind.PlainText: return DocumentXml.Parse(PlainTextFormat.Read(TextOf(bytes), name));
                default: return DocumentXml.Parse(Resolved(XElement.Load(new MemoryStream(bytes)), path));
            }
        }

        private static string TextOf(byte[] bytes)
        {
            using StreamReader reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        private static XElement Resolved(XElement root, string path)
        {
            DocumentXml.ResolvePictures(root, Path.GetDirectoryName(Path.GetFullPath(path))!);
            return root;
        }
        #endregion

        #region ---- text ----
        internal static FindPiece[] Of(object document) => document switch
        {
            RichTextDocument note => Of(note),
            SheetDocument sheet => Of(sheet, false),
            _ => Of((PlannerDocument)document)
        };

        // A piece per block, at the block's flat index.
        internal static FindPiece[] Of(RichTextDocument document)
        {
            List<NoteBlock> blocks = document.Blocks();
            FindPiece[] pieces = new FindPiece[blocks.Count];
            for (int i = 0; i < pieces.Length; i++)
                pieces[i] = new FindPiece(blocks[i].run.text ?? string.Empty, blocks[i], 0, i, NoteHeadings.IsHeading(blocks[i].stylingType) ? FindPart.Heading : FindPart.Body);
            return pieces;
        }

        // Each page's name, then its cells as typed; a formula only by its result, and only once it is marked for that.
        // Results are worked out on the main thread alone.
        internal static FindPiece[] Of(SheetDocument document, bool withResults, bool isShownOnly = false)
        {
            List<FindPiece> read = new List<FindPiece>(64);
            HashSet<long> covered = new HashSet<long>();
            for (int p = 0; p < document.pages.Count; p++)
            {
                SheetPage page = document.pages[p];
                read.Add(new FindPiece(page.name, page, p, -1, FindPart.Name));
                covered.Clear();
                for (int l = page.layers.Count - 1; l >= 0; l--)
                {
                    SheetLayer layer = page.layers[l];
                    if (!layer.visible) continue;

                    foreach ((long key, SheetCell cell) in layer.cells)
                    {
                        if (page.layers.Count > 1 && !covered.Add(key)) continue;
                        if (isShownOnly && page.IsHidden(SheetDocument.RowOf(key))) continue;
                        if (!SheetFormula.IsFormula(cell.raw))
                        {
                            read.Add(new FindPiece(cell.raw, page, p, key));
                            continue;
                        }
                        if (!withResults) continue;

                        SheetFormat format = page.Format(SheetDocument.RowOf(key), SheetDocument.ColumnOf(key));
                        if (!format.isFindable) continue;

                        string? shown = SheetBook.calc.Value(page, SheetDocument.RowOf(key), SheetDocument.ColumnOf(key)).Display(format.number);
                        if (shown != null) read.Add(new FindPiece(shown, page, p, key, FindPart.Result));
                    }
                }
            }
            return read.ToArray();
        }

        // Whether a cell is marked to be found by its result.
        internal static bool HasResults(SheetDocument document)
        {
            for (int p = 0; p < document.pages.Count; p++)
            {
                SheetPage page = document.pages[p];
                for (int l = 0; l < page.layers.Count; l++)
                    foreach ((long key, SheetCell cell) in page.layers[l].cells)
                        if (SheetFormula.IsFormula(cell.raw) && page.Format(SheetDocument.RowOf(key), SheetDocument.ColumnOf(key)).isFindable) return true;
            }
            return false;
        }

        // Each category's name, then its tickets in board order: a name at an even place, its description at the odd one after.
        internal static FindPiece[] Of(PlannerDocument document)
        {
            List<FindPiece> read = new List<FindPiece>(document.categories.Count + document.tickets.Count * 2);
            for (int c = 0; c < document.categories.Count; c++)
            {
                PlannerCategory category = document.categories[c];
                read.Add(new FindPiece(category.name, category, c, 0, FindPart.Heading));
                int place = 2;
                foreach (PlannerTicket ticket in document.TicketsIn(category))
                {
                    read.Add(new FindPiece(ticket.name, ticket, c, place));
                    read.Add(new FindPiece(ticket.description, ticket, c, place + 1));
                    place += 2;
                }
            }
            return read.ToArray();
        }

        // Where a piece sits, as its row says it.
        internal static string WhereOf(string path, FindPart part, long place) =>
            part == FindPart.Name ? ""
            : SheetDocument.IsSheet(path) || SheetCsv.IsCsv(path) ? SheetDocument.Address(SheetDocument.RowOf(place), SheetDocument.ColumnOf(place)) : "";
        #endregion

        #region ---- replacing ----
        // Rewrites the blocks from the first hit's to the last hit's, each from its end back so its hits stay where they are.
        internal static void Replace(RichTextDocument document, UndoStack? undo, FindResult result, ReadOnlySpan<int> hits, string replacement)
        {
            FindHit[] replaced = new FindHit[hits.Length];
            for (int i = 0; i < hits.Length; i++) replaced[i] = result.hits[hits[i]];

            int first = replaced[0].piece;
            int last = replaced[^1].piece;
            int block = first;
            int next = 0;
            List<BlockSnapshot> before = Snapshot(document, first, last);
            document.ChangeBlocks(first, last, changed =>
            {
                int from = next;
                while (next < replaced.Length && replaced[next].piece == block) next++;
                block++;
                if (next > from) Replace(changed.run, replaced.AsSpan(from, next - from), result.query, replacement);
            });
            undo?.Push(new BlockStateEdit(document, first, before, Snapshot(document, first, last)));
        }

        private static List<BlockSnapshot> Snapshot(RichTextDocument document, int first, int last)
        {
            List<NoteBlock> blocks = document.Blocks();
            List<BlockSnapshot> snapshots = new List<BlockSnapshot>(last - first + 1);
            for (int b = first; b <= last; b++) snapshots.Add(blocks[b].Snapshot());
            return snapshots;
        }

        // The new text goes in after a hit's first character and so takes its look.
        private static void Replace(TextRunData run, ReadOnlySpan<FindHit> hits, TextQuery query, string replacement)
        {
            string[] filled = query.Replacements(run.text, hits, replacement);
            for (int i = hits.Length - 1; i >= 0; i--)
            {
                int start = hits[i].start;
                run.InsertText(start + 1, filled[i]);
                run.RemoveText(start + 1 + filled[i].Length, hits[i].length - 1);
                run.RemoveText(start, 1);
            }
        }

        // Each layer's cells are one edit. With no history the cells are only written, which any thread may do.
        internal static void Replace(SheetDocument document, UndoStack? undo, FindResult result, ReadOnlySpan<int> hits, string replacement)
        {
            List<(SheetPage page, SheetLayer layer, List<(int, int, string?, string?)> cells)> edits = new List<(SheetPage, SheetLayer, List<(int, int, string?, string?)>)>(2);
            for (int i = 0; i < hits.Length;)
            {
                int first = i;
                int index = result.hits[hits[i]].piece;
                while (i < hits.Length && result.hits[hits[i]].piece == index) i++;

                FindPiece piece = result.pieces[index];
                if (piece.IsFixed) continue;

                SheetPage page = (SheetPage)piece.holder;
                int row = SheetDocument.RowOf(piece.place);
                int column = SheetDocument.ColumnOf(piece.place);
                SheetLayer? layer = page.layers.FindLast(l => l.visible && l.cells.ContainsKey(piece.place));
                if (layer == null) continue;

                string after = result.Replaced(hits[first..i], replacement);
                if (undo == null)
                {
                    layer.Set(row, column, after);
                    continue;
                }

                int at = edits.FindIndex(edit => edit.layer == layer);
                if (at < 0)
                {
                    at = edits.Count;
                    edits.Add((page, layer, new List<(int, int, string?, string?)>()));
                }
                edits[at].cells.Add((row, column, layer.Get(row, column), after.Length == 0 ? null : after));
            }

            foreach ((SheetPage page, SheetLayer layer, List<(int, int, string?, string?)> cells) in edits)
            {
                SheetCellEdit edit = new SheetCellEdit(document, page, layer, cells);
                edit.Redo();
                undo!.Push(edit);
            }
        }

        // The tickets are one edit and each category another. No category is left without a name.
        internal static void Replace(PlannerDocument document, UndoStack? undo, FindResult result, ReadOnlySpan<int> hits, string replacement)
        {
            List<(PlannerTicket ticket, PlannerTicket before, PlannerTicket after)> tickets = new List<(PlannerTicket, PlannerTicket, PlannerTicket)>();
            List<IEditRecord> edits = new List<IEditRecord>();
            for (int i = 0; i < hits.Length;)
            {
                int first = i;
                int index = result.hits[hits[i]].piece;
                while (i < hits.Length && result.hits[hits[i]].piece == index) i++;

                FindPiece piece = result.pieces[index];
                string changed = result.Replaced(hits[first..i], replacement);
                if (piece.holder is PlannerCategory category)
                {
                    if (!string.IsNullOrWhiteSpace(changed)) edits.Add(new PlannerCategoryEdit(document, category, (category.name, category.colorHex), (changed, category.colorHex)));
                    continue;
                }

                PlannerTicket ticket = (PlannerTicket)piece.holder;
                if (tickets.Count == 0 || !ReferenceEquals(tickets[^1].ticket, ticket)) tickets.Add((ticket, ticket.Clone(), ticket.Clone()));
                PlannerTicket after = tickets[^1].after;
                if ((piece.place & 1) == 1) after.description = changed;
                else after.name = changed;
            }
            if (tickets.Count > 0) edits.Add(new PlannerTicketEdit(document, tickets));

            for (int i = 0; i < edits.Count; i++)
            {
                edits[i].Redo();
                undo?.Push(edits[i]);
            }
        }
        #endregion
    }
}
