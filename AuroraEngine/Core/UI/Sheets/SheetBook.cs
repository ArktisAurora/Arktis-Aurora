using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Search;

namespace ArctisAurora.Core.UI.Sheets
{
    // Every sheet the vault has loaded, one copy per file, and the formula graph across them.
    public static class SheetBook
    {
        public static readonly SheetCalc calc = new SheetCalc();

        // vault lookups from the file asking, null when unknown; set by the host
        public static Func<string?, string, string?>? findSheet;
        public static Func<string?, IEnumerable<string>>? vaultSheets;
        public static Func<string?, IEnumerable<string>>? vaultNotes;
        public static Func<string?, string, bool>? vaultMissing;
        public static Func<string?, string, string, string?>? vaultPart;
        public static Func<string?, IEnumerable<string>>? referencingVaults;
        public static Func<string?, string, string?>? filePrefix;

        // the document whose cells were written, or null when only values may have moved
        public static event Action<SheetDocument?>? changed;

        private static readonly Dictionary<string, SheetDocument> documents = new Dictionary<string, SheetDocument>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<SheetPage, SheetDocument> owners = new Dictionary<SheetPage, SheetDocument>();

        // documents shown for a moment, which reach no other file
        private static readonly HashSet<SheetDocument> visiting = new HashSet<SheetDocument>();

        // encrypted files found locked, with the length and write time they had then
        private static readonly Dictionary<string, (long length, DateTime written)> lockedSeen = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);

        // The loaded copy of a file, loading it on first use.
        public static SheetDocument Get(string path, PasswordKey? key = null)
        {
            path = Path.GetFullPath(path);
            if (documents.TryGetValue(path, out SheetDocument? document))
            {
                if (!document.unsaved) LinkedStep.Adopt(path, document.undo, document);
                return document;
            }

            document = SheetDocument.Load(path, key);
            lockedSeen.Remove(path);
            documents[path] = document;
            Register(document);
            LinkedStep.Adopt(path, document.undo, document);
            return document;
        }

        // The loaded copy of a file; null when it is not loaded.
        public static SheetDocument? Loaded(string path) => documents.TryGetValue(Path.GetFullPath(path), out SheetDocument? document) ? document : null;

        // Has a document's formulas worked out where they are shown, loading no file they read; it is not to change meanwhile.
        public static void Visit(SheetDocument document)
        {
            visiting.Add(document);
            foreach (SheetPage page in document.pages)
                owners[page] = document;
            calc.Visit(document);
        }

        public static void Leave(SheetDocument document)
        {
            if (!visiting.Remove(document)) return;

            foreach (SheetPage page in document.pages)
                owners.Remove(page);
            calc.Leave(document);
        }

        // A document the graph should know, with or without a file; again after pages are added.
        public static void Register(SheetDocument document)
        {
            foreach (SheetPage page in document.pages)
                owners[page] = document;
            calc.Add(document);
        }

        public static SheetDocument? OwnerOf(SheetPage page) => owners.TryGetValue(page, out SheetDocument? document) ? document : null;

        // The file a loaded document was read from; null for one with no file, empty for a visiting one.
        public static string? PathOf(SheetDocument? document)
        {
            if (document != null && visiting.Contains(document)) return "";
            foreach ((string path, SheetDocument loaded) in documents)
                if (ReferenceEquals(loaded, document)) return path;
            return null;
        }

        // A reference's file part, or null when nothing in home's vault answers to it.
        public static SheetDocument? Resolve(string? home, string file)
        {
            if (home?.Length == 0) return null;
            string? path = findSheet?.Invoke(home, file);
            if (path == null || !File.Exists(path)) return null;
            path = Path.GetFullPath(path);
            if (!documents.ContainsKey(path) && KnownLocked(path)) return null;
            try
            {
                return Get(path);
            }
            catch (LockedFileException)
            {
                SeenLocked(path);
                return null;
            }
        }

        // A reference's file that is encrypted and not loaded.
        public static bool IsLocked(string? home, string file)
        {
            if (home?.Length == 0) return false;
            string? path = findSheet?.Invoke(home, file);
            if (path == null) return false;
            path = Path.GetFullPath(path);
            if (documents.ContainsKey(path)) return false;
            if (KnownLocked(path)) return true;
            if (!EncryptedFile.IsEncrypted(path)) return false;
            SeenLocked(path);
            return true;
        }

