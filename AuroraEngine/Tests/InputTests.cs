using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Tests
{
    internal static class InputTests
    {
        [A_XSDActionDependency("Input.ClickFiresRelease", "Test")]
        private static IEnumerator<int> ClickFiresRelease(TestContext t)
        {
            int released = 0;
            ButtonControl button = new ButtonControl
            {
                preferredWidth = 120f,
                preferredHeight = 40f,
                horizontalAlignment = HorizontalAlignment.Left,
                verticalAlignment = VerticalAlignment.Top
            };
            button.RegisterOnRelease(_ => { released++; return true; });
            t.Show(button);
            yield return 2;

            yield return t.Click(button);
            t.Check(released == 1, "one click fires onRelease once");
        }

        [A_XSDActionDependency("Input.KeyWithModifierFiresKeybind", "Test")]
        private static IEnumerator<int> KeyWithModifierFiresKeybind(TestContext t)
        {
            t.Show(new StackPanelControl());
            yield return 2;

            yield return t.Key(Keys.GraveAccent, Keys.LeftControl);
            ConsoleControl? console = ConsoleControl.current;
            t.Check(console != null && console.parent != null, "Ctrl+` fires Console.Toggle and the console opens");

            if (console != null && console.parent != null) ConsoleControl.Toggle();
        }

        [A_XSDActionDependency("Input.DragMovesSplitter", "Test")]
        private static IEnumerator<int> DragMovesSplitter(TestContext t)
        {
            StackPanelControl row = new StackPanelControl { orientation = StackPanelControl.Orientation.Horizontal };
            StackPanelControl left = new StackPanelControl { preferredWidth = 200f };
            SplitterControl splitter = new SplitterControl { preferredWidth = 6f };
            row.AddChild(left);
            row.AddChild(splitter);
            row.AddChild(new StackPanelControl { widthStar = 1f });
            t.Show(row);
            yield return 2;

            LayoutRect grip = splitter.arrangedRect;
            Vector2 to = new Vector2(grip.x + grip.width * 0.5f + 50f, grip.y + grip.height * 0.5f);
            yield return t.Drag(splitter, to);
            yield return 2;

            t.Check(left.preferredWidth == 250f, "dragging the splitter 50 right widens the pane before it to 250");
            t.Check(left.arrangedRect.width == 250f, "and the pane is arranged 250 wide");
        }

        [A_XSDActionDependency("Input.RepeatJoinsUndoStep", "Test")]
        private static IEnumerator<int> RepeatJoinsUndoStep(TestContext t)
        {
            UndoStack stack = new UndoStack();
            List<int> undone = new List<int>();
            void Step(string label, bool join, int id)
            {
                using (stack.Begin(label, join))
                    stack.Push(new CountRecord(undone, id));
            }

            Step("Backspace", false, 1);
            Step("Backspace", true, 2);
            Step("Backspace", true, 3);
            stack.Undo();
            t.Check(undone.SequenceEqual(new[] { 3, 2, 1 }) && !stack.CanUndo, "a press and its repeats undo as one step");

            stack.Clear();
            undone.Clear();
            Step("Backspace", false, 1);
            Step("Backspace", false, 2);
            Step("Typing", true, 3);
            stack.Undo();
            t.Check(undone.SequenceEqual(new[] { 3 }), "a repeat under another label starts its own step");
            stack.Undo();
            t.Check(undone.SequenceEqual(new[] { 3, 2 }), "two presses stay two steps");

            stack.Redo();
            Step("Backspace", true, 4);
            stack.Undo();
            t.Check(undone.SequenceEqual(new[] { 3, 2, 4 }), "a repeat does not join a step with redo pending");
            yield break;
        }

        [A_XSDActionDependency("Input.DropdownInsidePopup", "Test")]
        private static IEnumerator<int> DropdownInsidePopup(TestContext t)
        {
            StackPanelControl ground = new StackPanelControl();
            t.Show(ground);
            yield return 2;

            string? picked = null;
            bool closed = false;
            DropdownControl dropdown = new DropdownControl { options = new[] { "One", "Two" }, selected = "One", preferredWidth = 120f, preferredHeight = 24f };
            dropdown.onPicked = value => picked = value;
            StackPanelControl content = new StackPanelControl { alpha = 0f };
            content.AddChild(dropdown);
            ContextMenus.Open(new List<ContextMenuEntry> { new ContextMenuContent(content) }, ground, new Vector2(40f, 40f), 200f, onClosed: () => closed = true);
            yield return 20;

            yield return t.Click(dropdown);
            yield return 20;
            ContextMenuControl.Row? two = Rows(ground).FirstOrDefault(row => (row.entry as ContextMenuButton)?.text == "Two");
            t.Check(two != null && !closed, "the dropdown's list opens and the popup holding it stays open");
            if (two == null) yield break;

            yield return t.Click(two);
            yield return 2;
            t.Check(picked == "Two" && dropdown.selected == "Two", "picking an option reaches the dropdown");
            t.Check(!closed && dropdown.parent != null && !Rows(ground).Any(row => (row.entry as ContextMenuButton)?.text == "Two"),
                "the pick closes the list and leaves the popup open");

            ContextMenus.Close();
            t.Check(closed, "closing the menu closes the popup");
        }

        [A_XSDActionDependency("Input.PressSlidesOntoPart", "Test")]
        private static IEnumerator<int> PressSlidesOntoPart(TestContext t)
        {
            DropdownControl dropdown = new DropdownControl { options = new[] { "One", "Two" }, selected = "One", preferredWidth = 220f, preferredHeight = 40f };
            KeyCaptureControl capture = new KeyCaptureControl { preferredWidth = 220f, preferredHeight = 40f };
            capture.SetCombo(Keys.B, []);
            StackPanelControl ground = new StackPanelControl();
            ground.AddChild(dropdown);
            ground.AddChild(capture);
            t.Show(ground);
            yield return 2;

            yield return t.Drag(dropdown, TopOf(dropdown), MiddleOf(dropdown), 4);
            yield return 20;
            bool isListed = false;
            foreach (ContextMenuControl.Row row in Rows(ground))
                isListed |= row.entry is ContextMenuButton { text: "Two" };
            t.Check(isListed, "a press on a dropdown's edge released on its caption opens the list");
            ContextMenus.Close();
            yield return 2;

            yield return t.Drag(capture, TopOf(capture), MiddleOf(capture), 4);
            yield return 2;
            t.Check(InputHandler.isCapturing, "a press on a key capture's edge released on its combo listens for a key");
            InputHandler.CancelCapture();
            yield return t.MoveTo(Engine.primary, new Vector2(600f, 400f));
        }

        private static Vector2 TopOf(Control control) =>
            new Vector2(control.arrangedRect.x + control.arrangedRect.width * 0.5f, control.arrangedRect.y + 2f);

        private static Vector2 MiddleOf(Control control) =>
            new Vector2(control.arrangedRect.x + control.arrangedRect.width * 0.5f, control.arrangedRect.y + control.arrangedRect.height * 0.5f);

        [A_XSDActionDependency("Input.SourceSubmenu", "Test")]
        private static IEnumerator<int> SourceSubmenu(TestContext t)
        {
            StackPanelControl ground = new StackPanelControl();
            t.Show(ground);
            yield return 2;

            int built = 0;
            ContextMenus.RegisterSource("test-source", () =>
            {
                built++;
                return new List<ContextMenuEntry> { new ContextMenuButton($"Built {built}", () => { }) };
            });
            ContextMenuSubmenu more = new ContextMenuSubmenu { text = "More", source = "test-source" };
            ContextMenus.Open(new List<ContextMenuEntry> { more }, ground, new Vector2(40f, 40f), 160f);
            yield return 20;
            t.Check(built == 0, "a sourced submenu builds nothing until it opens");

            ContextMenuControl.Row row = Rows(ground).First(r => ReferenceEquals(r.entry, more));
            yield return t.MoveTo(row);
            yield return 20;
            t.Check(built == 1 && Rows(ground).Any(r => (r.entry as ContextMenuButton)?.text == "Built 1"), "hovering it builds its entries then");
            ContextMenus.Close();
        }

        [A_XSDActionDependency("Input.DropToggles", "Test")]
        private static IEnumerator<int> DropToggles(TestContext t)
        {
            TabToolsControl tools = new TabToolsControl();
            LabelControl caption = tools.Text("Size", owner =>
                TabToolsControl.Drop(owner, new List<ContextMenuEntry> { new ContextMenuButton("A4", () => { }) }), true);
            t.Show(tools);
            yield return 2;

            Control button = (Control)((Control)caption.parent).parent;
            bool Open() => Rows(tools).Any(row => (row.entry as ContextMenuButton)?.text == "A4");

            yield return t.Click(button);
            yield return 20;
            t.Check(Open(), "a press on a drop button opens its menu");

            yield return t.Click(button);
            yield return 20;
            t.Check(!Open() && ContextMenus.target == null, "a second press on the same button closes the menu and does not reopen it");

            yield return t.Click(button);
            yield return 20;
            t.Check(Open(), "a third press opens it again");
            ContextMenus.Close();
        }

        [A_XSDActionDependency("Input.MenuHoldsItem", "Test")]
        private static IEnumerator<int> MenuHoldsItem(TestContext t)
        {
            const int settle = 45;
            PanelControl part = new PanelControl { preferredWidth = 16f, preferredHeight = 16f, alpha = 0f, pressClip = "close-darken" };
            ButtonControl first = HoldButton();
            ButtonControl second = HoldButton();
            first.playsParts = true;
            first.AddChild(part);

            ContextMenu menu = new ContextMenu();
            menu.entries.Add(new ContextMenuButton("Remove", first.Destroy));
            ContextMenus.Register("test-hold", menu);

            StackPanelControl ground = new StackPanelControl();
            ground.AddChild(first);
            ground.AddChild(second);
            t.Show(ground);
            yield return 2;

            yield return t.Click(first, Keys.MouseRight);
            yield return 3;
            yield return t.MoveTo(Rows(ground)[0]);
            yield return settle;
            t.Check(IsAt(first, 2f) && part.alpha > 0f, "a right-clicked button stays pressed with the pointer on its menu");

            yield return t.MoveTo(Engine.primary, new Vector2(600f, 400f));
            yield return settle;
            t.Check(IsAt(first, 2f), "and with the pointer beside both");

            ContextMenus.Close();
            yield return settle;
            t.Check(IsAt(first, 0f) && part.alpha < 0.01f, "it goes to rest when the menu closes with the pointer elsewhere");

            yield return t.Click(first, Keys.MouseRight);
            yield return t.MoveTo(Engine.primary, CornerOf(first));
            yield return settle;
            t.Check(IsAt(first, 2f), "it stays pressed with the pointer back on it");
            ContextMenus.Close();
            yield return settle;
            t.Check(IsAt(first, 1f), "and goes to hovered when the menu closes under the pointer");

            yield return t.Click(first, Keys.MouseRight);
            yield return t.Click(second, CornerOf(second), Keys.MouseRight);
            yield return settle;
            t.Check(IsAt(first, 0f) && IsAt(second, 2f), "right-clicking another button moves the hold to it");
            ContextMenus.Close();

            yield return t.Click(first, Keys.MouseRight);
            yield return 3;
            yield return t.Click(Rows(ground)[0]);
            yield return settle;
            t.Check(first.destroyed && ContextMenus.held == null, "a button its own menu destroys is let go");

            yield return t.MoveTo(Engine.primary, new Vector2(600f, 400f));
        }

        private static ButtonControl HoldButton() => new ButtonControl
        {
            preferredWidth = 200f,
            preferredHeight = 60f,
            horizontalAlignment = HorizontalAlignment.Left,
            contextMenu = "test-hold"
        };

        private static bool IsAt(ButtonControl button, float state) => MathF.Abs(button.state - state) < 0.02f;

        private static Vector2 CornerOf(Control control) => new Vector2(control.arrangedRect.x + 8f, control.arrangedRect.y + 8f);

        // Menu rows open in the control's window.
        private static List<ContextMenuControl.Row> Rows(Control within)
        {
            List<ContextMenuControl.Row> rows = new List<ContextMenuControl.Row>();
            Collect(UIEngine.WindowOf(within)!.ui.uiRoot, rows);
            return rows;
        }

        private static void Collect(ArctisAurora.Core.ECS.EngineEntity.Entity entity, List<ContextMenuControl.Row> rows)
        {
            if (entity is ContextMenuControl.Row row && !row.destroyed) rows.Add(row);
            foreach (ArctisAurora.Core.ECS.EngineEntity.Entity child in entity.children)
                Collect(child, rows);
        }

        private sealed class CountRecord : IEditRecord
        {
            private readonly List<int> _undone;
            private readonly int _id;

            public CountRecord(List<int> undone, int id)
            {
                _undone = undone;
                _id = id;
            }

            public void Undo() => _undone.Add(_id);

            public void Redo() { }
        }
    }
}
