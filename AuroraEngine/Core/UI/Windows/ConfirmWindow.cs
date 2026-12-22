using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI.Windows
{
    // One answer button of the open question.
    public readonly struct ConfirmAnswer : IListItem
    {
        public readonly int index;
        public readonly string caption;
        public readonly bool enabled;

        public object Key => index;

        public ConfirmAnswer(int index, string caption, bool enabled)
        {
            this.index = index;
            this.caption = caption;
            this.enabled = enabled;
        }
    }

    // Asks a question with a row of answers and an optional check line. One window per process,
    // built on the first ask and hidden between them, the same shape as NoteNameWindow.
    public static class ConfirmWindow
    {
        private const string windowName = "confirm";
        private const string document = "confirm";

        private static RenderWindow _window = null!;
        private static RenderWindow? _source;
        private static StackPanelControl _column = null!;
        private static LabelControl messageLabel = null!;
        private static StackPanelControl checkLine = null!;
        private static CheckBoxControl checkBox = null!;
        private static LabelControl checkLabel = null!;
        private static StackPanelControl answerRow = null!;

        // the open question's answers
        private static (string caption, Action<bool>? answer)[] asked = Array.Empty<(string, Action<bool>?)>();

        public static bool isOpen { get; private set; }

        public static void Ask(RenderWindow source, string message, Action onConfirm, Action? onCancel) =>
            Ask(source, message, null,
                ("Cancel", _ => onCancel?.Invoke()),
                ("Confirm", _ => onConfirm()));

        // A prompt at a time, as with the name prompt — a second ask would strand the first one's
        // callbacks. Each answer is handed the check line's state.
        public static unsafe void Ask(RenderWindow source, string message, string? check, params (string caption, Action<bool>? answer)[] answers)
        {
            if (isOpen || source == null) return;

            Build();
            _source = source;
            Fill(message, check, answers);

            float least = _window.ui.uiRoot.preferredWidth;
            Vector2 size = _column.Measure(new Vector2(least, float.MaxValue));
            uint width = UIScaling.ToPixels(source, Math.Max((uint)least, (uint)MathF.Ceiling(size.X)));
            uint height = UIScaling.ToPixels(source, (uint)MathF.Ceiling(size.Y));
            _window.os.Resize(width, height);
            UIScaling.Apply(_window);

            AGlfwWindow._glfw.GetWindowPos(source.os.handle, out int sx, out int sy);
            AGlfwWindow._glfw.GetWindowSize(source.os.handle, out int sw, out int sh);
            _window.os.SetPosition(sx + (sw - (int)width) / 2, sy + (sh - (int)height) / 2);

            _window.os.Show();
            _window.os.Focus();
            _window.os.SeedIsInWindow();

            isOpen = true;
        }

        [A_XSDActionDependency("Confirm.Answer", "UI", "Answers the open question with the answer that was clicked")]
        public static void Answer()
        {
            if (!isOpen || !ItemList.TryItem(UIEngine.pressTarget, out ConfirmAnswer item)) return;

            Action<bool> answer = asked[item.index].answer!;
            bool isChecked = checkBox.isChecked;
            Hide();
            answer(isChecked);
        }

        // Cleared before the callbacks, so a handler that asks again is not refused by the ask it
        // was called from.
        private static void Hide()
        {
            if (!isOpen) return;

            _window.os.Hide();
            isOpen = false;

            _source?.os.Focus();
            _source = null;
        }

        private static void Build()
        {
            if (_window != null) return;

            WindowRoot root = (WindowRoot)Control.ParseXML(document);
            _window = Engine.OpenMenuWindow(windowName, (uint)root.preferredWidth, (uint)root.preferredHeight);
            _window.ui.uiRoot = root;

            _column = (StackPanelControl)root.FindByName("Column");
            messageLabel = (LabelControl)root.FindByName("Message");
            checkLine = (StackPanelControl)root.FindByName("CheckLine");
            checkBox = (CheckBoxControl)root.FindByName("Check");
            checkLabel = (LabelControl)root.FindByName("CheckText");
            answerRow = (StackPanelControl)root.FindByName("Answers");
        }

        // Writes the message, check line and answers for one ask.
        private static void Fill(string message, string? check, (string caption, Action<bool>? answer)[] answers)
        {
            messageLabel.text = message ?? string.Empty;

            checkBox.isChecked = false;
            if (check != null)
            {
                checkLabel.text = check;
                checkLine.Show();
            }
            else checkLine.Hide();

            asked = answers;
            ConfirmAnswer[] items = new ConfirmAnswer[answers.Length];
            for (int i = 0; i < items.Length; i++)
                items[i] = new ConfirmAnswer(i, answers[i].caption, answers[i].answer != null);
            answerRow.Fill<ConfirmAnswer>(items);

            _column.InvalidateLayout();
        }
    }
}
