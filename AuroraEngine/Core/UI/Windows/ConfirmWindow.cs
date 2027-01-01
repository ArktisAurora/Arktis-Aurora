using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI.Windows
{
    // One answer row of the open question.
    public readonly struct ConfirmAnswer : IListItem
    {
        public readonly int index;
        public readonly string caption;
        public readonly string detail;
        public readonly bool enabled;
        public readonly bool isCancel;
        public readonly bool isDanger;

        public object Key => index;
        public bool hasDetail => detail.Length > 0;

        public ConfirmAnswer(int index, string caption, string detail, bool enabled, bool isCancel, bool isDanger)
        {
            this.index = index;
            this.caption = caption;
            this.detail = detail;
            this.enabled = enabled;
            this.isCancel = isCancel;
            this.isDanger = isDanger;
        }
    }

    // Asks a question with a row per answer and an optional check line. One window per process,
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

        // the open question's answers, and what walks them by key
        private static KeyWalker? walker;
        private static (string caption, Action<bool>? answer)[] asked = Array.Empty<(string, Action<bool>?)>();

        public static bool isOpen { get; private set; }

        // A prompt at a time, as with the name prompt — a second ask would strand the first one's
        // callbacks. Each answer is handed the check line's state. The first of several answers cancels.
        public static void Ask(RenderWindow source, string message, string? check, params (string caption, Action<bool>? answer)[] answers) =>
            Open(source, message, check, null, false, answers);

        // The same, where every answer but the first deletes; detail says what deleting does.
        public static void AskDelete(RenderWindow source, string message, string? detail, params (string caption, Action<bool>? answer)[] answers) =>
            Open(source, message, null, detail, true, answers);

        private static unsafe void Open(RenderWindow source, string message, string? check, string? detail, bool isDelete,
            (string caption, Action<bool>? answer)[] answers)
        {
            if (isOpen || source == null) return;

            Build();
            _source = source;
            Fill(message, check, detail, isDelete, answers);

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

            // Cancel is the last row, where a delete question starts so that Enter alone deletes nothing
            walker = KeyWalker.Begin(_column, (Control)answerRow.children[isDelete ? ^1 : 0]);
            walker.onCancel = () => Give(0);
        }

        [A_XSDActionDependency("Confirm.Answer", "UI", "Answers the open question with the answer that was clicked")]
        public static void Answer()
        {
            if (isOpen && ItemList.TryItem(UIEngine.pressTarget, out ConfirmAnswer item)) Give(item.index);
        }

        private static void Give(int index)
        {
            if (asked[index].answer is not Action<bool> answer) return;

            bool isChecked = checkBox.isChecked;
            Hide();
            answer(isChecked);
        }

        // Closes the open question with no answer given.
        internal static void Close() => Hide();

        // Cleared before the callbacks, so a handler that asks again is not refused by the ask it
        // was called from.
        private static void Hide()
        {
            if (!isOpen) return;

            _window.os.Hide();
            isOpen = false;
            walker?.End();
            walker = null;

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

        // Writes the message, check line and answers for one ask, the cancelling answer last.
        private static void Fill(string message, string? check, string? detail, bool isDelete, (string caption, Action<bool>? answer)[] answers)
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
            {
                int index = (i + 1) % items.Length;
                bool isCancel = index == 0 && items.Length > 1;
                bool isDanger = isDelete && !isCancel;
                items[i] = new ConfirmAnswer(index, answers[index].caption, isDanger ? detail ?? string.Empty : string.Empty,
                    answers[index].answer != null, isCancel, isDanger);
            }
            answerRow.Fill<ConfirmAnswer>(items);

            _column.InvalidateLayout();
        }
    }
}
