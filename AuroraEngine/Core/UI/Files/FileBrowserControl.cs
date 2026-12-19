using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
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

        // Posted, because it can fill the list the click is still in.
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
