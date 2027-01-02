using ArctisAurora.Core.Animation;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI
{
    [A_XSDType("CardSide", "UI")]
    public enum CardSide
    {
        Under, Right
    }

    // What opens beside a control the pointer rests on. Takes no room where it sits in the tree, and is drawn over the
    // window and let through by the pointer.
    [A_XSDType("HoverCard", "UI", isAbstract: true)]
    public abstract class HoverCardControl : ContainerControl
    {
        [A_XSDElementProperty("Delay", "UI", "How long in seconds the pointer rests before the card shows.")]
        public float delay;
        [A_XSDElementProperty("SwapWithin", "UI", "How long in seconds after one card closed the next of its kind shows at once.")]
        public float swapWithin;
        [A_XSDElementProperty("Gap", "UI", "Space in pixels between the control and the card.")]
        public float gap;
        [A_XSDElementProperty("Drop", "UI", "How far in pixels the card starts past the control's upper or left edge.")]
        public float drop;

        // Whether any of it shows, and whether the next of its kind takes its place at once.
        public abstract bool IsOpen { get; }
        protected internal virtual bool IsSwappable => IsOpen;

        // when something of it shows next, in the engine's seconds
        protected virtual double Due => double.PositiveInfinity;

        // the control it belongs to
        protected Control? owner;

        #region ---- resting ----
        // The pointer came to rest on a part of a control. The card may still be open from the part before.
        internal void Rest(Control on, int part, bool swaps)
        {
            owner = on;
            OnRest(on, part, swaps);
            InvalidateLayout();
        }

        // Shows what is due and asks for the frame the next thing is due in.
        internal void Advance()
        {
            if (Engine.totalTime >= Due) OnDue();
            double next = Due;
            if (next < double.PositiveInfinity) WorkScheduler.RequestFrameAt(next + 0.001);
        }

        // The pointer left, or the card was put away.
        internal void Leave()
        {
            OnLeave();
            owner = null;
        }

        protected abstract void OnRest(Control on, int part, bool swaps);
        protected abstract void OnDue();
        protected abstract void OnLeave();
        #endregion

        #region ---- showing ----
        protected void Open(RevealControl piece)
        {
            if (!piece.hidden) return;

            Raised = true;
            piece.Show();
            Animations.Play(piece, "card-open", false);
            InvalidateLayout();
        }

        protected void Shut(RevealControl piece)
        {
            if (piece.hidden) return;

            Animations.StopAll(piece);
            piece.reveal = 0f;
            piece.Hide();
            if (!IsOpen) Raised = false;
            InvalidateLayout();
        }
        #endregion

        #region ---- layout ----
        protected virtual CardSide Side => CardSide.Right;

        // The room it takes once it is fully open, and its pieces inside that room.
        protected abstract Vector2 MeasureCard(Vector2 window);
        protected abstract void ArrangeCard(LayoutRect card);

        private Vector2 cardSize;

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            cardSize = IsOpen && UIEngine.WindowOf(this)?.ui.uiRoot is WindowRoot root ? MeasureCard(root.arrangedRect.size) : Vector2.Zero;
            arrange.desired = Vector2.Zero;
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return Vector2.Zero;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            if (owner is not { destroyed: false } || !IsOpen || UIEngine.WindowOf(this)?.ui.uiRoot is not WindowRoot root)
            {
                WriteArranged(new LayoutRect(finalRect.x, finalRect.y, 0f, 0f));
                SetFlag(ArrangeFlags.ArrangeDirty, false);
                return;
            }

            LayoutRect card = Beside(owner.arrangedRect, root.arrangedRect);
            WriteArranged(card);
            ClipRect = root.ClipRect;
            ArrangeCard(card);
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }

        // On its side of the control, on the opposite one when the window ends too soon, and inside the window.
        private LayoutRect Beside(LayoutRect box, LayoutRect window)
        {
            float x;
            float y;
            if (Side == CardSide.Right)
            {
                x = box.Right + gap;
                if (x + cardSize.X > window.Right && box.x - window.x > window.Right - box.Right) x = box.x - gap - cardSize.X;
                y = MathF.Min(box.y + drop, window.Bottom - drop - cardSize.Y);
            }
            else
            {
                x = MathF.Min(box.x + drop, window.Right - drop - cardSize.X);
                y = box.Bottom + gap;
                if (y + cardSize.Y > window.Bottom && box.y - window.y > window.Bottom - box.Bottom) y = box.y - gap - cardSize.Y;
            }
            x = MathF.Max(window.x, MathF.Min(x, window.Right - cardSize.X));
            y = MathF.Max(window.y, MathF.Min(y, window.Bottom - cardSize.Y));
            return new LayoutRect(x, y, cardSize.X, cardSize.Y);
        }
        #endregion
    }
}
