using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using System.Numerics;

namespace ArctisAurora.Core.UI.Files
{
    // A scrolling list of file browsers. Files from another program over the space under them go to the last one's root folder.
    [A_XSDType("FolderList", "UI")]
    public sealed class FolderListControl : ScrollableControl
    {
        // the root folder lit for the space under the list
        private FolderDropControl? lit;

        public override bool DraggingOverStart(Control dragged, Vector2 point) => DraggingOver(dragged, point);

        public override bool DraggingOver(Control dragged, Vector2 point)
        {
            if (dragged is not DroppedFilesControl) return false;

            FolderDropControl? under = TargetAt(point);
            if (under == lit) return lit != null;

            DraggingOverEnd(dragged);
            if (under?.DraggingOverStart(dragged, point) == true) lit = under;
            return lit != null;
        }

        public override bool DraggingOverEnd(Control dragged)
        {
            lit?.DraggingOverEnd(dragged);
            lit = null;
            return false;
        }

        public override bool FinishDrag(Control dragged, Vector2 point) =>
            dragged is DroppedFilesControl && TargetAt(point)?.FinishDrag(dragged, point) == true;

        // The last browser's root folder for a point under the list, else null.
        private FolderDropControl? TargetAt(Vector2 point) =>
            children.Count > 0 && children[0].children.Count > 0 && point.Y > ((Control)children[0].children[^1]).arrangedRect.Bottom
                ? LastBrowser(this)?.top : null;

        private static FileBrowserControl? LastBrowser(Entity entity)
        {
            if (entity is FileBrowserControl browser) return browser;

            for (int i = entity.children.Count - 1; i >= 0; i--)
                if (LastBrowser(entity.children[i]) is FileBrowserControl last) return last;

            return null;
        }
    }
}
