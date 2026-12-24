using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.UI.Search;
using ArctisAurora.EngineWork;
using System.Diagnostics;

namespace ArctisAurora.Core.Editing
{
    // One action's steps in several files: undone or redone in one of them, it is in all. A file edited since is left as it
    // is; one that is closed is put back on disk, and gets its step back when it opens. Main thread.
    internal sealed class LinkedStep
    {
        private sealed class Part
        {
            internal string path = "";

            // the file before and after the action; null while its editor holds more than its file does
            internal byte[]? before;
            internal byte[]? after;
        }

        private static readonly LogChannel Log = LogChannel.For("Search");

        // steps kept for files that are opened later, and the time a frame has for writing closed files
        private const int mostKept = 20;
        private const double frameMs = 3.0;

        private static readonly List<LinkedStep> kept = new List<LinkedStep>(mostKept);
        private static readonly HashSet<string> keptPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Queue<(LinkedStep step, Part part, bool isUndo)> closed = new Queue<(LinkedStep, Part, bool)>();
        private static bool isWriting;

        // Raised once a step was undone (true) or redone everywhere, with how many files it was and the names of those left.
        internal static event Action<bool, int, List<string>>? settled;

        private readonly string label;
        private readonly List<Part> parts = new List<Part>(4);
        private bool isUndone;
        private bool isFollowing;

        // what the undo or redo now under way did so far
        private int changed;
        private List<string> left = new List<string>();
        private int waiting;

        internal LinkedStep(string label) => this.label = label;

        internal int fileCount => parts.Count;

        internal void Add(string path, byte[]? before, byte[]? after) => parts.Add(new Part { path = path, before = before, after = after });

        // Has files opened from now on get this step back.
        internal void Keep()
        {
            if (parts.Count == 0) return;
            if (kept.Count == mostKept) kept.RemoveAt(0);
            kept.Add(this);
            keptPaths.Clear();
            for (int i = 0; i < kept.Count; i++)
                for (int p = 0; p < kept[i].parts.Count; p++) keptPaths.Add(kept[i].parts[p].path);
        }

        #region ---- undoing ----
        // Does in every other file what was just done in one.
        internal void Follow(LinkedEdit from, bool isUndo)
        {
            if (isFollowing) return;

            isFollowing = true;
            isUndone = isUndo;
            changed = 1;
            left = new List<string>();
            waiting = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (part.path == from.path) Engine.Post(() => Settle(part, isUndo));
                else if (OpenCopy.Find(part.path) is OpenCopy copy) Follow(part, copy, isUndo);
                else
                {
                    closed.Enqueue((this, part, isUndo));
                    waiting++;
                }
            }
            isFollowing = false;

            if (waiting == 0) Finish(isUndo);
            else if (!isWriting)
            {
                isWriting = true;
                Engine.Post(WriteClosed);
            }
        }

        private void Follow(Part part, in OpenCopy copy, bool isUndo)
        {
            if (!Holds(isUndo ? copy.undo.last : copy.undo.next))
            {
                left.Add(NameOf(part.path));
                return;
            }

            bool wasUnsaved = copy.isUnsaved;
            if (isUndo) copy.undo.Undo();
            else copy.undo.Redo();
            copy.MarkEdited();
            Remember(part, Save(in copy, wasUnsaved), isUndo);
            changed++;
        }

        private bool Holds(EditStep? step)
        {
            if (step == null) return false;
            for (int i = 0; i < step.records.Count; i++)
                if (step.records[i] is LinkedEdit edit && ReferenceEquals(edit.step, this)) return true;
            return false;
        }

        // The file the undo was asked in, once its own editor is through with it.
        private static void Settle(Part part, bool isUndo)
        {
            if (OpenCopy.Find(part.path) is OpenCopy copy) Remember(part, Save(in copy, copy.isUnsaved), isUndo);
        }

