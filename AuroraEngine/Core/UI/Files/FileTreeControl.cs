using ArctisAurora.Core.Animation;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.UI.Containers;

namespace ArctisAurora.Core.UI.Files
{
    // A browser whose folders open in place: a folder row toggles, and only an open folder puts its
    // contents on the list.
    public abstract class FileTreeControl : FileBrowserControl
    {
        // full paths of the open folders, so a rebuild leaves the tree as it was
        private readonly HashSet<string> expanded = new HashSet<string>();

        // the folder whose chevron turns on the next populate, and whether a closed one's rows are still listed
        private string? turning;
        private bool isClosing;

        protected override void PopulateRows()
        {
            isClosing = false;
            AddEntries(root!, 0);
        }

        private void AddEntries(FileObject folder, int depth)
        {
            List<FileObject> children = folder.Children;
            for (int i = 0; i < children.Count; i++)
            {
                FileObject child = children[i];
                bool isFolder = child.type == FileObject.FileType.Directory;
                if (!(isFolder ? AcceptsFolder(child) : Accepts(child))) continue;

                bool isOpen = isFolder && expanded.Contains(child.path);
                AddRow(child, depth, isOpen, child.path == turning);
                if (isOpen) AddEntries(child, depth + 1);
            }
        }

        // Opens a folder without rebuilding, so a caller that is about to rebuild anyway does it once.
        protected void Expand(string path) => expanded.Add(path);

        // The open folders still on disk, relative to the root.
        public string[] OpenFolders()
        {
            int count = 0;
            foreach (string path in expanded)
                if (Directory.Exists(path)) count++;

            string[] folders = new string[count];
            int next = 0;
            foreach (string path in expanded)
                if (next < count && Directory.Exists(path)) folders[next++] = Path.GetRelativePath(RootPath, path);
            return folders;
        }

        // Opens exactly these folders, relative to the root, without rebuilding.
        public void SetOpenFolders(ReadOnlySpan<string> folders)
        {
            expanded.Clear();
            for (int i = 0; i < folders.Length; i++) expanded.Add(Path.Combine(RootPath, folders[i]));
        }

        // Opens the folders down to an entry, and the entry itself when it is one, highlights it and scrolls to it.
        public void Reveal(string path)
        {
            if (Directory.Exists(path)) expanded.Add(path);
            for (int end = CutOf(path); end > RootPath.Length; end = CutOf(path[..end])) expanded.Add(path[..end]);
            SetCurrent(path);
            Rebuild();

            int row = RowOf(path);
            if (row < 0) return;

            UIEngine.ResolveLayout();
            for (Control? c = parent as Control; c != null; c = c.parent as Control)
                if (c is ScrollableControl around)
                {
                    around.ScrollIntoView(ButtonAt(row).arrangedRect);
                    return;
                }
        }

        // Where a path's last part starts, its separator included.
        private static int CutOf(string path) => path.LastIndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);

        protected override void Press(FileObject file)
        {
            if (file.type == FileObject.FileType.Directory) Toggle(file.path);
            else Activate(file);
        }

        private void Toggle(string path)
        {
            if (isClosing) Rebuild();

            if (expanded.Remove(path)) Close(path);
            else Open(path);
        }

        private void Open(string path)
        {
            expanded.Add(path);
            turning = path;
            Rebuild();
            turning = null;

            int row = RowOf(path);
            int end = EndOf(row);
            for (int i = row + 1; i < end; i++)
                Animations.Play(ButtonAt(i), "row-open", false);
        }

        // Shrinks the rows under a folder to nothing, then lists without them.
        private void Close(string path)
        {
            int row = RowOf(path);
            if (row < 0) return;

            listed[row] = listed[row] with { isOpen = false, isTurning = true };
            ShowRows();

            int end = EndOf(row);
            isClosing = end > row + 1;
            for (int i = row + 1; i < end; i++)
                Animations.Play(ButtonAt(i), "row-close", false, i == end - 1 ? Rebuild : null);
        }

        // The row after the last one under a folder's.
        private int EndOf(int row)
        {
            int end = row + 1;
            while (row >= 0 && end < listed.Count && listed[end].depth > listed[row].depth) end++;
            return end;
        }
    }
}
