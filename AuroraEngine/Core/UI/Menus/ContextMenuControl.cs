using ArctisAurora.Core.Animation;
using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI.Menus
{
    // What a menu panel shows for one entry.
    public readonly struct MenuItem : IListItem
    {
        // its place among the entries
        private readonly int index;

        public readonly string text;
        public readonly bool isLine;
        public readonly bool isContent;
        public readonly bool isSubmenu;
        public readonly bool isField;
        public readonly bool isCheck;
        public readonly bool isChoices;
        public readonly bool isTitle;
        public readonly bool isCentered;

        // the keys that do the same, empty for none
        public readonly string keys;
        public bool hasKeys => keys.Length > 0 && !isCentered;

        public object Key => index;

        internal MenuItem(ContextMenuEntry entry, int index, bool isCentered)
        {
            this.index = index;
            this.isCentered = isCentered;
            isLine = entry is ContextMenuLine;
            isContent = entry is ContextMenuContent;
            isSubmenu = entry is ContextMenuSubmenu;
            isField = entry is ContextMenuField;
            isCheck = entry is ContextMenuCheck;
            isChoices = entry is ContextMenuChoices;
            isTitle = entry is ContextMenuTitle;
            keys = entry is ContextMenuButton { action: Action action } ? ExplanationControl.KeysOf(action) : "";
            text = entry switch
            {
                ContextMenuSubmenu submenu => submenu.text,
                ContextMenuButton button => button.text,
                ContextMenuField field => field.text,
                ContextMenuCheck check => check.text,
                ContextMenuTitle title => title.text,
                _ => ""
            };
        }
    }

    // One panel of an open context menu, built from its entries.
    [A_XSDType("MenuPanel", "UI")]
    public sealed class ContextMenuControl : StackPanelControl
    {
        // placement — position is in the origin window's design space, even when hosted in its own
        public int depth;
        public Vector2 position;
        public RenderWindow? window;
        public Row? opener;

        // whether keys walk its rows, and what walks them once they are in it
        internal readonly bool isWalked = true;
        internal KeyWalker? walker;

        // 0 hidden above its anchor, 1 fully slid out
        [A_Animatable(typeof(ArrangeData), nameof(ArrangeData.reveal), LayoutChange.Arrange)]
        public float reveal
        {
            get => arrange.reveal;
            set
            {
                arrange.reveal = value;
                InvalidateArrange();
            }
        }

        public ContextMenuControl(List<ContextMenuEntry> entries, int depth, bool isCentered = false)
        {
            this.depth = depth;
            ControlParts.Build(this);

            MenuItem[] shown = new MenuItem[entries.Count];
            for (int i = 0; i < shown.Length; i++) shown[i] = new MenuItem(entries[i], i, isCentered);
            Fill<MenuItem>(shown);

            for (int i = 0; i < shown.Length; i++)
            {
                if (children[i] is Row row) row.entry = entries[i];
                else if (children[i] is MenuFieldControl field) field.Attach(entries[i]);
                else if (children[i] is MenuChoicesControl choices) choices.Attach((ContextMenuChoices)entries[i]);
                else if (entries[i] is ContextMenuContent hosted)
                {
                    children[i].AddChild(hosted.content);
                    isWalked &= hosted.isWalked;
                }
            }
        }

        // Reads every row's value again, but not into a box being typed in.
        internal void Reflect()
        {
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] is MenuFieldControl field) field.Reflect();
                else if (children[i] is MenuChoicesControl choices) choices.Reflect();
            }
        }

        // The panel a control sits in.
        internal static ContextMenuControl? Of(Control? control)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (c is ContextMenuControl panel) return panel;

            return null;
        }

        // At its own position and size, whatever box the root offers, slid up by the unrevealed part and cut at its anchor.
        protected override void ArrangeCore(LayoutRect finalRect)
        {
            Vector2 at = window != null ? Vector2.Zero : position;
            float offset = DesiredSize.Y * (1f - Math.Clamp(reveal, 0f, 1f));
            base.ArrangeCore(new LayoutRect(at.X, at.Y - offset, DesiredSize.X, DesiredSize.Y));
            ClipSubtree(this, new LayoutRect(at.X, at.Y, DesiredSize.X, DesiredSize.Y - offset));
        }

        // A button or submenu entry: its caption at its HorizontalPos, and a second child flush right.
        [A_XSDType("MenuRow", "UI")]
        public sealed class Row : ButtonControl
        {
            [A_XSDElementProperty("Spacing", "UI", "Least space between the caption and the child at the right end, in pixels.")]
            public float spacing;

            public ContextMenuEntry entry { get; internal set; } = null!;

            public override bool takesActiveControl => false;

            protected internal override void TakeByKey()
            {
                if (entry is ContextMenuSubmenu) ContextMenus.EnterSubmenu(this);
                else base.TakeByKey();
            }

            public override void AddChild(Entity entity)
            {
                children.Add(entity);
                entity.parent = this;
                MarkTreeOrderDirty();
                InvalidateLayout();
            }

            protected override Vector2 MeasureCore(Vector2 availableSize)
            {
                Control? arrow = children.Count > 1 ? (Control)children[1] : null;
                Vector2 c = ((Control)children[0]).Measure(availableSize);
                Vector2 a = arrow?.Measure(availableSize) ?? Vector2.Zero;

                float w = c.X + (arrow != null ? spacing + a.X : 0f) + padding.totalHorizontal;
                float h = MathF.Max(c.Y, a.Y) + padding.totalVertical;

                arrange.desired = new Vector2(w, h);
                SetFlag(ArrangeFlags.MeasureDirty, false);
                return arrange.desired;
            }

            protected override void ArrangeCore(LayoutRect finalRect)
            {
                WriteArranged(finalRect);
                LayoutRect inner = finalRect.Shrink(padding);

                Control caption = (Control)children[0];
                Vector2 c = caption.DesiredSize;
                caption.Arrange(new LayoutRect(inner.x + (inner.width - c.X) * caption.horizontalPosition, inner.y + (inner.height - c.Y) * 0.5f, c.X, c.Y));

                if (children.Count > 1)
                {
                    Control arrow = (Control)children[1];
                    Vector2 a = arrow.DesiredSize;
                    arrow.Arrange(new LayoutRect(inner.x + inner.width - a.X, inner.y + (inner.height - a.Y) * 0.5f, a.X, a.Y));
                }
                SetFlag(ArrangeFlags.ArrangeDirty, false);
            }

            public override bool OnPointerEnter(PointerEvent e)
            {
                base.OnPointerEnter(e);
                ContextMenus.Entered((ContextMenuControl)parent, this);
                return true;
            }

            public override bool OnPointerRelease(PointerEvent e)
            {
                base.OnPointerRelease(e);
                ContextMenus.Clicked(this);
                return true;
            }
        }
    }
}
