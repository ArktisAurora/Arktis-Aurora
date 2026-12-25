using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.Core.UI.Sheets;

namespace ArctisAurora.Core.UI.Search
{
    // The one copy of a file its editors share, whatever its kind. Main thread.
    internal readonly struct OpenCopy
    {
        internal readonly string path;
        internal readonly UndoStack undo;
        private readonly object document;
        private readonly DocumentEditSession? session;

        private OpenCopy(string path, UndoStack undo, object document, DocumentEditSession? session = null)
        {
            this.path = path;
            this.undo = undo;
            this.document = document;
            this.session = session;
        }

        internal static OpenCopy? Find(string path)
        {
            if (NoteSessions.Find(path) is DocumentEditSession note) return new OpenCopy(path, note.undo, note.document, note);
            if (SheetBook.Loaded(path) is SheetDocument sheet && (sheet.unsaved || TabViewControl.FindOpenDocument(path, out _) != null)) return new OpenCopy(path, sheet.undo, sheet);
            return PlannerBook.Find(path) is PlannerDocument planner ? new OpenCopy(path, planner.undo, planner) : null;
        }

        internal bool canChange => document is not RichTextDocument { readOnly: true };

        // Edits waiting for the user to save them; a note saves its own.
        internal bool isUnsaved => document is SheetDocument { unsaved: true } or PlannerDocument { unsaved: true };

        internal FindPiece[] Pieces() => document is SheetDocument sheet ? DocumentPieces.Of(sheet, true) : DocumentPieces.Of(document);

        internal void Replace(FindResult result, ReadOnlySpan<int> hits, string replacement) => Replace(document, undo, result, hits, replacement);

        // With no history, in a document no editor has, from any thread.
        internal static void Replace(object document, UndoStack? undo, FindResult result, ReadOnlySpan<int> hits, string replacement)
        {
            if (document is RichTextDocument note) DocumentPieces.Replace(note, undo, result, hits, replacement);
            else if (document is SheetDocument sheet) DocumentPieces.Replace(sheet, undo, result, hits, replacement);
            else DocumentPieces.Replace((PlannerDocument)document, undo, result, hits, replacement);
        }

        // Writes the copy to its file, unless it held edits the user has not saved. Null then, else the file's bytes.
        internal byte[]? Save(bool wasUnsaved)
        {
            if (wasUnsaved) return null;

            if (session != null)
            {
                if (session.isDirty) session.Save();
            }
            else if (document is SheetDocument sheet)
            {
                if (sheet.unsaved) sheet.Save(path);
                sheet.unsaved = false;
            }
            else if (document is PlannerDocument planner)
            {
                if (planner.unsaved) planner.Save(path);
                planner.unsaved = false;
            }
            return DocumentPieces.ReadBytes(path);
        }

        internal void MarkEdited()
        {
            session?.MarkDirty();
            if (document is SheetDocument sheet) sheet.unsaved = true;
            else if (document is PlannerDocument planner) planner.unsaved = true;
        }

        // Puts a file's content in the place of an open document's.
        internal static void Put(object document, byte[] bytes, string path)
        {
            object from = DocumentPieces.Parse(bytes, path);
            if (document is RichTextDocument note) note.ReplaceAll((RichTextDocument)from);
            else if (document is SheetDocument sheet) sheet.ReplaceAll((SheetDocument)from);
            else ((PlannerDocument)document).ReplaceAll((PlannerDocument)from);
        }

        // Has a sheet only formulas read take on what was just written to its file.
        internal static void Written(string path, byte[] bytes)
        {
            if (SheetBook.Loaded(path) is not SheetDocument sheet) return;

            sheet.undo.Clear();
            Put(sheet, bytes, path);
        }

        // Writes a document no editor has to its file, as an editor's save does.
        internal static void Write(object document, string path)
        {
            if (document is SheetDocument sheet) sheet.Save(path);
            else if (document is PlannerDocument planner) planner.Save(path);
            else
            {
                RichTextDocument note = (RichTextDocument)document;
                note.created ??= RichTextDocument.Stamp(File.GetCreationTime(path));
                note.modified = SettingsRegistry.Get<DocumentSettings>().stampModified ? RichTextDocument.Stamp(DateTime.Now) : null;
                note.Save(path);
            }
        }
    }
}