        // Whether a path is still the locked file it was last seen as: a stat, never an open. A key to hand drops the entry.
        private static bool KnownLocked(string path)
        {
            if (!lockedSeen.TryGetValue(path, out (long length, DateTime written) seen)) return false;
            FileInfo info = new FileInfo(path);
            if (!FileKeys.Has(path) && info.Exists && info.Length == seen.length && info.LastWriteTimeUtc == seen.written) return true;
            lockedSeen.Remove(path);
            return false;
        }

        private static void SeenLocked(string path)
        {
            FileInfo info = new FileInfo(path);
            if (info.Exists) lockedSeen[path] = (info.Length, info.LastWriteTimeUtc);
        }

        // Cells written by an edit, an undo or a redo.
        public static void Changed(SheetDocument document, SheetPage page, IEnumerable<(int row, int column)> cells)
        {
            calc.Changed(page, cells);
            changed?.Invoke(document);
        }

        // Pages or layers of a document were added, removed or shown.
        public static void Restructured(SheetDocument document)
        {
            List<SheetPage> gone = new List<SheetPage>();
            foreach ((SheetPage page, SheetDocument owner) in owners)
                if (ReferenceEquals(owner, document) && !document.pages.Contains(page)) gone.Add(page);
            foreach (SheetPage page in gone)
                owners.Remove(page);
            foreach (SheetPage page in document.pages)
                owners[page] = document;

            calc.RecalcAll();
            changed?.Invoke(document);
        }

        // Rewrites every reference to a page of this document, loaded, on disk or in notes; the page is already renamed.
        public static void PageRenamed(SheetDocument document, string oldName, string newName)
        {
            string? home = null;
            foreach ((string path, SheetDocument loaded) in documents)
                if (ReferenceEquals(loaded, document)) home = path;

            Func<string?, string, string?> RenameIn(SheetDocument owner, string? ownerPath) => (file, page) =>
                page.Equals(oldName, StringComparison.OrdinalIgnoreCase)
                && (file == null ? ReferenceEquals(owner, document) : home != null && Points(ownerPath, file, home))
                    ? newName : null;

            RewritePages(document, RenameIn(document, home));
            foreach ((string path, SheetDocument other) in documents)
            {
                if (ReferenceEquals(other, document) || other.isCsv || !RewritePages(other, RenameIn(other, path))) continue;
                if (TabViewControl.FindOpenDocument(path, out _) == null) other.Save(path);
                changed?.Invoke(other);
            }

            if (home != null)
            {
                foreach (string file in Linked(home, vaultSheets))
                {
                    string path = Path.GetFullPath(file);
                    if (documents.ContainsKey(path) || !File.Exists(path)) continue;
                    RewriteOnDisk(path, other => RewritePages(other, RenameIn(other, path)));
                }
                SheetLinks.PageRenamed(home, oldName, newName, Linked(home, vaultNotes));
            }

            calc.RecalcAll();
            changed?.Invoke(document);
        }

        // Rewrites every reference to cells of a page whose rows or columns moved, loaded, on disk or in notes; the page is already shifted.
        public static void Shifted(SheetDocument document, SheetPage shifted, bool column, int at, int count)
        {
            string? home = null;
            foreach ((string path, SheetDocument loaded) in documents)
                if (ReferenceEquals(loaded, document)) home = path;

            Func<SheetPage, string, string> ShiftIn(SheetDocument owner, string? ownerPath) => (formulaPage, raw) => SheetFormula.ShiftCells(raw,
                (file, page) => IsOn(document, shifted, home, owner, ownerPath, formulaPage, file, page), column, at, count);

            RewriteFormulas(document, ShiftIn(document, home));
            foreach ((string path, SheetDocument other) in documents)
            {
                if (ReferenceEquals(other, document) || other.isCsv || !RewriteFormulas(other, ShiftIn(other, path))) continue;
                if (TabViewControl.FindOpenDocument(path, out _) == null) other.Save(path);
                changed?.Invoke(other);
            }

            if (home != null)
            {
                foreach (string file in Linked(home, vaultSheets))
                {
                    string path = Path.GetFullPath(file);
                    if (documents.ContainsKey(path) || !File.Exists(path)) continue;
                    RewriteOnDisk(path, other => RewriteFormulas(other, ShiftIn(other, path)));
                }
                SheetLinks.Shifted(home, shifted.name, column, at, count, Linked(home, vaultNotes));
            }

            calc.RecalcAll();
            changed?.Invoke(document);
        }

