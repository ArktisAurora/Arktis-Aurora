using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;

namespace ArctisAurora.Tests
{
    internal static class ConsoleTests
    {
        [A_XSDActionDependency("Console.ToggleAndAnswer", "Test")]
        private static IEnumerator<int> ToggleAndAnswer(TestContext t)
        {
            WindowRoot root = t.Show(new StackPanelControl());
            yield return 1;

            ConsoleControl.Toggle();
            ConsoleControl? console = ConsoleControl.current;
            t.Check(console != null && ReferenceEquals(root.children[^1], console), "Toggle attaches the console as the root's last child");
            t.Check(console != null && ReferenceEquals(UIEngine.activeControl, console.input), "its input line takes the focus");
            yield return 2;
            if (console == null) yield break;

            console.input.text = "Help";
            console.input.Commit();
            yield return 3;

            t.Check(((LabelControl)console.rows[0]).text == "> Help", "the console keeps the whole list, from the echoed line on");
            bool listsQuit = false;
            for (int i = 0; i < console.rows.Count; i++) listsQuit |= ((LabelControl)console.rows[i]).text == "Quit";
            t.Check(listsQuit, "Help adds a row per command, Quit among them");
            t.Check(ShowsAbove((Control)console.rows[^1], console.input), "the newest row shows above the input line");
            t.Check(ReferenceEquals(UIEngine.activeControl, console.input) && console.input.text.Length == 0,
                "the input is cleared and keeps the focus after Enter");

            console.input.text = "Wait 0";
            console.input.Commit();
            yield return 4;
            t.Check(((LabelControl)console.rows[^1]).text == "> Wait 0", "a line with no reply adds only its echo");

            ConsoleControl.Toggle();
            t.Check(console.parent == null, "Toggle again detaches it");
            t.Check(UIEngine.activeControl == null, "closing takes the focus off the hidden input");
        }

        // Whether a row is drawn, and not under the input line.
        private static bool ShowsAbove(Control row, Control input) =>
            row.arrangedRect.Overlaps(row.ClipRect) && row.arrangedRect.Bottom <= input.arrangedRect.y;
    }
}
