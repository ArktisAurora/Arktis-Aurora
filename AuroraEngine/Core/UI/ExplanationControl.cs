using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI
{
    // Says beside a control what using it does, and which keys do the same. One per window.
    [A_XSDType("Explanation", "UI")]
    public sealed class ExplanationControl : HoverCardControl
    {
        // its parts
        private readonly RevealControl card;
        private readonly LabelControl cannot;
        private readonly LabelControl words;
        private readonly LabelControl keys;

        private double due = double.PositiveInfinity;

        public override bool IsOpen => !card.hidden;
        protected override double Due => due;
        protected override CardSide Side => owner?.explanationSide ?? CardSide.Under;

        // what it says
        internal string ShownWords => words.text;
        internal string ShownKeys => keys.hidden ? "" : keys.text;
        internal bool SaysCannot => !cannot.hidden;

        public ExplanationControl()
        {
            ControlParts.Build(this);
            card = (RevealControl)FindByName("Explanation.Card");
            cannot = (LabelControl)FindByName("Explanation.Cannot");
            words = (LabelControl)FindByName("Explanation.Words");
            keys = (LabelControl)FindByName("Explanation.Keys");
        }

        // The one in a control's window, made on the first ask; null for a control in no window.
        internal static ExplanationControl? In(Control control)
        {
            if (UIEngine.WindowOf(control)?.ui.uiRoot is not WindowRoot root) return null;

            for (int i = root.children.Count - 1; i >= 0; i--)
                if (root.children[i] is ExplanationControl made) return made;

            ExplanationControl added = new ExplanationControl();
            root.AddChild(added);
            return added;
        }

        protected override void OnRest(Control on, int part, bool swaps) => due = Engine.totalTime + (swaps ? 0f : delay);

        protected override void OnDue()
        {
            due = double.PositiveInfinity;
            string bound = KeysOf(owner!.explanationKeys);
            words.text = owner.explanation;
            keys.text = bound;
            SetShown(keys, bound.Length > 0);
            SetShown(cannot, !owner.canBeUsed);
            Open(card);
            InvalidateLayout();
        }

        protected override void OnLeave()
        {
            due = double.PositiveInfinity;
            Shut(card);
        }

        private static void SetShown(Control piece, bool isShown)
        {
            if (piece.hidden != isShown) return;
            if (isShown) piece.Show(); else piece.Hide();
        }

        #region ---- keys ----
        // The keys of the first of some actions that has any, as they are bound now.
        private static string KeysOf(string actions)
        {
            if (actions.Length == 0) return "";

            IReadOnlyList<KeybindDefinition> binds = InputHandler.instance.gestureMatcher.ActiveBinds;
            foreach (Range range in actions.AsSpan().Split(','))
            {
                ReadOnlySpan<char> action = actions.AsSpan()[range].Trim();
                for (int i = 0; i < binds.Count; i++)
                    if (action.SequenceEqual(binds[i].actionName)) return Written(binds[i]);
            }
            return "";
        }

        // The keys of an action by the method it runs, as they are bound now; empty with none.
        internal static string KeysOf(Action action)
        {
            IReadOnlyList<KeybindDefinition> binds = InputHandler.instance.gestureMatcher.ActiveBinds;
            for (int i = 0; i < binds.Count; i++)
                if (action.Equals(binds[i].action)) return Written(binds[i]);

            return "";
        }

        private static string Written(KeybindDefinition bind)
        {
            string held = "";
            for (int i = 0; i < bind.modifiers.Count; i++) held += NameOf(bind.modifiers[i].key) + "+";
            return held + NameOf(bind.trigger);
        }

        internal static string NameOf(Keys key) => key switch
        {
            Keys.LeftControl or Keys.RightControl => GestureMatcher.commandIsControl ? "Cmd" : "Ctrl",
            Keys.LeftShift or Keys.RightShift => "Shift",
            Keys.LeftAlt or Keys.RightAlt => "Alt",
            Keys.LeftSuper or Keys.RightSuper => GestureMatcher.commandIsControl ? "Cmd" : "Win",
            >= Keys.Num0 and <= Keys.Num9 => ((char)('0' + (key - Keys.Num0))).ToString(),
            Keys.Apostrophe => "'",
            Keys.Comma => ",",
            Keys.Minus => "-",
            Keys.Period => ".",
            Keys.Slash => "/",
            Keys.Semicolon => ";",
            Keys.Equal => "=",
            Keys.LeftBracket => "[",
            Keys.Backslash => "\\",
            Keys.RightBracket => "]",
            Keys.PageUp => "Page Up",
            Keys.PageDown => "Page Down",
            _ => key.ToString()
        };
        #endregion

        #region ---- layout ----
        protected override Vector2 MeasureCard(Vector2 window)
        {
            card.Measure(new Vector2(window.X, float.MaxValue));
            return ((Control)card.children[0]).DesiredSize;
        }

        protected override void ArrangeCard(LayoutRect room) => card.Arrange(new LayoutRect(room.x, room.y, room.width, card.DesiredSize.Y));
        #endregion
    }
}
