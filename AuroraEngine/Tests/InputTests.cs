using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.Core.UI.Windows;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;
using System.Reflection;
using System.Xml.Linq;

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

        [A_XSDActionDependency("Input.ContextHoldersMarked", "Test")]
        private static IEnumerator<int> ContextHoldersMarked(TestContext t)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
            Type[] types = EngineTypes.All;
            int found = 0;
            for (int i = 0; i < types.Length; i++)
                foreach (MemberInfo member in types[i].GetMembers(flags))
                {
                    if (!member.IsDefined(typeof(A_ActiveContextAttribute), false)) continue;
                    found++;
                    t.Check(types[i].IsDefined(typeof(A_HoldsContextsAttribute), false),
                        $"{types[i].Name}, which holds the context {member.Name}, is marked [A_HoldsContexts]");
                }
            t.Check(found > 0, "the engine has active contexts");
            yield break;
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

        [A_XSDActionDependency("Input.RebindMovesOne", "Test")]
        private static IEnumerator<int> RebindMovesOne(TestContext t)
        {
            GestureMatcher matcher = TwoRedos(out KeybindDefinition first, out KeybindDefinition second);
            matcher.Rebind(first, Keys.P, Held(Keys.LeftAlt));
            t.Check(first.trigger == Keys.P && first.isMoved, "the bind asked for moves");
            t.Check(second.trigger == Keys.Z && second.modifiers.Count == 2 && !second.isMoved, "the action's other bind stays");

            InputBindings saved = new InputBindings();
            saved.Remember(first);
            matcher.Rebind(first, Keys.Q, Held(Keys.LeftControl, Keys.LeftShift));
            saved.Remember(first);
            t.Check(saved.binds.Count == 1, $"a bind moved twice is remembered once: {saved.binds.Count}");

            KeybindOverride read = new KeybindOverride();
            XmlReflection.ApplyAttributes(XElement.Parse($"<Bind Action=\"{saved.binds[0].action}\" Default=\"{saved.binds[0].shipped}\" Trigger=\"{saved.binds[0].trigger}\" Modifiers=\"{saved.binds[0].modifiers}\"/>"), read, true);
            InputBindings loaded = new InputBindings();
            loaded.binds.Add(read);
            GestureMatcher next = TwoRedos(out KeybindDefinition firstAgain, out KeybindDefinition secondAgain);
            loaded.ApplyTo(next);
            t.Check(firstAgain.trigger == Keys.Q && firstAgain.modifiers.Count == 2 && !secondAgain.isMoved, "the next start moves the same one of the two");

            matcher.Rebind(first, first.shippedTrigger, first.shippedModifiers);
            saved.Remember(first);
            t.Check(!first.isMoved && first.trigger == Keys.Y && saved.binds.Count == 0, "back on its own keys it is no longer remembered");
            yield break;
        }

        // An action on Ctrl+Y and on Ctrl+Shift+Z.
        private static GestureMatcher TwoRedos(out KeybindDefinition first, out KeybindDefinition second)
        {
            GestureMatcher matcher = new GestureMatcher(new KeyStateTracker());
            first = new KeybindDefinition { actionName = "Test.Redo", trigger = Keys.Y, modifiers = Held(Keys.LeftControl) };
            second = new KeybindDefinition { actionName = "Test.Redo", trigger = Keys.Z, modifiers = Held(Keys.LeftControl, Keys.LeftShift) };
            first.MarkShipped();
            second.MarkShipped();
            matcher.AddKeybind("default", first);
            matcher.AddKeybind("default", second);
            return matcher;
        }

        private static List<KeybindModifier> Held(params Keys[] keys)
        {
            List<KeybindModifier> held = new List<KeybindModifier>(keys.Length);
            foreach (Keys key in keys) held.Add(new KeybindModifier { key = key });
            return held;
        }

        [A_XSDActionDependency("Input.CaptureCancels", "Test")]
        private static IEnumerator<int> CaptureCancels(TestContext t)
        {
            Keys? captured = null;
            KeyCaptureControl capture = new KeyCaptureControl { preferredWidth = 220f, preferredHeight = 40f };
            capture.SetCombo(Keys.B, [Keys.LeftControl]);
            capture.onCaptured = (key, _) => captured = key;
            StackPanelControl ground = new StackPanelControl();
            ground.AddChild(capture);
            t.Show(ground);
            yield return 2;
            LabelControl combo = (LabelControl)capture.FindByName("KeyCapture.Combo");
            t.Check(combo.text == (GestureMatcher.commandIsControl ? "Cmd+B" : "Ctrl+B"), $"the keys are written as people know them: {combo.text}");

            yield return t.Click(capture);
            t.Check(InputHandler.isCapturing && combo.hidden, "a click listens for a key");
            yield return t.Key(Keys.Escape);
            t.Check(!InputHandler.isCapturing && captured == null && !combo.hidden, "Escape leaves the keys as they were");

            yield return t.Click(capture);
            yield return t.Click(capture, Keys.MouseRight);
            t.Check(!InputHandler.isCapturing && captured == null, "and so does a right click");

            yield return t.Click(capture);
            yield return t.Click(capture, Keys.MouseButton4);
            t.Check(!InputHandler.isCapturing && captured == Keys.MouseButton4, $"another mouse button can be bound: {captured}");
        }

        [A_XSDActionDependency("Input.KeybindRows", "Test")]
        private static IEnumerator<int> KeybindRows(TestContext t)
        {
            List<KeybindDefinition> binds = (List<KeybindDefinition>)InputHandler.instance.gestureMatcher.ActiveBinds;
            KeybindDefinition[] kept = binds.ToArray();
            binds.Clear();
            GestureMatcher shared = TwoRedos(out KeybindDefinition first, out KeybindDefinition second);
            KeybindDefinition text = new KeybindDefinition { actionName = "Text.CaretLeft", trigger = Keys.F7 };
            KeybindDefinition sheet = new KeybindDefinition { actionName = "Sheet.Left", trigger = Keys.F7 };
            text.MarkShipped();
            sheet.MarkShipped();
            binds.AddRange(new[] { first, second, text, sheet });

            t.Show(new StackPanelControl());
            SettingsWindow.Open(Engine.primary);
            SettingsWindow.ShowCategory(SettingsWindow.keybindsCategory);
            RenderWindow window = Engine.windows["settings"];
            StackPanelControl rows = (StackPanelControl)window.ui.uiRoot.FindByName("Rows");
            yield return 3;
            t.Check(Words(rows, 2) == "Text: caret left|", $"a row names its action in words: {Words(rows, 2)}");
            t.Check(Words(rows, 3) == "Sheet: left|", $"keys two kinds of editor share are no clash: {Words(rows, 3)}");

            ((KeyCaptureControl)((Control)rows.children[0]).FindByName("Editor")).onCaptured!(Keys.F7, new List<Keys>());
            yield return 3;
            t.Check(first.trigger == Keys.F7 && second.trigger == Keys.Z, "a row moves only its own bind");
            t.Check(Words(rows, 0) == "Test: redo|Also used by Text: caret left", $"and says what else has its new keys: {Words(rows, 0)}");
            t.Check(Words(rows, 2) == "Text: caret left|Also used by Test: redo", $"as does the other: {Words(rows, 2)}");
            t.Check(ResetOf(rows, 0) != null && ResetOf(rows, 1) == null, "only a moved row can be reset");

            UIEngine.pressTarget = ResetOf(rows, 0)!;
            SettingsWindow.ResetKeys();
            yield return 3;
            t.Check(first.trigger == Keys.Y && ResetOf(rows, 0) == null && Words(rows, 2) == "Text: caret left|", "Reset puts it back and ends the clash");

            Engine.CloseWindow(window);
            yield return 3;
            binds.Clear();
            binds.AddRange(kept);
        }

        [A_XSDActionDependency("Input.SettingsReopen", "Test")]
        private static IEnumerator<int> SettingsReopen(TestContext t)
        {
            t.Show(new StackPanelControl());
            SettingsWindow.Open(Engine.primary);
            RenderWindow first = Engine.windows["settings"];
            yield return 3;

            Engine.CloseWindow(first);
            SettingsWindow.Open(Engine.primary);
            RenderWindow second = Engine.windows["settings"];
            t.Check(!ReferenceEquals(first, second) && !second.closeRequested, "a closing settings window is not the one opened again");

            for (int i = 0; i < 200 && Engine.windows.ContainsValue(first); i++) yield return 1;
            t.Check(!Engine.windows.ContainsValue(first), "the closed one is torn down");
            if (!second.closeRequested) Engine.CloseWindow(second);
            yield return 3;
        }

        [A_XSDActionDependency("Input.GraphicsChoices", "Test")]
        private static IEnumerator<int> GraphicsChoices(TestContext t)
        {
            GraphicsSettings graphics = SettingsRegistry.Get<GraphicsSettings>();
            string keptDevice = graphics.device.name;
            string keptMonitor = graphics.monitor.name;
            string[] keptNames = Renderer.deviceNames;
            t.Check(keptNames.Length > 0, "the renderer lists the device it runs on");

            Renderer.deviceNames = new[] { "Card One (LLVM, 256 bits)", "Card Two", "Card Two" };
            graphics.device.name = "";
            graphics.monitor.name = "";

            t.Show(new StackPanelControl());
            SettingsWindow.Open(Engine.primary);
            SettingsWindow.ShowCategory("Graphics");
            RenderWindow window = Engine.windows["settings"];
            StackPanelControl rows = (StackPanelControl)window.ui.uiRoot.FindByName("Rows");
            yield return 3;

            DropdownControl? device = ChoiceOf(rows, "Graphics Device");
            DropdownControl? display = ChoiceOf(rows, "Display");
            t.Check(device != null && display != null, "the device and the display are dropdowns");
            t.Check(string.Join("|", device!.options) == "Automatic|Card One (LLVM, 256 bits)|Card Two", $"a name is listed once and keeps its comma: {string.Join("|", device.options)}");
            t.Check(device.selected == "Automatic" && display!.selected == "Primary display", $"with none saved: {device.selected}, {display!.selected}");
            t.Check(display.options.Count > 1, $"the connected displays are listed: {string.Join("|", display.options)}");

            device.onPicked!("Card Two");
            display.onPicked!(display.options[1]);
            t.Check(graphics.device.name == "Card Two" && graphics.monitor.name == display.options[1], $"picking keeps the whole name: {graphics.device.name}, {graphics.monitor.name}");
            device.onPicked!("Automatic");
            display.onPicked!("Primary display");
            t.Check(graphics.device.name == "" && graphics.monitor.name == "", "the first entry keeps no name");

            graphics.device.name = "two";
            graphics.monitor.name = "Unplugged panel";
            SettingsWindow.ShowCategory("Graphics");
            yield return 3;
            t.Check(ChoiceOf(rows, "Graphics Device")!.selected == "Card Two", "a saved part of a name shows the name it matches");
            t.Check(ChoiceOf(rows, "Display")!.selected == "Unplugged panel", "a saved name that is not connected still shows");

            Renderer.deviceNames = keptNames;
            graphics.device.name = keptDevice;
            graphics.monitor.name = keptMonitor;
            Engine.CloseWindow(window);
            yield return 3;
        }

        private static DropdownControl? ChoiceOf(StackPanelControl rows, string caption)
        {
            for (int i = 0; i < rows.children.Count; i++)
            {
                Control row = (Control)rows.children[i];
                if (((LabelControl)row.children[0]).text == caption) return row.FindByName("Editor") as DropdownControl;
            }
            return null;
        }

        // what the walked rows ran
        private static string ran = "";

        private static void RunBound() => ran += "bound ";

        [A_XSDActionDependency("Input.MenuKeys", "Test")]
        private static IEnumerator<int> MenuKeys(TestContext t)
        {
            ran = "";
            StackPanelControl ground = new StackPanelControl();
            t.Show(ground);
            yield return 2;

            OpenMenu(ground);
            yield return 40;
            t.Check(Walked(ground) == "First" && Lit(ground) == "First ", $"a menu opens with its first row highlit: {Walked(ground)}, {Lit(ground)}");

            yield return t.Key(Keys.Down);
            yield return 40;
            t.Check(Walked(ground) == "More" && Lit(ground) == "More ", $"Down goes past the line, and one row is highlit: {Lit(ground)}");
            yield return t.Key(Keys.Down);
            yield return t.Key(Keys.Down);
            yield return 2;
            t.Check(Walked(ground) == "First", $"and from the last round to the first: {Walked(ground)}");
            yield return t.Key(Keys.Up);
            yield return t.Key(Keys.Up);
            yield return t.Key(Keys.Right);
            yield return 3;
            t.Check(Walked(ground) == "Inner one", $"Right goes into a submenu, on its first row: {Walked(ground)}");
            yield return t.Key(Keys.Left);
            yield return 3;
            t.Check(Walked(ground) == "More" && Rows(ground).Count == 3, $"Left goes back and closes it: {Walked(ground)}, {Rows(ground).Count}");

            yield return t.Key(Keys.Enter);
            yield return 3;
            yield return t.Key(Keys.Down);
            yield return t.Key(Keys.Enter);
            yield return 3;
            t.Check(ran == "two " && !ContextMenus.IsOpen, $"Enter opens it too, then runs the row and closes the menu: {ran}");

            OpenMenu(ground);
            yield return 3;
            yield return t.Key(Keys.Escape);
            yield return 3;
            t.Check(ran == "two " && !ContextMenus.IsOpen, "Escape closes the menu and runs nothing");
        }

        [A_XSDActionDependency("Input.MenuPointer", "Test")]
        private static IEnumerator<int> MenuPointer(TestContext t)
        {
            ran = "";
            StackPanelControl ground = new StackPanelControl();
            t.Show(ground);
            yield return 2;
            OpenMenu(ground);
            yield return 40;

            yield return t.MoveTo(RowOf(ground, "Last"));
            yield return 40;
            t.Check(Walked(ground) == "Last" && Lit(ground) == "Last ", $"the pointer takes the highlight along: {Lit(ground)}");
            yield return t.Key(Keys.Down);
            yield return 40;
            t.Check(Lit(ground) == "First ", $"a key takes it from under the pointer: {Lit(ground)}");
            yield return t.MoveTo(Engine.primary, new Vector2(600f, 500f));
            yield return 40;
            t.Check(Lit(ground) == "First ", $"and it stays when the pointer leaves: {Lit(ground)}");

            yield return t.MoveTo(RowOf(ground, "More"));
            yield return 40;
            t.Check(Rows(ground).Count == 5 && Walked(ground) == "More", $"a submenu the pointer opens leaves the keys on its row: {Walked(ground)}");
            yield return t.MoveTo(RowOf(ground, "Inner two"));
            yield return 5;
            t.Check(Walked(ground) == "Inner two", $"until the pointer goes into it: {Walked(ground)}");
            ContextMenus.Close();
            yield return t.MoveTo(Engine.primary, new Vector2(600f, 500f));
        }

        [A_XSDActionDependency("Input.MenuShortcuts", "Test")]
        private static IEnumerator<int> MenuShortcuts(TestContext t)
        {
            List<KeybindDefinition> binds = (List<KeybindDefinition>)InputHandler.instance.gestureMatcher.ActiveBinds;
            KeybindDefinition bind = new KeybindDefinition { actionName = "Test.Bound", action = RunBound, trigger = Keys.F8, modifiers = Held(Keys.LeftControl) };
            bind.MarkShipped();
            binds.Add(bind);
            StackPanelControl ground = new StackPanelControl();
            t.Show(ground);
            yield return 2;

            List<ContextMenuEntry> entries = new List<ContextMenuEntry> { new ContextMenuButton("Bound", RunBound), new ContextMenuButton("Free", () => { }) };
            string control = GestureMatcher.commandIsControl ? "Cmd" : "Ctrl";
            ContextMenus.Open(entries, ground, new Vector2(40f, 40f));
            yield return 2;
            t.Check(KeysOn(RowOf(ground, "Bound")) == $"{control}+F8", $"an entry shows its keys: {KeysOn(RowOf(ground, "Bound"))}");
            t.Check(KeysOn(RowOf(ground, "Free")) == "", "one without keys shows none");

            InputHandler.instance.gestureMatcher.Rebind(bind, Keys.F9, new List<KeybindModifier>());
            ContextMenus.Open(entries, ground, new Vector2(40f, 40f));
            yield return 2;
            t.Check(KeysOn(RowOf(ground, "Bound")) == "F9", $"and the new ones once rebound: {KeysOn(RowOf(ground, "Bound"))}");

            ContextMenus.Close();
            binds.Remove(bind);
        }

        [A_XSDActionDependency("Input.WalksControls", "Test")]
        private static IEnumerator<int> WalksControls(TestContext t)
        {
            ButtonControl shut = new ButtonControl { preferredWidth = 80f, preferredHeight = 24f, enabled = false };
            CheckBoxControl check = new CheckBoxControl();
            SwitchControl choice = new SwitchControl { options = new string[] { "One", "Two" } };
            TextBoxControl box = new TextBoxControl { preferredWidth = 80f, preferredHeight = 24f };
            StackPanelControl ground = new StackPanelControl();
            foreach (Control part in new Control[] { shut, check, choice, box }) ground.AddChild(part);
            t.Show(ground);
            yield return 2;

            KeyWalker walker = KeyWalker.Begin(ground);
            yield return 2;
            t.Check(ReferenceEquals(walker.current, check), "a button that cannot be used is passed over");
            yield return t.Key(Keys.Enter);
            t.Check(check.isChecked, "Enter ticks a check box");
            yield return t.Key(Keys.Down);
            yield return t.Key(Keys.Enter);
            t.Check(choice.selected == 1, $"takes a switch on to its next option: {choice.selected}");
            yield return t.Key(Keys.Down);
            yield return t.Key(Keys.Enter);
            yield return 2;
            t.Check(box.isEditing && !KeyWalker.TakesKeys, "and starts typing in a text box, which then has the keys");

            box.Cancel();
            t.Check(KeyWalker.TakesKeys, "until the typing ends");
            t.Show(new StackPanelControl());
            yield return 3;
            t.Check(!KeyWalker.TakesKeys, "what is walked going away ends it");
        }

        [A_XSDActionDependency("Input.WalksRows", "Test")]
        private static IEnumerator<int> WalksRows(TestContext t)
        {
            Keys? captured = null;
            DropdownControl dropdown = new DropdownControl { options = new[] { "One", "Two" }, selected = "One", preferredWidth = 120f, preferredHeight = 24f };
            KeyCaptureControl capture = new KeyCaptureControl { preferredWidth = 120f, preferredHeight = 24f };
            capture.SetCombo(Keys.B, []);
            capture.onCaptured = (key, _) => captured = key;
            StackPanelControl ground = new StackPanelControl();
            StackPanelControl[] rows = { SettingRowOf(dropdown), SettingRowOf(capture) };
            foreach (StackPanelControl row in rows) ground.AddChild(row);
            t.Show(ground);
            yield return 2;

            KeyWalker walker = KeyWalker.Begin(ground);
            yield return 40;
            t.Check(rows[0].edgeThickness.left > 1f && rows[1].edgeThickness.left < 1f, "the row around the control shows the highlight too");
            yield return t.MoveTo((Control)rows[1].children[0]);
            yield return 40;
            t.Check(ReferenceEquals(walker.current, capture) && rows[0].edgeThickness.left < 1f && rows[1].edgeThickness.left > 1f,
                "pointing beside a row's control moves the highlight there, so there are never two");
            yield return t.MoveTo(Engine.primary, new Vector2(600f, 500f));

            yield return t.Key(Keys.Enter);
            yield return 2;
            t.Check(InputHandler.isCapturing && captured == null, "Enter listens for a key and is not taken for it");
            yield return t.Key(Keys.Down);
            yield return 2;
            t.Check(captured == Keys.Down && ReferenceEquals(walker.current, capture), $"which may be one that moves the highlight: {captured}");

            yield return t.Key(Keys.Up);
            yield return t.Key(Keys.Enter);
            yield return 3;
            t.Check(ContextMenus.IsOpen, "Enter opens a dropdown's list");
            yield return t.Key(Keys.Down);
            yield return t.Key(Keys.Enter);
            yield return 3;
            t.Check(dropdown.selected == "Two" && !ContextMenus.IsOpen && ReferenceEquals(walker.current, dropdown), $"which has the keys until it picks: {dropdown.selected}");
            walker.End();
        }

        // A caption's place, then the control, in a row that lights up like one of Settings.
        private static StackPanelControl SettingRowOf(Control control)
        {
            StackPanelControl row = new StackPanelControl { orientation = StackPanelControl.Orientation.Horizontal, stateBinding = "settings-row" };
            row.AddChild(new PanelControl { preferredWidth = 100f, preferredHeight = 24f });
            row.AddChild(control);
            return row;
        }

        [A_XSDActionDependency("Input.ConfirmKeys", "Test")]
        private static IEnumerator<int> ConfirmKeys(TestContext t)
        {
            t.Show(new StackPanelControl());
            yield return 2;
            string given = "";
            (string, Action<bool>?)[] answers = { ("Cancel", _ => given += "cancel "), ("Go", _ => given += "go "), ("Other", _ => given += "other ") };

            ConfirmWindow.AskDelete(Engine.primary, "Delete it?", null, answers);
            yield return 3;
            yield return t.Key(Keys.Enter);
            yield return 2;
            t.Check(given == "cancel " && !ConfirmWindow.isOpen, $"Enter on a delete question cancels: {given}");

            ConfirmWindow.AskDelete(Engine.primary, "Delete it?", null, answers);
            yield return 3;
            yield return t.Key(Keys.Down);
            yield return t.Key(Keys.Enter);
            yield return 2;
            t.Check(given == "cancel go ", $"unless another answer was gone to: {given}");

            ConfirmWindow.Ask(Engine.primary, "Go on?", null, answers);
            yield return 3;
            yield return t.Key(Keys.Enter);
            yield return 2;
            t.Check(given == "cancel go go ", $"any other question starts on its first answer: {given}");

            ConfirmWindow.Ask(Engine.primary, "Go on?", null, answers);
            yield return 3;
            yield return t.Key(Keys.Escape);
            yield return 2;
            t.Check(given == "cancel go go cancel " && !ConfirmWindow.isOpen, $"Escape cancels: {given}");
        }

        // Ends with its question open; Input.StartsClear runs next.
        [A_XSDActionDependency("Input.LeavesQuestion", "Test")]
        private static IEnumerator<int> LeavesQuestion(TestContext t)
        {
            t.Show(new StackPanelControl());
            yield return 2;
            ConfirmWindow.Ask(Engine.primary, "Go on?", null, ("Cancel", static _ => { }), ("Go", static _ => { }));
            yield return 3;
            t.Check(ConfirmWindow.isOpen, "the question is open");
        }

        [A_XSDActionDependency("Input.StartsClear", "Test")]
        private static IEnumerator<int> StartsClear(TestContext t)
        {
            t.Check(!ConfirmWindow.isOpen, "a question the test before left open is closed");
            TextBoxControl box = new TextBoxControl
            {
                preferredWidth = 240f,
                preferredHeight = 28f,
                horizontalAlignment = HorizontalAlignment.Left,
                verticalAlignment = VerticalAlignment.Top
            };
            t.Show(box);
            yield return 2;
            yield return t.Click(box);
            yield return t.Type("ab");
            t.Check(box.text == "ab", $"and typing reaches the box: {box.text}");
        }

        [A_XSDActionDependency("Input.SettingsKeys", "Test")]
        private static IEnumerator<int> SettingsKeys(TestContext t)
        {
            StackPanelControl ground = new StackPanelControl();
            t.Show(ground);
            UIEngine.SetActiveControl(ground);
            yield return 2;
            SettingsWindow.Open(Engine.primary);
            RenderWindow window = Engine.windows["settings"];
            LabelControl heading = (LabelControl)window.ui.uiRoot.FindByName("Heading");
            string first = heading.text;
            yield return 3;

            yield return t.Key(Keys.Down);
            yield return t.Key(Keys.Enter);
            yield return 3;
            string second = heading.text;
            t.Check(second != first, $"Down and Enter show the next category: {first}, {second}");

            yield return t.Key(Keys.Down);
            yield return t.Key(Keys.Right);
            yield return 3;
            t.Check(heading.text != second, $"Right shows the highlit one and goes into it: {heading.text}");
            yield return t.Key(Keys.Escape);
            yield return 3;
            t.Check(!window.closeRequested, "Escape goes back to the categories first");
            yield return t.Key(Keys.Up);
            yield return t.Key(Keys.Enter);
            yield return 3;
            t.Check(heading.text == second, $"where the keys go on: {heading.text}");

            UIEngine.SetActiveControl(ground);
            t.Check(!KeyWalker.TakesKeys, "working in another window leaves the keys to it");
            UIEngine.SetActiveControl(window.ui.uiRoot.FindByName("Categories"));
            yield return t.Key(Keys.Escape);
            yield return 5;
            t.Check(!Engine.windows.ContainsKey("settings"), "a second Escape closes the screen");
            t.Check(ReferenceEquals(UIEngine.activeControl, ground), "and gives the keys back to what had them");
        }

        [A_XSDActionDependency("Input.UltraSettings", "Test")]
        private static IEnumerator<int> UltraSettings(TestContext t)
        {
            UltraAdvancedSetting ultra = SettingsRegistry.Get<AdvancedSettings>().ultra;
            bool kept = ultra.on;
            t.Check(new UltraAdvancedSetting().on == Engine.isDebug, "ultra advanced settings start on only in a Debug build");

            ultra.on = false;
            t.Show(new StackPanelControl());
            SettingsWindow.Open(Engine.primary);
            SettingsWindow.ShowCategory("Advanced");
            RenderWindow window = Engine.windows["settings"];
            StackPanelControl categories = (StackPanelControl)window.ui.uiRoot.FindByName("Categories");
            StackPanelControl rows = (StackPanelControl)window.ui.uiRoot.FindByName("Rows");
            yield return 3;

            string[] hidden = { "Threading", "Imaging", "Logging", "Profiling" };
            string names = NamesOf(categories);
            for (int i = 0; i < hidden.Length; i++)
                t.Check(!names.Contains(hidden[i]), $"off hides {hidden[i]}: {names}");
            t.Check(names.EndsWith("Advanced|"), $"Advanced comes last: {names}");

            yield return t.Click(((Control)rows.children[0]).FindByName("Editor"));
            yield return 5;
            names = NamesOf(categories);
            int advanced = names.IndexOf("Advanced|");
            t.Check(ultra.on, "a click turns them on");
            for (int i = 0; i < hidden.Length; i++)
                t.Check(names.IndexOf(hidden[i]) > advanced, $"on shows {hidden[i]} after Advanced: {names}");

            Control last = (Control)categories.children[categories.children.Count - 1];
            ((ScrollableControl)categories.parent).ScrollIntoView(last.arrangedRect);
            yield return 40;
            yield return t.Click(last);
            yield return 5;
            t.Check(((LabelControl)window.ui.uiRoot.FindByName("Heading")).text == "Profiling", "the last one can be scrolled to and clicked");

            SettingsWindow.ShowCategory("Graphics");
            yield return 3;
            t.Check(HasValidation(rows), "on shows Vulkan validation in Graphics");
            ultra.on = false;
            SettingsWindow.ShowCategory("Graphics");
            yield return 3;
            t.Check(!HasValidation(rows), "off hides Vulkan validation in Graphics");

            // the build's own value is never written, so the other one is saved
            ultra.on = !Engine.isDebug;
            SettingsRegistry.SaveAll();
            XElement saved = XDocument.Load(Path.Combine(SettingsRegistry.WriteRoot!, "UserSettings.settings.axml")).Root!;
            XElement? written = saved.Element(saved.Name.Namespace + "Advanced")?.Element(saved.Name.Namespace + "UltraAdvanced");
            t.Check((string?)written?.Attribute("On") == (!Engine.isDebug).ToString(), $"the choice is written to the user's file: {written}");

            ultra.on = kept;
            SettingsRegistry.SaveAll();
            Engine.CloseWindow(window);
            yield return 3;
        }

        private static string NamesOf(StackPanelControl categories)
        {
            string names = "";
            for (int i = 0; i < categories.children.Count; i++)
                names += ((LabelControl)((Control)categories.children[i]).children[0]).text + "|";
            return names;
        }

        private static bool HasValidation(StackPanelControl rows)
        {
            for (int i = 0; i < rows.children.Count; i++)
                if (((LabelControl)((Control)rows.children[i]).children[0]).text.StartsWith("Validation")) return true;
            return false;
        }

        [A_XSDActionDependency("Input.MiddleClick", "Test")]
        private static IEnumerator<int> MiddleClick(TestContext t)
        {
            TabViewControl view = new TabViewControl { horizontalAlignment = HorizontalAlignment.Stretch, verticalAlignment = VerticalAlignment.Stretch };
            TabItemControl one = new TabItemControl { header = "One" }, two = new TabItemControl { header = "Two" }, kept = new TabItemControl { header = "Kept", closable = false };
            int pressed = 0;
            ButtonControl button = new ButtonControl { preferredWidth = 80f, preferredHeight = 24f };
            button.RegisterOnRelease(_ => { pressed++; return true; });
            one.AddChild(button);
            view.AddChild(one);
            view.AddChild(two);
            view.AddChild(kept);
            t.Show(view);
            yield return 3;

            yield return t.Click(button, Keys.MouseMiddle);
            t.Check(pressed == 0, "a middle click presses no button");
            yield return t.Click(StripOf(view, two)!, Keys.MouseMiddle);
            yield return 3;
            t.Check(view.ItemCount == 2 && ReferenceEquals(view.activeItem, one), $"on a tab it closes that tab: {view.ItemCount}");
            yield return t.Click(StripOf(view, kept)!, Keys.MouseMiddle);
            yield return 3;
            t.Check(view.ItemCount == 2, "but not one that stays open");
            yield return t.MoveTo(Engine.primary, new Vector2(600f, 500f));
        }

        private static TabStripButtonControl? StripOf(ArctisAurora.Core.ECS.EngineEntity.Entity entity, TabItemControl item)
        {
            if (entity is TabStripButtonControl strip && ReferenceEquals(strip.item, item)) return strip;
            foreach (ArctisAurora.Core.ECS.EngineEntity.Entity child in entity.children)
                if (StripOf(child, item) is TabStripButtonControl found) return found;
            return null;
        }

        // First, a line, More with two rows of its own, Last.
        private static void OpenMenu(Control on)
        {
            ContextMenuSubmenu more = new ContextMenuSubmenu { text = "More" };
            more.entries.Add(new ContextMenuButton("Inner one", () => ran += "one "));
            more.entries.Add(new ContextMenuButton("Inner two", () => ran += "two "));
            ContextMenus.Open(new List<ContextMenuEntry>
            {
                new ContextMenuButton("First", () => ran += "first "), new ContextMenuLine(), more, new ContextMenuButton("Last", () => ran += "last ")
            }, on, new Vector2(40f, 40f));
        }

        private static ContextMenuControl.Row RowOf(Control within, string text) => Rows(within).First(row => TextOf(row) == text);

        private static string TextOf(ContextMenuControl.Row row) => ((LabelControl)row.children[0]).text;

        private static string KeysOn(ContextMenuControl.Row row) => row.children.Count > 1 ? ((LabelControl)row.children[1]).text : "";

        // The row the keys are on, in the panel opened last that they are in.
        private static string Walked(Control within)
        {
            string walked = "";
            foreach (ContextMenuControl.Row row in Rows(within))
                if (((ContextMenuControl)row.parent).walker is KeyWalker walker && ReferenceEquals(walker.current, row)) walked = TextOf(row);
            return walked;
        }

        // Every row that looks hovered.
        private static string Lit(Control within)
        {
            string lit = "";
            foreach (ContextMenuControl.Row row in Rows(within))
                if (row.state > 0.5f) lit += TextOf(row) + " ";
            return lit;
        }

        // A settings row's caption and note.
        private static string Words(StackPanelControl rows, int row) =>
            $"{((LabelControl)((Control)rows.children[row]).children[0]).text}|{((LabelControl)((Control)rows.children[row]).children[1]).text}";

        private static ButtonControl? ResetOf(StackPanelControl rows, int row) =>
            ((Control)rows.children[row]).children[2] is ButtonControl button and not KeyCaptureControl ? button : null;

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
