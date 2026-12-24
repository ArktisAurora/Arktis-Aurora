using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.EngineWork;
using System.Text.RegularExpressions;

namespace ArctisAurora.Core.UI.Search
{
    // Replaces what a query finds in many files as one step: open ones in the copy their editors share, closed ones on disk.
    // Closed files are read and changed on a worker and written on the main thread.
    internal sealed class FileReplace
    {
        private static readonly LogChannel Log = LogChannel.For("Search");

        internal static bool isRunning { get; private set; }

        private readonly TextQuery query;
        private readonly string replacement;
        private readonly VaultHit? only;
        private readonly Action<FileReplace> done;
        private readonly LinkedStep step = new LinkedStep("Replace");

        // what was done: hits replaced, hits that are never replaced, files that could not be changed
        internal int replaced { get; private set; }
        internal int left { get; private set; }
        internal readonly List<string> leftIn = new List<string>();
        internal readonly List<string> failed = new List<string>();
        internal int fileCount => step.fileCount;

        private FileReplace(TextQuery query, string replacement, VaultHit? only, Action<FileReplace> done)
        {
            this.query = query;
            this.replacement = replacement;
            this.only = only;
            this.done = done;
        }

        // Replaces every hit in the files, or only one of them. Main thread; done runs there too.
        internal static void Start(TextQuery query, string replacement, string[] paths, VaultHit? only, Action<FileReplace> done)
        {
            if (isRunning) return;

            isRunning = true;
            FileReplace replace = new FileReplace(query, replacement, only, done);
            List<string> closed = new List<string>(paths.Length);
            for (int i = 0; i < paths.Length; i++)
                if (OpenCopy.Find(paths[i]) is OpenCopy copy) replace.InOpen(in copy);
                else closed.Add(paths[i]);

            if (closed.Count == 0) replace.Finish();
            else Task.Run(() => replace.InClosed(closed));
        }

        private void Finish()
        {
            isRunning = false;
            step.Keep();
            done(this);
        }

        // The hits to replace, those that never are counted as left; null when there are none.
        private int[]? Chosen(FindResult result, string path)
        {
            if (only is VaultHit one)
                return one.IndexIn(result) is int index and >= 0 && !result.pieces[result.hits[index].piece].IsFixed ? new int[] { index } : null;

            int[] every = new int[result.hits.Length];
            int count = 0;
            for (int i = 0; i < every.Length; i++)
                if (!result.pieces[result.hits[i].piece].IsFixed) every[count++] = i;

            if (count < every.Length)
            {
                left += every.Length - count;
                leftIn.Add(LinksPanelControl.NameOf(path));
            }
            return count == 0 ? null : every.AsSpan(0, count).ToArray();
        }

        private void Fail(string path, string why)
        {
            Log.Warn($"nothing was replaced in '{path}': {why}");
            failed.Add(LinksPanelControl.NameOf(path));
        }

        #region ---- open files ----
        private void InOpen(in OpenCopy copy)
        {
            if (!copy.canChange)
            {
                Fail(copy.path, "it is read only");
                return;
            }
            try
            {
                bool wasUnsaved = copy.isUnsaved;
                FindResult result = DocumentScan.Once((FindPiece[])copy.Pieces().Clone(), query);
                if (Chosen(result, copy.path) is not int[] hits) return;

                byte[]? before = copy.Save(wasUnsaved);
                using (copy.undo.Begin("Replace"))
                {
                    copy.Replace(result, hits, replacement);
                    copy.undo.Push(new LinkedEdit(step, copy.path));
                }
                copy.MarkEdited();
                replaced += hits.Length;
                step.Add(copy.path, before, copy.Save(wasUnsaved));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
            {
                Fail(copy.path, e.Message);
            }
        }
        #endregion

        #region ---- closed files ----
        // Changes one file after another, each written before the next is begun.
        private void InClosed(List<string> paths)
        {
            using ManualResetEventSlim isWritten = new ManualResetEventSlim();
            for (int i = 0; i < paths.Count; i++)
            {
                string path = paths[i];
                byte[] before = Array.Empty<byte>();
                object? document = null;
                int[]? hits = null;
                string? why = null;
                try
                {
                    before = DocumentPieces.ReadBytes(path);
                    if (!DocumentPieces.IsSealed(before)) (document, hits) = Changed(before, path);
                }
                catch (Exception e)
                {
                    why = e.Message;
                }

                isWritten.Reset();
                Engine.Post(() =>
                {
                    if (why != null) Fail(path, why);
                    else if (hits != null) Write(path, before, document!, hits.Length);
                    isWritten.Set();
                });
                isWritten.Wait();
            }
            Engine.Post(Finish);
        }

        private (object document, int[]? hits) Changed(byte[] bytes, string path)
        {
            object document = DocumentPieces.Parse(bytes, path);
            FindResult result = DocumentScan.Once(DocumentPieces.Of(document), query);
            int[]? hits = document is Document.RichTextDocument { readOnly: true } ? throw new IOException("it is read only") : Chosen(result, path);
            if (hits != null) OpenCopy.Replace(document, null, result, hits, replacement);
            return (document, hits);
        }

        // A file opened or changed since it was read is replaced in as it is now.
        private void Write(string path, byte[] before, object document, int hitCount)
        {
            if (OpenCopy.Find(path) is OpenCopy copy)
            {
                InOpen(in copy);
                return;
            }
            try
            {
                if (!DocumentPieces.ReadBytes(path).AsSpan().SequenceEqual(before))
                {
                    before = DocumentPieces.ReadBytes(path);
                    (document, int[]? hits) = Changed(before, path);
                    if (hits == null) return;
                    hitCount = hits.Length;
                }
                OpenCopy.Write(document, path);
                replaced += hitCount;
                byte[] after = DocumentPieces.ReadBytes(path);
                OpenCopy.Written(path, after);
                step.Add(path, before, after);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Fail(path, e.Message);
            }
        }
        #endregion
    }
}
