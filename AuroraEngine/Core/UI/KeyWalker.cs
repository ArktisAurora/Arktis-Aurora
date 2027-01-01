using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;

namespace ArctisAurora.Core.UI
{
    // Walks the controls in a part of the tree by key, one highlit at a time with the look it has when hovered.
    // The one begun last that is in use has the keys.
    public sealed class KeyWalker
    {
        // the keybind group that has every key meanwhile
        internal const string group = "Menu";

        private static readonly List<KeyWalker> open = new List<KeyWalker>(4);
        private static readonly List<Control> found = new List<Control>(32);

        // the control shown highlit, the one around it that shows it too, and whether the pointer changed how they look
        private static Control? lit;
        private static Control? litAround;
        private static bool isStale;

        public Control within { get; private set; }
        public Control? current { get; private set; }

        // its place among the ones to walk, for when it is replaced
        private int index;

        // whether it is worked in now; null for always
        public Func<bool>? isUsed;

        // what Left, Right and Escape do, and what follows a move by key and the end
        public Action? onLeft;
        public Action? onRight;
        public Action? onCancel;
        public Action? onMoved;
        public Action? onEnded;

        private KeyWalker(Control within) => this.within = within;

        // Starts on the first control in or at first, or in the whole part for null.
        public static KeyWalker Begin(Control within, Control? first = null)
        {
            KeyWalker walker = new KeyWalker(within);
            open.Add(walker);
            walker.Walk(within, first);
            return walker;
        }

        // Moves on to another part of the tree.
        public void Walk(Control within, Control? first = null)
        {
            this.within = within;
            Control? start = first == null ? null : FirstIn(first);
            Collect(within);
            index = start == null ? 0 : Math.Max(0, found.IndexOf(start));
            current = found.Count > 0 ? found[index] : null;
            ScrollTo();
        }

        public void End()
        {
            if (!open.Remove(this)) return;

            onEnded?.Invoke();
        }

        // The walker that has the keys: none while a text box in it is typed in.
        private static KeyWalker? Active()
        {
            for (int i = open.Count - 1; i >= 0; i--)
            {
                KeyWalker walker = open[i];
                if (walker.within.destroyed || walker.isUsed?.Invoke() == false) continue;

                return UIEngine.activeControl is ITextField { isEditing: true } && walker.Holds(UIEngine.activeControl) ? null : walker;
            }
            return null;
        }

        internal static bool TakesKeys => Active() != null;

        private bool Holds(Control? control)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (ReferenceEquals(c, within)) return true;

            return false;
        }

        #region ---- finding ----
        private static void Collect(Control within)
        {
            found.Clear();
            CollectIn(within);
        }

        private static void CollectIn(Control control)
        {
            if (control.hidden) return;
            if (control.takesKeys)
            {
                found.Add(control);
                return;
            }

            List<Entity> parts = control.children;
            for (int i = 0; i < parts.Count; i++)
                if (parts[i] is Control part) CollectIn(part);
        }

        private static Control? FirstIn(Control control)
        {
            Collect(control);
            return found.Count > 0 ? found[0] : null;
        }
        #endregion

        #region ---- moving ----
        private void Move(int by)
        {
            Collect(within);
            if (found.Count == 0) return;

            int at = current == null ? -1 : found.IndexOf(current);
            index = at < 0 ? Math.Min(index, found.Count - 1) : (at + by + found.Count) % found.Count;
            current = found[index];
            ScrollTo();
            onMoved?.Invoke();
        }

        private void ScrollTo()
        {
            if (current == null) return;

            for (Control? c = current.parent as Control; c != null && !ReferenceEquals(c, within.parent); c = c.parent as Control)
                if (c is ScrollableControl scroll)
                {
                    scroll.ScrollIntoView(current.arrangedRect);
                    return;
                }
        }

        // The pointer went onto a control, or off every one for null: the highlight goes where it is.
        internal static void Hovered(Control? control)
        {
            if (Active() is not KeyWalker walker) return;

            isStale = true;
            if (!walker.Holds(control)) return;

            for (Control? c = control; c != null && !ReferenceEquals(c, walker.within); c = c.parent as Control)
            {
                Control? stop = c.takesKeys ? c : string.IsNullOrEmpty(c.stateBinding) ? null : FirstIn(c);
                if (stop == null) continue;

                // a row pointed at beside its controls keeps the one the keys are on
                if (!c.takesKeys && walker.current != null && found.Contains(walker.current)) return;

                Collect(walker.within);
                walker.current = stop;
                walker.index = Math.Max(0, found.IndexOf(stop));
                return;
            }
        }

        // Shows the highlight of the walker that has the keys, on what took its control's place when that is gone.
        internal static void Tick()
        {
            for (int i = open.Count - 1; i >= 0; i--)
                if (i < open.Count && open[i].within.destroyed) open[i].End();

            KeyWalker? walker = Active();
            if (walker != null && (walker.current == null || walker.current.destroyed || walker.current.hidden || !walker.current.takesKeys))
            {
                Collect(walker.within);
                walker.index = Math.Clamp(walker.index, 0, Math.Max(0, found.Count - 1));
                walker.current = found.Count > 0 ? found[walker.index] : null;
            }
            Light(walker);
        }

        private static void Light(KeyWalker? walker)
        {
            Control? shown = walker?.current;
            if (ReferenceEquals(shown, lit) && !isStale) return;

            if (!ReferenceEquals(shown, lit))
            {
                Control? around = walker == null ? null : Around(walker);
                bool isLeft = walker == null && IsPointed(lit);
                if (lit is { destroyed: false } && !isLeft) lit.ShowHovered(false);
                if (litAround is { destroyed: false } && !ReferenceEquals(litAround, around)) litAround.ShowHovered(false);
                lit = shown;
                litAround = around;
            }
            isStale = false;
            lit?.ShowHovered(true);
            litAround?.ShowHovered(true);
        }

        // The nearest control around the current one that has a look of its own for the pointer.
        private static Control? Around(KeyWalker walker)
        {
            for (Control? c = walker.current?.parent as Control; c != null && !ReferenceEquals(c, walker.within); c = c.parent as Control)
                if (!string.IsNullOrEmpty(c.stateBinding)) return c;

            return null;
        }

        private static bool IsPointed(Control? control)
        {
            for (Control? c = UIEngine.hovering; c != null && control != null; c = c.parent as Control)
                if (ReferenceEquals(c, control)) return true;

            return false;
        }
        #endregion

        #region ---- keys ----
        [A_XSDActionDependency("Walk.Up", "Input", "Highlights the row before in the open menu, question or settings")]
        private static void Up() => Active()?.Move(-1);

        [A_XSDActionDependency("Walk.Down", "Input", "Highlights the row after in the open menu, question or settings")]
        private static void Down() => Active()?.Move(1);

        [A_XSDActionDependency("Walk.Left", "Input", "Goes back from a submenu, or from the settings to their categories")]
        private static void Left() => Active()?.onLeft?.Invoke();

        [A_XSDActionDependency("Walk.Right", "Input", "Goes into the highlit submenu or category")]
        private static void Right() => Active()?.onRight?.Invoke();

        [A_XSDActionDependency("Walk.Take", "Input", "Does what a click on the highlit row does")]
        private static void Take()
        {
            if (Active()?.current is { destroyed: false } control) control.TakeByKey();
        }

        [A_XSDActionDependency("Walk.Cancel", "Input", "Closes the open menu or cancels the question")]
        private static void Cancel() => Active()?.onCancel?.Invoke();
        #endregion
    }
}