        private static byte[]? Save(in OpenCopy copy, bool wasUnsaved)
        {
            try
            {
                return copy.Save(wasUnsaved);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"'{copy.path}' could not be saved: {e.Message}");
                return null;
            }
        }

        private static void Remember(Part part, byte[]? bytes, bool isUndo)
        {
            if (isUndo) part.before = bytes;
            else part.after = bytes;
        }

        // Puts closed files back, a few each frame.
        private static void WriteClosed()
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (closed.Count > 0 && clock.Elapsed.TotalMilliseconds < frameMs)
            {
                (LinkedStep step, Part part, bool isUndo) = closed.Dequeue();
                if (Write(part, isUndo)) step.changed++;
                else step.left.Add(NameOf(part.path));
                if (--step.waiting == 0) step.Finish(isUndo);
            }

            isWriting = closed.Count > 0;
            if (isWriting) Task.Delay(1).ContinueWith(_ => Engine.Post(WriteClosed));
        }

        private static bool Write(Part part, bool isUndo)
        {
            byte[]? now = isUndo ? part.after : part.before;
            byte[]? wanted = isUndo ? part.before : part.after;
            if (now == null || wanted == null || OpenCopy.Find(part.path) != null || !File.Exists(part.path)) return false;
            try
            {
                byte[] disk = DocumentPieces.ReadBytes(part.path);
                if (disk.AsSpan().SequenceEqual(wanted)) return true;
                if (!disk.AsSpan().SequenceEqual(now)) return false;

                File.WriteAllBytes(part.path, wanted);
                OpenCopy.Written(part.path, wanted);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"'{part.path}' could not be put back: {e.Message}");
                return false;
            }
        }

        private void Finish(bool isUndo) => settled?.Invoke(isUndo, changed, left);

        private static string NameOf(string path) => UI.Notes.LinksPanelControl.NameOf(path);
        #endregion

        #region ---- opening ----
        // Gives a file that was just opened the steps made in it while it was closed, as far as it is still what they left.
        internal static void Adopt(string path, UndoStack undo, object document)
        {
            if (kept.Count == 0 || undo.CanUndo || undo.CanRedo || !keptPaths.Contains(path)) return;

            byte[] disk = DocumentPieces.ReadBytes(path);
            List<EditStep> past = new List<EditStep>(2);
            byte[] at = disk;
            for (int i = kept.Count - 1; i >= 0; i--)
            {
                if (kept[i].isUndone || kept[i].PartOf(path) is not Part part) continue;
                if (part.before == null || part.after == null || !part.after.AsSpan().SequenceEqual(at)) break;

                past.Add(kept[i].StepIn(part, document));
                at = part.before;
            }
            past.Reverse();

            List<EditStep> future = new List<EditStep>(2);
            at = disk;
            for (int i = 0; i < kept.Count; i++)
            {
                if (!kept[i].isUndone || kept[i].PartOf(path) is not Part part) continue;
                if (part.before == null || part.after == null || !part.before.AsSpan().SequenceEqual(at)) break;

                future.Add(kept[i].StepIn(part, document));
                at = part.after;
            }
            future.Reverse();
            undo.Adopt(past, future);
        }

        private Part? PartOf(string path)
        {
            for (int i = 0; i < parts.Count; i++)
                if (string.Equals(parts[i].path, path, StringComparison.OrdinalIgnoreCase)) return parts[i];
            return null;
        }

        private EditStep StepIn(Part part, object document)
        {
            EditStep step = new EditStep(label);
            step.records.Add(new ContentEdit(document, part.path, part.before!, part.after!));
            step.records.Add(new LinkedEdit(this, part.path));
            return step;
        }
        #endregion
    }

    // Stands in one file's step for the same step in the others.
    internal sealed class LinkedEdit : IEditRecord
    {
        internal readonly LinkedStep step;
        internal readonly string path;

        internal LinkedEdit(LinkedStep step, string path)
        {
            this.step = step;
            this.path = path;
        }

        public void Undo() => step.Follow(this, true);

        public void Redo() => step.Follow(this, false);
    }

    // A document's whole content before and after, as its file's bytes.
    internal sealed class ContentEdit : IEditRecord
    {
        private readonly object document;
        private readonly string path;
        private readonly byte[] before;
        private readonly byte[] after;

        internal ContentEdit(object document, string path, byte[] before, byte[] after)
        {
            this.document = document;
            this.path = path;
            this.before = before;
            this.after = after;
        }

        public void Undo() => OpenCopy.Put(document, before, path);

        public void Redo() => OpenCopy.Put(document, after, path);
    }
}
