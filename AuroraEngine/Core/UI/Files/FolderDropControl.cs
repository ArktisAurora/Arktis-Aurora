using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Files
{
    // A folder that takes a dragged file row. Its child named "FolderDrop.Offer" shows while a drop would move the file.
    [A_XSDType("FolderDrop", "UI")]
    public sealed class FolderDropControl : OverlayControl
    {
        private const string offerName = "FolderDrop.Offer";

        // the browser whose root folder it stands for; null in a row, which stands for its own folder
        public FileBrowserControl? browser
        {
            get => rootBrowser;
            set
            {
                rootBrowser = value;
                if (value != null) value.top = this;
            }
        }

        private FileBrowserControl? rootBrowser;
        private bool isOffered;

        internal void ShowOffer(bool isShown) => FindByName(offerName).hidden = !isShown;

        // A row leaves dragged files to its browser.
        public override bool DraggingOverStart(Control dragged, Vector2 point)
        {
            if (dragged is DroppedFilesControl files)
                files.isMoving = isOffered = browser != null && browser.CanTakeAny(files.paths, browser.RootFolder);
            else isOffered = TryTake(dragged, out _, out _, out _);
            if (isOffered) ShowOffer(true);
            return isOffered;
        }

        public override bool DraggingOver(Control dragged, Vector2 point) => isOffered;

        public override bool DraggingOverEnd(Control dragged)
        {
            if (!isOffered) return false;

            isOffered = false;
            ShowOffer(false);
            if (dragged is DroppedFilesControl files) files.isMoving = false;
            return true;
        }

        public override bool FinishDrag(Control dragged, Vector2 point)
        {
            if (dragged is DroppedFilesControl files) return browser != null && browser.TakeInto(files, browser.RootFolder);
            if (!TryTake(dragged, out FileBrowserControl into, out string path, out string folder)) return false;

            Engine.Post(() => { if (!into.destroyed) into.Take(path, folder); });
            return true;
        }

        // The dragged file and the folder it would go in; false when this folder does not take it.
        private bool TryTake(Control dragged, out FileBrowserControl into, out string path, out string folder)
        {
            into = (browser ?? FileBrowserControl.Of(this))!;
            path = folder = "";
            if (into == null || dragged is not FileRowControl || !ItemList.TryItem(dragged, out FileItem file)) return false;

            if (browser != null) folder = browser.RootFolder;
            else if (ItemList.TryItem(this, out FileItem own)) folder = own.file.path;
            path = file.file.path;
            return folder.Length > 0 && into.CanTake(path, folder);
        }
    }
}