        // Whether a formula on a page of owner means target, a page of the document at home, by a file part and page as it writes them.
        private static bool IsOn(SheetDocument document, SheetPage target, string? home, SheetDocument owner, string? ownerPath,
            SheetPage formulaPage, string? file, string? page) =>
            file != null ? home != null && Points(ownerPath, file, home) && page!.Equals(target.name, StringComparison.OrdinalIgnoreCase)
            : page == null ? ReferenceEquals(formulaPage, target)
            : ReferenceEquals(owner, document) && page.Equals(target.name, StringComparison.OrdinalIgnoreCase);

        // Rewrites a document's own formulas for rows or columns of a page about to be deleted; before gets each as it was.
        internal static void RewriteDeleted(SheetDocument document, SheetPage deleted, bool column, int at, int count,
            List<(SheetLayer layer, long key, string raw)> before)
        {
            string? home = PathOf(document);
            foreach (SheetPage page in document.pages)
                foreach (SheetLayer layer in page.layers)
                    foreach ((long key, SheetCell cell) in layer.cells)
                    {
                        if (!SheetFormula.IsFormula(cell.raw)) continue;
                        string rewritten = SheetFormula.DeleteCells(cell.raw,
                            (file, name) => IsOn(document, deleted, home, document, home, page, file, name), column, at, count);
                        if (rewritten == cell.raw) continue;
                        before.Add((layer, key, cell.raw));
                        cell.raw = rewritten;
                    }
        }

