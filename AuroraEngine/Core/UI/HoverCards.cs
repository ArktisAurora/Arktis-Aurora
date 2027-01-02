using ArctisAurora.Core.UI.Menus;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI
{
    // Opens the card of whatever the pointer rests on, one at a time in the whole app.
    public static class HoverCards
    {
        // what the pointer is on, which part of it, and where it was
        private static Control? resting;
        private static int part;
        private static LayoutRect box;

        // its card, waiting or open, and whether a press, a scroll or a key put it away
        private static HoverCardControl? card;
        private static bool isDismissed;

        // the kind of card the pointer last left open, and when
        private static Type? leftKind;
        private static double leftAt;

        // The card on screen, null while none is.
        public static HoverCardControl? Shown => card is { destroyed: false, IsOpen: true } ? card : null;

        internal static void Tick()
        {
            if (card is { destroyed: true }) card = null;

            Control? on = null;
            HoverCardControl? offered = null;
            int place = 0;
            RenderWindow? window = UIEngine.hovering == null ? null : UIEngine.WindowOf(UIEngine.hovering);
            if (window?.ui.uiRoot is WindowRoot root)
            {
                Vector2 point = root.ToDesignSpace(window.mousePos, window.os.windowSize);
                for (on = UIEngine.hovering; on != null; on = on.parent as Control)
                {
                    offered = on.CardAt(point, out place);
                    if (offered != null) break;
                }
            }

            bool isNew = !ReferenceEquals(on, resting) || place != part;
            if (isNew)
            {
                isDismissed = false;
                resting = on;
                part = place;
            }

            InputHandler input = InputHandler.instance;
            if (input.keyTracker.FirstPressed() != null || window != null && window.scrollDelta != Vector2.Zero) isDismissed = true;
            bool isBlocked = isDismissed || ContextMenus.IsOpen || UIEngine.dragging != null || input.IsKeyDown(Keys.MouseLeft);
            if (offered == null || isBlocked)
            {
                Leave(!isBlocked);
                return;
            }

            LayoutRect now = on!.arrangedRect;
            bool hasMoved = !isNew && (now.x != box.x || now.y != box.y);
            box = now;
            if (hasMoved) Leave(false);
            if (isNew || card == null)
            {
                bool swaps = isNew && Swaps(offered);
                if (!ReferenceEquals(card, offered)) Leave(true);
                card = offered;
                card.Rest(on, place, swaps);
            }
            card.Advance();
        }

        // A card of the same kind is open, or was a moment ago.
        private static bool Swaps(HoverCardControl offered)
        {
            if (card is { IsSwappable: true }) return card.GetType() == offered.GetType();
            return leftKind == offered.GetType() && Engine.totalTime - leftAt < offered.swapWithin;
        }

        private static void Leave(bool isRemembered)
        {
            if (card == null) return;

            if (isRemembered && card.IsSwappable)
            {
                leftKind = card.GetType();
                leftAt = Engine.totalTime;
            }
            card.Leave();
            card = null;
        }
    }
}
