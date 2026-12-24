using ArctisAurora.Core.Animation;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    // Where a view of a list shows a task.
    public readonly record struct ShownTask(PlannerTicket ticket, LayoutRect rect);

    // A task on its way from one view to the next; strength falls to 0 for one the next view does not show.
    public readonly struct TaskGhost
    {
        public readonly string text;
        public readonly string color;
        public readonly float strength;

        public TaskGhost(string text, string color, float strength)
        {
            this.text = text;
            this.color = color;
            this.strength = strength;
        }
    }

    // Eases one view of a list into the next: the old one fades out under a cover and the new one in, while the tasks in
    // view move over it from their old places to their new ones. Its parts are in Controls.ui.axml.
    [A_XSDType("ViewSwitch", "UI")]
    public sealed class ViewSwitchControl : ContainerControl
    {
        private readonly Control cover;
        private readonly PartsControl ghosts;

        // the tasks of the old view, and where the new one shows them; empty for one it does not
        private readonly List<ShownTask> from = new List<ShownTask>(64);
        private readonly List<ShownTask> found = new List<ShownTask>(64);
        private LayoutRect[] to = Array.Empty<LayoutRect>();

        private Action<List<ShownTask>>? gather;
        private Func<PlannerTicket, string>? colorOf;
        private Action? change;
        private Action? ended;

        // frames until the new view has its layout
        private int settling;

        // Whether a switch is on its way.
        public bool isRunning { get; private set; }

        // how far the tasks have moved, 0 to 1
        [A_XSDElementProperty("Amount", "UI", "How far the tasks have moved to their new places, from 0 to 1.")]
        [A_Animatable(typeof(ArrangeData), nameof(ArrangeData.reveal), LayoutChange.Arrange)]
        public float reveal
        {
            get => arrange.reveal;
            set
            {
                arrange.reveal = value;
                InvalidateArrange();
            }
        }

        public ViewSwitchControl()
        {
            ControlParts.Build(this);
            cover = FindByName("ViewSwitch.Cover");
            ghosts = (PartsControl)FindByName("ViewSwitch.Ghosts");
            Hide();
        }

        // Changes the view under the cover; gather reads where the shown view has its tasks, before and after. A switch
        // still on its way ends first.
        public void Run(Action<List<ShownTask>> gather, Func<PlannerTicket, string> colorOf, Action change, Action? ended = null)
        {
            Finish();
            this.gather = gather;
            this.colorOf = colorOf;
            this.change = change;
            this.ended = ended;
            from.Clear();
            gather(from);
            if (to.Length < from.Count) to = new LayoutRect[from.Count];
            for (int i = 0; i < from.Count; i++) to[i] = from[i].rect;

            isRunning = true;
            reveal = 0f;
            Show();
            SetTicking(true);
            Animations.Play(cover, "view-cover", false, Change);
        }

        // Ends the switch at once, on the new view.
        public void Finish()
        {
            if (!isRunning) return;

            isRunning = false;
            settling = 0;
            Animations.StopAll(cover);
            Animations.StopAll(this);
            Action? pending = change;
            Action? last = ended;
            change = null;
            ended = null;
            gather = null;
            from.Clear();
            SetTicking(false);
            Hide();
            pending?.Invoke();
            last?.Invoke();
        }

        public override void OnDestroy()
        {
            ended?.Invoke();
            ended = null;
            base.OnDestroy();
        }

        private void Change()
        {
            Action? pending = change;
            change = null;
            settling = 2;
            pending?.Invoke();
        }

        public override void OnTick()
        {
            base.OnTick();
            if (settling == 0) return;
            if (--settling > 0)
            {
                WorkScheduler.RequestFrameAt(Engine.totalTime + 0.001);
                return;
            }

            found.Clear();
            gather!(found);
            for (int i = 0; i < from.Count; i++)
            {
                to[i] = LayoutRect.Empty;
                for (int k = 0; k < found.Count; k++)
                    if (ReferenceEquals(found[k].ticket, from[i].ticket))
                    {
                        to[i] = found[k].rect;
                        break;
                    }
            }
            Animations.Play(cover, "view-uncover", false);
            Animations.Play(this, "view-move", false, Finish);
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            arrange.desired = Vector2.Zero;
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            cover.Measure(new Vector2(finalRect.width, finalRect.height));
            cover.Arrange(finalRect);
            ghosts.Arrange(finalRect);

            float moved = reveal;
            for (int i = 0; i < from.Count; i++)
            {
                bool isLeaving = to[i].width <= 0f;
                LayoutRect a = from[i].rect;
                LayoutRect b = isLeaving ? a : to[i];
                Control ghost = ghosts.Next(new TaskGhost(from[i].ticket.name, colorOf!(from[i].ticket), isLeaving ? 1f - moved : 1f));
                LayoutRect rect = new LayoutRect(float.Lerp(a.x, b.x, moved), float.Lerp(a.y, b.y, moved),
                    float.Lerp(a.width, b.width, moved), float.Lerp(a.height, b.height, moved));
                ghost.Measure(new Vector2(rect.width, rect.height));
                ghost.Arrange(rect);
            }
            ghosts.Settle(finalRect);
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
    }
}
