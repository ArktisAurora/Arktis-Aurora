using ArctisAurora.Core.Commands;
using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.Controls
{
    // One line of the console, numbered from the first it ever showed.
    public readonly struct ConsoleLine : IListItem
    {
        public readonly string text;
        private readonly long number;

        public object Key => number;

        public ConsoleLine(long number, string text)
        {
            this.number = number;
            this.text = text;
        }
    }

    // The command console across the top of the primary window: reply rows over an input line, hosted as the window
    // root's last child so it paints over the tree and is hit first.
    [A_XSDType("Console", "UI")]
    public sealed class ConsoleControl : StackPanelControl
    {
        [A_XSDElementProperty("MaxRows", "UI", "How many lines it keeps; the oldest is dropped for a new one.")]
        public int maxRows;

        private ScrollableControl output = null!;
        private ContainerControl list = null!;

        // the lines shown, oldest first, and how many there ever were
        private ConsoleLine[] lines = null!;
        private int count;
        private long added;

        // the frame the newest line came in, to scroll to it once it has been laid out
        private long addedFrame;

        internal static ConsoleControl? current { get; private set; }
        internal TextBoxControl input { get; private set; } = null!;
        internal IReadOnlyList<Entity> rows => list.children;

        [A_XSDActionDependency("Console.Toggle", "Input", "Opens or closes the command console over the primary window")]
        public static void Toggle()
        {
            WindowRoot root = Engine.primary.ui.uiRoot;
            if (root == null) return;

            if (current != null && ReferenceEquals(current.parent, root))
            {
                if (ReferenceEquals(UIEngine.activeControl, current.input)) UIEngine.SetActiveControl(null!);
                root.RemoveChild(current);
                return;
            }

            if (current == null || current.parent != null) current = Create();
            root.AddChild(current);
            current.FocusInput();
        }

        // The console its document describes, ready for a line.
        private static ConsoleControl Create()
        {
            ConsoleControl console = (ConsoleControl)ParseXML("console");
            console.output = (ScrollableControl)console.FindByName("Console.Output");
            console.list = (ContainerControl)console.FindByName("Console.Lines");
            console.lines = new ConsoleLine[console.maxRows];
            console.input = (TextBoxControl)console.FindByName("Console.Input");
            console.input.onCommit = console.Submit;
            console.input.onCancel = Toggle;
            return console;
        }

        private void FocusInput()
        {
            UIEngine.SetActiveControl(input);
            input.Focus();
        }

        private void Submit(string line)
        {
            input.text = string.Empty;
            if (line.Trim().Length > 0)
            {
                Add("> " + line);
                ShowLines();
                CommandConsole.Execute(line, reply =>
                {
                    if (reply.Length == 0) return;

                    foreach (string text in reply.Split('\n')) Add(text);
                    ShowLines();
                });
            }
            FocusInput();
        }

        private void Add(string text)
        {
            if (count == lines.Length)
            {
                count--;
                Array.Copy(lines, 1, lines, 0, count);
            }
            lines[count++] = new ConsoleLine(added++, text);
        }

        private void ShowLines()
        {
            list.Fill<ConsoleLine>(lines.AsSpan(0, count));
            addedFrame = WorkScheduler.Frame;
            SetTicking(true);
        }

        public override void OnTick()
        {
            base.OnTick();
            if (WorkScheduler.Frame <= addedFrame) return;

            output.ScrollIntoView(((Control)list.children[^1]).arrangedRect);
            SetTicking(false);
        }
    }
}
