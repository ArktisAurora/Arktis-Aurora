using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.UI.Files
{
    // A scrolling list over a FileObject tree. Its document holds a "Rows" stack with a <Template> per kind of
    // row, each with a button named "Row" and an <EditableLabel> named "FileName"; a derivative decides which
    // entries become rows and what pressing one does.
    public abstract class FileBrowserControl : ScrollableControl
    {
        // the rows shown, in order
        protected readonly List<FileItem> listed = new List<FileItem>(64);

        // Vault, project folder or whatever else the derivative lists.
        protected FileObject? root;

        // the highlighted entry
        private string? currentPath;

        // entries made, removed or renamed on disk, rebuilt once the burst settles
        private FileSystemWatcher? watcher;
        private readonly Timer settle;
        private const int settleMs = 200;

        private ContainerControl Rows => (ContainerControl)FindByName("Rows");

        protected abstract string RootPath { get; }

        protected abstract void PopulateRows();

        protected abstract void Activate(FileObject file);

        // Files a row is built for. Folders are the derivative's business.
        protected virtual bool Accepts(FileObject file) => true;

        protected virtual bool AcceptsFolder(FileObject folder) => true;

        protected virtual string DisplayName(FileObject file) => file.name;

        // The icon ahead of a row's name and the role it paints with.
        protected abstract (string icon, PaletteRole role) RowIcon(FileObject file);

        // What a committed rename does. Nothing by default — a browser that cannot rename says so by
        // not offering the entry.
        protected virtual void Rename(FileObject file, string newName) { }

        // The menu a row offers.
        protected virtual string? RowContextMenu(FileObject file) => null;

        #region ---- dragging ----
        internal string RootFolder => RootPath;

        // Whether a file's row can be dragged.
        protected internal virtual bool CanDrag(FileObject file) => false;

        // The card resting on a file's row opens; null for none. Asked every frame.
        protected internal virtual HoverCardControl? CardFor(FileRowControl row) => null;

        // What dropping a file on a pane does, as ITabSource.Offer says it, and doing it.
        protected internal virtual string Offer(FileObject file, TabViewControl pane, ref SplitViewControl.SplitEdge? edge) => "";
        protected internal virtual void Drop(FileObject file, TabViewControl pane, SplitViewControl.SplitEdge? edge) { }

        // Whether a file can be moved into a folder this browser lists, and moving it there.
        protected internal virtual bool CanTake(string path, string folder) => false;
        protected internal virtual void Take(string path, string folder) { }

        // Moves files from another program into a folder; isShown says the folder was lit before the drop.
        protected internal virtual void TakeDropped(string[] paths, string folder, bool isShown)
        {
            for (int i = 0; i < paths.Length; i++) Take(paths[i], folder);
        }

        // what stands for the root folder, set by it
        internal FolderDropControl? top;

        // the row dragged files are over, and the folder lit for it
        private int overRow = noRow;
        private FolderDropControl? lit;
        private const int noRow = -2;

        public override bool DraggingOverStart(Control dragged, Vector2 point) => DraggingOver(dragged, point);

        // Dragged files are over a row's folder, or the root folder off the rows.
        public override bool DraggingOver(Control dragged, Vector2 point)
        {
            if (dragged is not DroppedFilesControl files) return false;

            int row = RowAt(point);
            if (row == overRow) return lit != null;

            Unlight(files);
            overRow = row;
            string folder = FolderOf(row);
            lit = CanTakeAny(files.paths, folder) ? DropOf(folder) : null;
            lit?.ShowOffer(true);
            files.isMoving = lit != null;
            return lit != null;
        }

        public override bool DraggingOverEnd(Control dragged)
        {
            if (dragged is DroppedFilesControl files) Unlight(files);
            return false;
        }

        public override bool FinishDrag(Control dragged, Vector2 point) =>
            dragged is DroppedFilesControl files && TakeInto(files, FolderOf(RowAt(point)));

        internal bool TakeInto(DroppedFilesControl files, string folder)
        {
            if (!CanTakeAny(files.paths, folder)) return false;

            string[] paths = files.paths;
            bool isShown = files.isShown;
            Engine.Post(() => { if (!destroyed) TakeDropped(paths, folder, isShown); });
            return true;
        }

        internal bool CanTakeAny(string[] paths, string folder)
        {
            for (int i = 0; i < paths.Length; i++)
                if (CanTake(paths[i], folder)) return true;

            return false;
        }

        private void Unlight(DroppedFilesControl files)
        {
            lit?.ShowOffer(false);
            lit = null;
            overRow = noRow;
            files.isMoving = false;
        }

        // The row at a point; -1 off the rows.
        private int RowAt(Vector2 point)
        {
            for (int i = 0; i < listed.Count; i++)
                if (((Control)Rows.children[i]).arrangedRect.Contains(point)) return i;

            return -1;
        }

        // A folder's own path, the folder a file is in, or the root folder.
        private string FolderOf(int row)
        {
            if (row < 0) return RootPath;

            FileObject file = listed[row].file;
            return file.type == FileObject.FileType.Directory ? file.path : Path.GetDirectoryName(file.path)!;
        }

        private FolderDropControl? DropOf(string folder)
        {
            int row = RowOf(folder);
            if (row < 0) return top;

            Control? c = ButtonAt(row);
            while (c != null && c is not FolderDropControl) c = c.parent as Control;
            return c as FolderDropControl;
        }

        // The browser a row is in.
        internal static FileBrowserControl? Of(Control row)
        {
            for (Control? c = row; c != null; c = c.parent as Control)
                if (c is FileBrowserControl browser) return browser;

            return null;
        }
        #endregion

        // Turns one entry's name into a field, in place.
        protected void BeginRename(FileObject file)
        {
            int row = RowOf(file.path);
            if (row >= 0) ((EditableLabelControl)Rows.children[row].FindByName("FileName")).BeginEdit(name => Rename(file, name));
        }

        public FileBrowserControl()
        {
            settle = new Timer(_ => Engine.Post(() => { if (!destroyed) Rebuild(); }));
        }

        public override void OnDestroy()
        {
            lock (settle)
            {
                watcher?.Dispose();
                watcher = null;
                settle.Dispose();
            }
            base.OnDestroy();
        }

        // Re-reads the root folder; an entry still there keeps its row.
        public void Rebuild()
        {
            string path = RootPath;
            Watch(path);
            root = Directory.Exists(path) ? new FileObject(path) : null;

            listed.Clear();
            if (root != null) PopulateRows();
            ShowRows();
        }

        // Points the watcher at the root, which a vault switch moves.
        private void Watch(string path)
        {
            if (watcher?.Path == path) return;

            lock (settle)
            {
                watcher?.Dispose();
                watcher = null;
                if (!Directory.Exists(path)) return;

                watcher = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                };
                watcher.Created += OnDiskChanged;
                watcher.Deleted += OnDiskChanged;
                watcher.Renamed += OnDiskChanged;
                watcher.EnableRaisingEvents = true;
            }
        }

        private void OnDiskChanged(object sender, FileSystemEventArgs e)
        {
            lock (settle)
                if (watcher != null) settle.Change(settleMs, Timeout.Infinite);
        }

        #region ---- rows ----
        protected void AddRow(FileObject file, int depth, bool isOpen, bool isTurning)
        {
            (string icon, PaletteRole role) = RowIcon(file);
            listed.Add(new FileItem(file, DisplayName(file), depth, icon, role, RowContextMenu(file))
            {
                isOpen = isOpen,
                isTurning = isTurning,
                isCurrent = IsCurrent(file)
            });
        }

        protected void ShowRows() => Rows.Fill<FileItem>(CollectionsMarshal.AsSpan(listed));

        // Where an entry is on the list; -1 when it has no row.
        protected int RowOf(string path)
        {
            for (int i = 0; i < listed.Count; i++)
                if (listed[i].file.path == path) return i;

            return -1;
        }

        // A listed row's button.
        protected Control ButtonAt(int row) => (Control)Rows.children[row].FindByName("Row");

        // Highlights the row for path, or none.
        public void SetCurrent(string? path)
        {
            if (string.Equals(currentPath, path, StringComparison.OrdinalIgnoreCase)) return;
            currentPath = path;

            for (int i = 0; i < listed.Count; i++)
                listed[i] = listed[i] with { isCurrent = IsCurrent(listed[i].file) };
            ShowRows();
        }

        private bool IsCurrent(FileObject file) => string.Equals(file.path, currentPath, StringComparison.OrdinalIgnoreCase);

        [A_XSDActionDependency("Files.OpenRow", "UI", "Opens the file whose row was clicked, or opens or closes the folder")]
        public static void OpenRow()
        {
            if (!ItemList.TryItem(UIEngine.pressTarget, out FileItem item)) return;

            for (Control? c = UIEngine.pressTarget; c != null; c = c.parent as Control)
                if (c is FileBrowserControl browser)
                {
                    Engine.Post(() => { if (!browser.destroyed) browser.Press(item.file); });
                    return;
                }
        }

        protected virtual void Press(FileObject file) => Activate(file);
        #endregion
    }
}