        // Rewrites every other sheet and note that reads rows or columns just deleted, as one step with the document's own;
        // what goes in its history, null when no other file changed.
        internal static LinkedEdit? DeletedElsewhere(SheetDocument document, SheetPage deleted, bool column, int at, int count, string label)
        {
            string? home = PathOf(document);
            if (string.IsNullOrEmpty(home)) return null;

            Func<SheetPage, string, string> DeleteIn(SheetDocument owner, string ownerPath) => (formulaPage, raw) => SheetFormula.DeleteCells(raw,
                (file, page) => IsOn(document, deleted, home, owner, ownerPath, formulaPage, file, page), column, at, count);

            LinkedStep step = new LinkedStep(label);
            step.Add(home, null, null);
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string path, SheetDocument other) in new List<KeyValuePair<string, SheetDocument>>(documents))
            {
                seen.Add(path);
                if (ReferenceEquals(other, document) || other.isCsv) continue;
                if (OpenCopy.Find(path) is OpenCopy copy) RewriteOpen(in copy, other, DeleteIn(other, path), step, label);
                else if (RewriteFormulas(other, DeleteIn(other, path))) SaveIn(step, other, path);
            }

            foreach (string file in Linked(home, vaultSheets))
            {
                string path = Path.GetFullPath(file);
                if (!seen.Add(path) || !File.Exists(path)) continue;
                if (EncryptedFile.IsEncrypted(path))
                {
                    RewriteOnDisk(path, other => RewriteFormulas(other, DeleteIn(other, path)));
                    continue;
                }
                SheetDocument closed = SheetDocument.Load(path);
                if (RewriteFormulas(closed, DeleteIn(closed, path))) SaveIn(step, closed, path);
            }
            SheetLinks.Deleted(home, deleted.name, column, at, count, Linked(home, vaultNotes), step, label);
            if (step.fileCount == 1) return null;

            step.Keep();
            calc.RecalcAll();
            RaiseAll();
            return new LinkedEdit(step, home);
        }

        // Rewrites a sheet its editors share, as a step of its own history.
        private static void RewriteOpen(in OpenCopy copy, SheetDocument document, Func<SheetPage, string, string> rewrite, LinkedStep step, string label)
        {
            List<SheetCellEdit> edits = new List<SheetCellEdit>();
            foreach (SheetPage page in document.pages)
                foreach (SheetLayer layer in page.layers)
                {
                    List<(int, int, string?, string?)> cells = new List<(int, int, string?, string?)>();
                    foreach ((long key, SheetCell cell) in layer.cells)
                    {
                        if (!SheetFormula.IsFormula(cell.raw)) continue;
                        string rewritten = rewrite(page, cell.raw);
                        if (rewritten != cell.raw) cells.Add((SheetDocument.RowOf(key), SheetDocument.ColumnOf(key), cell.raw, rewritten));
                    }
                    if (cells.Count > 0) edits.Add(new SheetCellEdit(document, page, layer, cells));
                }
            if (edits.Count == 0) return;

            bool wasUnsaved = copy.isUnsaved;
            byte[]? before = copy.Save(wasUnsaved);
            using (copy.undo.Begin(label))
            {
                foreach (SheetCellEdit edit in edits)
                {
                    edit.Redo();
                    copy.undo.Push(edit);
                }
                copy.undo.Push(new LinkedEdit(step, copy.path));
            }
            copy.MarkEdited();
            step.Add(copy.path, before, copy.Save(wasUnsaved));
        }

        // Saves a rewritten sheet no editor has; an encrypted one's step keeps no content to put back.
        private static void SaveIn(LinkedStep step, SheetDocument document, string path)
        {
            byte[]? before = document.encryption == null ? DocumentPieces.ReadBytes(path) : null;
            document.Save(path);
            step.Add(path, before, before == null ? null : DocumentPieces.ReadBytes(path));
        }

        private static bool RewritePages(SheetDocument document, Func<string?, string, string?> rename) =>
            RewriteFormulas(document, raw => SheetFormula.RenamePage(raw, rename));

        #region ---- vault ----
        // A sheet now exists that references may have been waiting for.
        public static void Created()
        {
            calc.RecalcAll();
            RaiseAll();
        }

        public static void Deleted(string path)
        {
            path = Path.GetFullPath(path);
            lockedSeen.Remove(path);
            if (documents.Remove(path, out SheetDocument? document)) Unregister(document);
            calc.RecalcAll();
            RaiseAll();
        }

        public static void Unregister(SheetDocument document)
        {
            foreach (SheetPage page in document.pages)
                owners.Remove(page);
            calc.Remove(document);
        }

        // Rekeys the file and rewrites every reference to it, loaded or on disk; a CSV renamed to a CSV renames its page too.
        // follow answers for a moved file's references as in NoteLinks.Renamed.
        public static void Renamed(string oldPath, string newPath, IEnumerable<string> vaultSheets, Func<string, string, string?>? follow = null)
        {
            oldPath = Path.GetFullPath(oldPath);
            newPath = Path.GetFullPath(newPath);
            string oldName = BaseName(oldPath);
            string newName = BaseName(newPath);
            bool pageFollows = SheetCsv.IsCsv(oldPath) && SheetCsv.IsCsv(newPath);
            lockedSeen.Remove(oldPath);

            if (documents.Remove(oldPath, out SheetDocument? moved))
            {
                moved.name = newName;
                moved.isCsv = SheetCsv.IsCsv(newPath);
                if (pageFollows) moved.pages[0].name = newName;
                documents[newPath] = moved;
            }

            string NewPage(string page) => pageFollows && page.Equals(oldName, StringComparison.OrdinalIgnoreCase) ? newName : page;
            Func<string, string> RenameIn(SheetDocument owner, string ownerPath) => raw => SheetFormula.RenamePrefix(raw, (file, page) =>
                file != null && follow != null ? (follow(ownerPath, file) is string followed ? (followed, NewPage(page)) : null)
                : file != null ? (Points(ownerPath, file, oldPath) ? (Renamed(file, oldPath, newPath), NewPage(page)) : null)
                : ReferenceEquals(owner, moved) ? (null, NewPage(page)) : null);

            foreach ((string path, SheetDocument document) in documents)
            {
                if (document.isCsv && !ReferenceEquals(document, moved) || !RewriteFormulas(document, RenameIn(document, path))) continue;
                if (TabViewControl.FindOpenDocument(path, out _) == null) document.Save(path);
                changed?.Invoke(document);
            }

            foreach (string file in vaultSheets)
            {
                string path = Path.GetFullPath(file);
                if (documents.ContainsKey(path) || !File.Exists(path)) continue;
                RewriteOnDisk(path, document => RewriteFormulas(document, RenameIn(document, path)));
            }

            calc.RecalcAll();
            RaiseAll();
        }

        // Drops every loaded sheet; for a vault switch.
        public static void Clear()
        {
            documents.Clear();
            owners.Clear();
            lockedSeen.Clear();
            calc.Clear();
        }

        // A sheet on disk loaded, rewritten and saved; an encrypted one once its password is given, or the loaded copy if it opened meanwhile.
        private static void RewriteOnDisk(string path, Func<SheetDocument, bool> rewrite)
        {
            SheetDocument document;
            try
            {
                document = SheetDocument.Load(path);
            }
            catch (LockedFileException)
            {
                UnlockPrompts.Ask(path, "Update references in", key =>
                {
                    if (documents.TryGetValue(path, out SheetDocument? loaded))
                    {
                        if (!rewrite(loaded)) return;
                        if (TabViewControl.FindOpenDocument(path, out _) == null) loaded.Save(path);
                        changed?.Invoke(loaded);
                        return;
                    }
                    SheetDocument unlocked = SheetDocument.Load(path, key);
                    if (rewrite(unlocked)) unlocked.Save(path);
                });
                return;
            }
            if (rewrite(document)) document.Save(path);
        }

        private static bool RewriteFormulas(SheetDocument document, Func<string, string> rewrite) =>
            RewriteFormulas(document, (_, raw) => rewrite(raw));

        private static bool RewriteFormulas(SheetDocument document, Func<SheetPage, string, string> rewrite)
        {
            bool any = false;
            foreach (SheetPage page in document.pages)
                foreach (SheetLayer layer in page.layers)
                    foreach (SheetCell cell in layer.cells.Values)
                    {
                        if (!SheetFormula.IsFormula(cell.raw)) continue;
                        string rewritten = rewrite(page, cell.raw);
                        if (rewritten == cell.raw) continue;
                        cell.raw = rewritten;
                        any = true;
                    }
            return any;
        }

        // Whether a file part, written in the file at home, names the file at target: in home's vault, or the one its alias names.
        internal static bool Points(string? home, string file, string target) =>
            vaultPart == null ? Names(file, target) : vaultPart(home, file, target) is string rest && Names(rest, target);

        // The home vault's files from list, then those of every open vault that references it.
        public static IEnumerable<string> Linked(string? home, Func<string?, IEnumerable<string>>? list) =>
            new[] { home }.Concat(referencingVaults?.Invoke(home) ?? Enumerable.Empty<string>())
                .SelectMany(from => list?.Invoke(from) ?? Enumerable.Empty<string>());

        // The file part a file at destination writes for the sheet at source: its name, behind "@Alias/" across vaults.
        public static string FilePart(string? destination, string source) => (filePrefix?.Invoke(destination, source) ?? "") + FileName(source);

        // A file part names a path when it is the file's name or the end of its path, as vault links resolve.
        public static bool Names(string file, string path)
        {
            string name = file.Trim().Replace('\\', '/');
            string target = path.Replace('\\', '/');
            if (SheetCsv.IsCsv(target) || SheetCsv.IsCsv(name))
                return SheetCsv.IsCsv(target) && target.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase);

            if (name.EndsWith(SheetDocument.extension, StringComparison.OrdinalIgnoreCase))
                name = name[..^SheetDocument.extension.Length];
            return target[..^SheetDocument.extension.Length].EndsWith("/" + name, StringComparison.OrdinalIgnoreCase);
        }

        // The file part naming newPath where it named oldPath, keeping any folder it gave and whether it wrote an extension.
        internal static string Renamed(string file, string oldPath, string newPath)
        {
            string trimmed = file.Trim();
            string extension = SheetCsv.IsCsv(trimmed) ? SheetCsv.extension
                : trimmed.EndsWith(SheetDocument.extension, StringComparison.OrdinalIgnoreCase) ? SheetDocument.extension
                : "";
            string folder = trimmed[..(trimmed.Length - extension.Length - BaseName(oldPath).Length)];
            string written = SheetCsv.IsCsv(newPath) ? SheetCsv.extension : extension.Length == 0 ? "" : SheetDocument.extension;
            return folder + BaseName(newPath) + written;
        }

        // A reference's file part for a path: a sheet's name without ".sheet.axml", a CSV's with ".csv".
        internal static string FileName(string path) =>
            SheetCsv.IsCsv(path) ? Path.GetFileName(path) : BaseName(path);

        internal static string BaseName(string path) =>
            Path.GetFileName(path)[..^(SheetCsv.IsCsv(path) ? SheetCsv.extension : SheetDocument.extension).Length];

        private static void RaiseAll() => changed?.Invoke(null);
        #endregion
    }
}
