using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI
{
    // Which notification a dispatch carries. Every phase walks the same way — from the control under
    // the pointer up through its parents until one consumes it.
    public enum PointerPhase
    {
        Enter,
        Exit,
        Move,
        Press,
        Release,
        Tap,
        Scroll
    }

    // One pointer notification. target is the control that was actually under the pointer, so an
    // ancestor handling a bubbled event still knows what was hit.
    public struct PointerEvent
    {
        public const int leftButton = 0;
        public const int rightButton = 1;
        public const int middleButton = 2;

        public Control target;
        public Vector2 point;
        public Vector2 delta;
        public int button;
        public int tapCount;
        public int pointerId;
        public PointerKind kind;
    }
}
