using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Files
{
    // A file's row in a browser: dragged onto a pane it opens there, onto a folder it moves there.
    [A_XSDType("FileRow", "UI")]
    public sealed class FileRowControl : ButtonControl, ITabSource
    {
        [A_XSDElementProperty("DragDistance", "UI", "How far in pixels a held pointer travels before the row is dragged.")]
        public float dragDistance;

        // press state
        private bool armed;
        private Vector2 grab;

        protected internal override HoverCardControl? CardAt(Vector2 point, out int part)
        {
            part = 0;
            return FileBrowserControl.Of(this)?.CardFor(this) ?? base.CardAt(point, out part);
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            armed = e.button == PointerEvent.leftButton && ItemList.TryItem(this, out FileItem item)
                    && FileBrowserControl.Of(this)?.CanDrag(item.file) == true;
            grab = e.point;
            return base.OnPointerPress(e);
        }

        public override bool OnPointerMove(PointerEvent e)
        {
            if (armed && (e.point - grab).Length() >= dragDistance) Begin();
            return base.OnPointerMove(e);
        }

        // Leaving the row held starts the drag too.
        public override bool OnPointerExit(PointerEvent e)
        {
            bool handled = base.OnPointerExit(e);
            if (armed && !arrangedRect.Contains(e.point)) Begin();
            return handled;
        }

        private void Begin()
        {
            armed = false;
            if (!InputHandler.instance.IsKeyDown(Keys.MouseLeft)) return;

            StartDrag();
            DragGhost.Show(this);
        }

        public override bool OnPointerRelease(PointerEvent e)
        {
            armed = false;
            return base.OnPointerRelease(e);
        }

        public override void OnDragStop(bool accepted)
        {
            DragGhost.Hide();
            base.OnDragStop(accepted);
        }

        public string Offer(TabViewControl pane, ref SplitViewControl.SplitEdge? edge) =>
            ItemList.TryItem(this, out FileItem item) && FileBrowserControl.Of(this) is FileBrowserControl browser
                ? browser.Offer(item.file, pane, ref edge) : "";

        public void Drop(TabViewControl pane, SplitViewControl.SplitEdge? edge)
        {
            if (!ItemList.TryItem(this, out FileItem item) || FileBrowserControl.Of(this) is not FileBrowserControl browser) return;

            Engine.Post(() => { if (!browser.destroyed) browser.Drop(item.file, pane, edge); });
        }
    }
}
