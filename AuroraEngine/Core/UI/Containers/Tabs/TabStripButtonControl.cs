using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers.Tabs
{
    // The button for one tab in a TabView's strip. It carries the item it stands for, because a
    // drop is resolved by whatever the pointer is over and that control has no other way to learn
    // which tab arrived.
    [A_XSDType("Tab", "UI")]
    public sealed class TabStripButtonControl : ButtonControl
    {
        [A_XSDElementProperty("DragDistance", "UI", "How far in pixels a held pointer travels before the tab is dragged.")]
        public float dragDistance;

        internal TabItemControl item = null!;
        internal TabViewControl owner = null!;

        // False until the pointer has travelled far enough that this is a drag and not a sloppy
        // click, so a drop is refused.
        internal bool dragging { get; private set; }

        // press state
        private bool armed;
        private Vector2 grab;

        // Its explanation is the tab's full name, and the folder its file is in.
        public override bool OnPointerEnter(PointerEvent e)
        {
            string? folder = Path.GetFileName(Path.GetDirectoryName(TabViewControl.FileEditorOf(item)?.path));
            explanation = string.IsNullOrEmpty(folder) ? item.header : $"{item.header}, in {folder}";
            return base.OnPointerEnter(e);
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            grab = e.point;
            armed = true;
            dragging = false;
            return base.OnPointerPress(e);
        }

        // The drag is claimed past the threshold rather than on the press, because a live drag
        // swallows the release that activates the tab.
        public override bool OnPointerMove(PointerEvent e)
        {
            if (armed)
            {
                if (!InputHandler.instance.IsKeyDown(Keys.MouseLeft)) armed = false;
                else if ((e.point - grab).Length() >= dragDistance)
                {
                    armed = false;
                    dragging = true;
                    StartDrag();
                    DragGhost.Show(this);
                }
            }
            return base.OnPointerMove(e);
        }

        public override bool OnPointerRelease(PointerEvent e)
        {
            armed = false;
            base.OnPointerRelease(e);
            if (e.button == PointerEvent.leftButton) owner.SetActive(item);
            return true;
        }

        public override bool OnMiddleClick()
        {
            if (item.closable) owner.CloseTab(item);
            return true;
        }

        // A double tap renames in place when the caption can be edited.
        public override bool OnPointerTap(PointerEvent e)
        {
            if (e.tapCount != 2 || children[0] is not EditableLabelControl caption) return base.OnPointerTap(e);

            Action<string>? rename = item.onRename;
            if (rename != null) caption.BeginEdit(rename);
            return true;
        }

        // A drag ends without a release, so the activation a click would have made happens here. The
        // tab that moved to another view is no longer ours and SetActive drops it.
        public override void OnDragStop(bool accepted)
        {
            DragGhost.Hide();
            dragging = false;
            owner.SetActive(item);
            base.OnDragStop(accepted);
        }

        #region ---- layout ----
        // the symbol before the caption, when the tab has one and shows it
        private Control? Symbol => children.Count > 2 && children[2] is Control { hidden: false } symbol ? symbol : null;

        // caption first, close button second, a symbol third
        public override void AddChild(Entity entity)
        {
            children.Add(entity);
            entity.parent = this;
            MarkTreeOrderDirty();
            InvalidateLayout();
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            float w = preferredWidth > 0 ? preferredWidth : availableSize.X;
            float h = preferredHeight > 0 ? preferredHeight : availableSize.Y;
            Vector2 inner = new Vector2(MathF.Max(0, w - padding.totalHorizontal), MathF.Max(0, h - padding.totalVertical));

            Control caption = (Control)children[0];
            Control close = (Control)children[1];
            float closeWidth = close.hidden ? 0f : close.Measure(inner).X;
            float symbolWidth = Symbol is Control symbol ? symbol.Measure(inner).X + symbol.margin.totalHorizontal : 0f;
            caption.Measure(new Vector2(MathF.Max(0, inner.X - closeWidth - symbolWidth - caption.margin.totalHorizontal),
                MathF.Max(0, inner.Y - caption.margin.totalVertical)));

            arrange.desired = new Vector2(w, h);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            LayoutRect inner = finalRect.Shrink(padding);

            Control caption = (Control)children[0];
            Control close = (Control)children[1];
            float closeWidth = 0f;
            if (!close.hidden)
            {
                closeWidth = close.DesiredSize.X;
                float closeHeight = MathF.Min(close.DesiredSize.Y, inner.height);
                close.Arrange(new LayoutRect(inner.Right - closeWidth, inner.y + (inner.height - closeHeight) * 0.5f, closeWidth, closeHeight));
            }

            float symbolWidth = 0f;
            if (Symbol is Control symbol)
            {
                Vector2 size = symbol.DesiredSize;
                symbolWidth = size.X + symbol.margin.totalHorizontal;
                symbol.Arrange(new LayoutRect(inner.x + symbol.margin.left, inner.y + (inner.height - size.Y) * 0.5f, size.X, size.Y));
            }

            LayoutRect area = new LayoutRect(inner.x + symbolWidth, inner.y, MathF.Max(0, inner.width - closeWidth - symbolWidth), inner.height).Shrink(caption.margin);
            caption.Arrange(new LayoutRect(
                area.x + (area.width - caption.DesiredSize.X) * caption.horizontalPosition,
                area.y + (area.height - caption.DesiredSize.Y) * caption.verticalPosition,
                caption.DesiredSize.X, caption.DesiredSize.Y));
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
        #endregion

        // Closes the tab it is in. Its enter and exit bubble, its release does not.
        [A_XSDType("TabClose", "UI")]
        public sealed class CloseButton : ButtonControl
        {
            public override bool OnPointerEnter(PointerEvent e)
            {
                base.OnPointerEnter(e);
                return false;
            }

            public override bool OnPointerExit(PointerEvent e)
            {
                base.OnPointerExit(e);
                return false;
            }

            public override bool OnPointerRelease(PointerEvent e)
            {
                base.OnPointerRelease(e);
                if (e.button == PointerEvent.leftButton && parent is TabStripButtonControl tab) tab.owner.CloseTab(tab.item);
                return true;
            }
        }
    }
}
