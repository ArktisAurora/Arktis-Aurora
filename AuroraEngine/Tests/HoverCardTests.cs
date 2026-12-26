using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Tests
{
    // What opens beside a control the pointer rests on.
    internal static class HoverCardTests
    {
        // ticks before a card shows, ticks it is surely open after, and an empty corner of the window
        private const int WaitTicks = 21;
        private const int OpenTicks = 40;
        private static readonly Vector2 nowhere = new Vector2(2f, 2f);

        [A_XSDActionDependency("HoverCards.Rests", "Test")]
        private static IEnumerator<int> Rests(TestContext t)
        {
            (ButtonControl first, _) = ShowTwo(t);
            yield return 4;
            LayoutRect before = first.arrangedRect;

            yield return t.MoveTo(first);
            yield return WaitTicks - 6;
            t.Check(HoverCards.Shown == null, "nothing shows before the pointer has rested long enough");
            yield return OpenTicks;
            ExplanationControl? card = HoverCards.Shown as ExplanationControl;
            t.Check(card?.ShownWords == "One: does the first thing" && !card.SaysCannot && card.ShownKeys == "", $"rested, the explanation shows: {card?.ShownWords}");
            if (card == null) yield break;

            LayoutRect shown = card.arrangedRect;
            t.Check(shown.x == before.x && shown.y == before.Bottom + card.gap && shown.width > 60f && shown.height > 16f, $"under its control: {shown.x}, {shown.y}, {shown.width}, {shown.height}");
            Vector2 middle = new Vector2(shown.x + shown.width / 2f, shown.y + shown.height / 2f);
            Control hit = UIEngine.HitTest(Engine.primary.ui.uiRoot, middle);
            t.Check(!IsInside(hit, card), "and lets the pointer through");
            t.Check(first.arrangedRect.x == before.x && first.arrangedRect.y == before.y, "moving nothing");

            yield return t.MoveTo(Engine.primary, nowhere);
            yield return 2;
            t.Check(HoverCards.Shown == null && !card.Raised, "off the control, it closes");
        }

        [A_XSDActionDependency("HoverCards.Swaps", "Test")]
        private static IEnumerator<int> Swaps(TestContext t)
        {
            (ButtonControl first, ButtonControl second) = ShowTwo(t);
            yield return 4;
            yield return t.MoveTo(first);
            yield return OpenTicks;
            yield return t.MoveTo(second);
            yield return 2;
            t.Check(Words == "Two: does the second thing", $"moved to the next control, its explanation shows at once: {Words}");
            ExplanationControl card = (ExplanationControl)HoverCards.Shown!;
            yield return 2;
            t.Check(card.arrangedRect.x == second.arrangedRect.x, "beside the next control");

            yield return t.MoveTo(Engine.primary, nowhere);
            yield return 8;
            yield return t.MoveTo(first);
            yield return 2;
            t.Check(Words == "One: does the first thing", "back soon enough, it shows at once");
            yield return t.MoveTo(Engine.primary, nowhere);
            yield return 30;
            yield return t.MoveTo(first);
            yield return 6;
            t.Check(HoverCards.Shown == null, "back later, it waits again");
        }

        [A_XSDActionDependency("HoverCards.Closes", "Test")]
        private static IEnumerator<int> Closes(TestContext t)
        {
            (ButtonControl first, ButtonControl second) = ShowTwo(t);
            yield return 4;

            yield return t.MoveTo(first);
            yield return OpenTicks;
            yield return t.Click(first);
            yield return 2;
            t.Check(HoverCards.Shown == null, "a press closes it");
            yield return OpenTicks;
            t.Check(HoverCards.Shown == null, "and it stays closed on the pressed control");
            yield return t.MoveTo(second);
            yield return OpenTicks;
            t.Check(Words == "Two: does the second thing", "until the pointer moves to another");

            yield return t.Key(Keys.F13);
            yield return OpenTicks;
            t.Check(HoverCards.Shown == null, "a key closes it for good");
            yield return t.MoveTo(first);
            yield return OpenTicks;
            t.Check(HoverCards.Shown != null, "the next one opens again");

            yield return t.Scroll(first, new Vector2(0f, -1f));
            yield return OpenTicks;
            t.Check(HoverCards.Shown == null, "a scroll closes it for good");
            yield return t.MoveTo(second);
            yield return OpenTicks;

            List<ContextMenuEntry> entries = new List<ContextMenuEntry>(1) { new ContextMenuButton { text = "Entry" } };
            ContextMenus.Open(entries, second, new Vector2(300f, 300f));
            yield return OpenTicks;
            t.Check(ContextMenus.IsOpen && HoverCards.Shown == null, "a menu closes it, and none opens while the menu is open");
            ContextMenus.Close();
            yield return OpenTicks;
            t.Check(HoverCards.Shown != null, "with the menu gone it opens again");

            second.margin = new Thickness(0f, 0f, 0f, 6f);
            yield return 3;
            t.Check(HoverCards.Shown == null, "its control moving closes it");

            t.Show(new StackPanelControl());
            yield return 4;
            t.Check(HoverCards.Shown == null, "and so does its control going away");
        }

        [A_XSDActionDependency("HoverCards.Place", "Test")]
        private static IEnumerator<int> Place(TestContext t)
        {
            ButtonControl corner = Button("Corner: sits in the last corner of the window");
            corner.horizontalPosition = 1f;
            corner.verticalPosition = 1f;
            ButtonControl left = Button("Left: opens to its right");
            left.explanationSide = CardSide.Right;
            left.horizontalPosition = 0f;
            ButtonControl right = Button("Right: opens to its left, for want of room");
            right.explanationSide = CardSide.Right;
            right.horizontalPosition = 1f;
            OverlayControl ground = new OverlayControl { horizontalAlignment = HorizontalAlignment.Stretch, verticalAlignment = VerticalAlignment.Stretch };
            ground.AddChild(corner);
            ground.AddChild(left);
            ground.AddChild(right);
            t.Show(ground);
            yield return 4;
            LayoutRect window = Engine.primary.ui.uiRoot.arrangedRect;

            yield return t.MoveTo(corner);
            yield return OpenTicks;
            HoverCardControl? card = HoverCards.Shown;
            if (card == null)
            {
                t.Check(false, "the corner's explanation shows");
                yield break;
            }
            LayoutRect shown = card.arrangedRect;
            t.Check(MathF.Abs(shown.Bottom - (corner.arrangedRect.y - card.gap)) < 0.01f, $"over its control where the window ends: {shown.Bottom}, {corner.arrangedRect.y}");
            t.Check(shown.x >= window.x && shown.Right <= window.Right, $"and inside the window: {shown.x}, {shown.Right}");

            yield return t.MoveTo(left);
            yield return OpenTicks;
            shown = card.arrangedRect;
            t.Check(MathF.Abs(shown.x - (left.arrangedRect.Right + card.gap)) < 0.01f && shown.y == left.arrangedRect.y, $"to the right of one that asks for it: {shown.x}, {shown.y}");

            yield return t.MoveTo(right);
            yield return OpenTicks;
            shown = card.arrangedRect;
            t.Check(MathF.Abs(shown.Right - (right.arrangedRect.x - card.gap)) < 0.01f, $"or to its left where the window ends: {shown.Right}, {right.arrangedRect.x}");
        }

        [A_XSDActionDependency("HoverCards.Says", "Test")]
        private static IEnumerator<int> Says(TestContext t)
        {
            (ButtonControl first, ButtonControl second) = ShowTwo(t);
            first.enabled = false;
            second.explanationKeys = "HoverCards.Missing, HoverCards.Bound";
            List<KeybindDefinition> binds = (List<KeybindDefinition>)InputHandler.instance.gestureMatcher.ActiveBinds;
            KeybindDefinition bind = new KeybindDefinition { trigger = Keys.Num7, actionName = "HoverCards.Bound" };
            bind.modifiers.Add(new KeybindModifier { key = Keys.LeftControl });
            bind.modifiers.Add(new KeybindModifier { key = Keys.LeftShift });
            binds.Add(bind);
            yield return 4;

            yield return t.MoveTo(first);
            yield return OpenTicks;
            ExplanationControl? card = HoverCards.Shown as ExplanationControl;
            t.Check(card is { SaysCannot: true, ShownWords: "One: does the first thing" }, "one that cannot be used says so, and still says what it does");
            yield return t.MoveTo(second);
            yield return 3;
            card = HoverCards.Shown as ExplanationControl;
            t.Check(card is { SaysCannot: false, ShownKeys: "Ctrl+Shift+7" }, $"one with keys shows them: {card?.ShownKeys}");

            InputHandler.instance.gestureMatcher.Rebind("HoverCards.Bound", Keys.Comma, new List<KeybindModifier>(1) { new KeybindModifier { key = Keys.LeftAlt } });
            yield return t.MoveTo(first);
            yield return 3;
            yield return t.MoveTo(second);
            yield return 3;
            card = HoverCards.Shown as ExplanationControl;
            t.Check(card?.ShownKeys == "Alt+,", $"and the new ones once they are rebound: {card?.ShownKeys}");
            binds.Remove(bind);
        }

        [A_XSDActionDependency("HoverCards.Nearest", "Test")]
        private static IEnumerator<int> Nearest(TestContext t)
        {
            ButtonControl inner = Button("Inner: does one part");
            StackPanelControl outer = new StackPanelControl { explanation = "Outer: holds the parts", preferredWidth = 300f, preferredHeight = 100f };
            outer.AddChild(inner);
            StackPanelControl ground = new StackPanelControl { padding = new Thickness(60f, 0f, 0f, 60f), horizontalAlignment = HorizontalAlignment.Stretch, verticalAlignment = VerticalAlignment.Stretch };
            ground.AddChild(outer);
            t.Show(ground);
            yield return 4;

            yield return t.MoveTo(inner);
            yield return OpenTicks;
            t.Check(Words == "Inner: does one part", $"a control inside another speaks for itself: {Words}");
            LayoutRect box = outer.arrangedRect;
            yield return t.MoveTo(Engine.primary, new Vector2(box.Right - 6f, box.Bottom - 6f));
            yield return 3;
            t.Check(Words == "Outer: holds the parts", $"and the one around it where nothing nearer does: {Words}");
        }

        [A_XSDActionDependency("HoverCards.Quiet", "Test")]
        private static IEnumerator<int> Quiet(TestContext t)
        {
            (ButtonControl first, _) = ShowTwo(t);
            yield return 4;
            yield return t.MoveTo(first);
            yield return OpenTicks;
            t.Check(HoverCards.Shown != null, "the explanation shows");

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) HoverCards.Tick();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            t.Check(allocated == 0, $"while it rests it allocates nothing: {allocated} bytes over 100 ticks");
        }

        #region ---- helpers ----
        private static string Words => (HoverCards.Shown as ExplanationControl)?.ShownWords ?? "";

        private static ButtonControl Button(string explanation) => new ButtonControl { preferredWidth = 80f, preferredHeight = 24f, explanation = explanation };

        // Two buttons side by side.
        private static (ButtonControl, ButtonControl) ShowTwo(TestContext t)
        {
            ButtonControl first = Button("One: does the first thing");
            ButtonControl second = Button("Two: does the second thing");
            StackPanelControl row = new StackPanelControl { orientation = StackPanelControl.Orientation.Horizontal, preferredHeight = 24f };
            row.AddChild(first);
            row.AddChild(second);
            StackPanelControl ground = new StackPanelControl { padding = new Thickness(60f, 0f, 0f, 60f), horizontalAlignment = HorizontalAlignment.Stretch, verticalAlignment = VerticalAlignment.Stretch };
            ground.AddChild(row);
            t.Show(ground);
            return (first, second);
        }

        private static bool IsInside(Control? control, Control holder)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (ReferenceEquals(c, holder)) return true;
            return false;
        }
        #endregion
    }
}
