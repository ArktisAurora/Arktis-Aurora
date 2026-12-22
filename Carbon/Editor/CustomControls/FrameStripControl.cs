using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;
using System.Numerics;

namespace Carbon.Editor.CustomControls
{
    // One lane per thread, one bar per frame, height against that lane's longest frame. More frames
    // than bars means a bar covers a run of them and stands for the longest one in it, so a spike
    // never averages away.
    [A_XSDType("FrameStrip", "UI")]
    public class FrameStripControl : ContainerControl
    {
        #region properties
        // lane metrics
        [A_XSDElementProperty("MaxBars", "UI", "Most bars a lane draws; beyond it one bar covers several frames.")]
        public int maxBars;

        [A_XSDElementProperty("LaneSpacing", "UI", "Space between lanes in pixels.")]
        public float laneSpacing;

        [A_XSDElementProperty("LabelWidth", "UI", "Width of the thread name column in pixels.")]
        public float labelWidth;

        [A_XSDElementProperty("BarGap", "UI", "Space between bars in pixels.")]
        public float barGap;
        #endregion

        // What a bar's looks depend on.
        private readonly struct BarPart
        {
            public readonly bool isSelected;

            public BarPart(bool isSelected)
            {
                this.isSelected = isSelected;
            }
        }

        // what it draws, in FrameStrip.ui.axml
        private readonly PartsControl bars;
        private readonly PartsControl laneNames;

        // A thread's row, and which frame each of its bars stands for.
        private sealed class Lane
        {
            public string name = string.Empty;
            public CapturedThread? thread;
            public int[] frames = Array.Empty<int>();
            public long[] durations = Array.Empty<long>();
            public int columns = 1;
            public long longest = 1;
            public long reference;
        }

        private readonly List<Lane> _lanes = new List<Lane>();

        // selection
        private CapturedThread? _selectedThread;
        private int _selectedFrame = -1;

        // alignment against the counterpart
        private int _offset;
        private float _referenceScale;

        public Action<CapturedThread, int>? onFrameSelected;

        public CaptureSession? Session { get; private set; }

        public CapturedThread? SelectedThread => _selectedThread;

        public FrameStripControl()
        {
            ParseXML("frame-strip", this);
            bars = (PartsControl)FindByName("FrameStrip.Bars");
            laneNames = (PartsControl)FindByName("FrameStrip.LaneNames");
        }

        // Replaces every lane. A counterpart lines lanes and frame columns up with the strip it is compared against.
        public void SetSession(CaptureSession? session, CaptureSession? counterpart = null)
        {
            _lanes.Clear();
            _selectedThread = null;
            _selectedFrame = -1;
            Session = session;

            if (session != null)
            {
                List<string> names = new List<string>();
                foreach (CapturedThread thread in session.threads)
                    if (thread.frames.Count > 0) names.Add(thread.thread);
                if (counterpart != null)
                    foreach (CapturedThread thread in counterpart.threads)
                        if (thread.frames.Count > 0 && !names.Contains(thread.thread)) names.Add(thread.thread);
                names.Sort(StringComparer.Ordinal);

                foreach (string name in names)
                    _lanes.Add(BuildLane(name, Find(session, name), counterpart != null ? Find(counterpart, name) : null));
            }

            InvalidateLayout();
        }

        private static CapturedThread? Find(CaptureSession session, string name) =>
            session.threads.Find(t => t.thread == name && t.frames.Count > 0);

        private Lane BuildLane(string name, CapturedThread? thread, CapturedThread? other)
        {
            int columns = Math.Max(1, Math.Max(thread?.frames.Count ?? 0, other?.frames.Count ?? 0));
            int count = Math.Min(columns, Math.Max(1, maxBars));

            Lane lane = new Lane
            {
                name = name,
                thread = thread,
                columns = columns,
                frames = new int[count],
                durations = new long[count]
            };

            if (other != null)
                foreach (CapturedFrame frame in other.frames)
                    if (frame.duration > lane.reference) lane.reference = frame.duration;

            Bucket(lane);
            return lane;
        }

        private int From(Lane lane, int bar) => (int)((long)bar * lane.columns / lane.frames.Length) - _offset;

        // one bucket per bar, standing for its longest frame
        private void Bucket(Lane lane)
        {
            lane.longest = 1;

            for (int bar = 0; bar < lane.frames.Length; bar++)
            {
                int from = From(lane, bar);
                int to = From(lane, bar + 1);
                if (to <= from) to = from + 1;

                int peak = -1;
                if (lane.thread != null)
                    for (int i = Math.Max(0, from); i < to && i < lane.thread.frames.Count; i++)
                        if (peak < 0 || lane.thread.frames[i].duration > lane.thread.frames[peak].duration) peak = i;

                lane.frames[bar] = peak;
                lane.durations[bar] = peak >= 0 ? lane.thread!.frames[peak].duration : 0;
                if (lane.durations[bar] > lane.longest) lane.longest = lane.durations[bar];
            }
        }

        // Shifts this strip's frames right by offset columns, keeping its bars.
        public void SetOffset(int offset)
        {
            _offset = offset;
            foreach (Lane lane in _lanes)
                Bucket(lane);

            InvalidateLayout();
        }

        // Lane heights against the lane's own longest frame at 0, the counterpart's at 1.
        public void SetReferenceScale(float scale)
        {
            _referenceScale = Math.Clamp(scale, 0f, 1f);
            InvalidateLayout();
        }

        private static int Peak(Lane lane)
        {
            int bar = 0;
            for (int i = 1; i < lane.durations.Length; i++)
                if (lane.durations[i] > lane.durations[bar]) bar = i;
            return bar;
        }

        // Reports the longest frame of the first lane, so the views below open on something worth looking at.
        public void SelectPeak()
        {
            Lane? lane = _lanes.Find(l => l.thread != null);
            if (lane != null) Select(lane, lane.frames[Peak(lane)]);
        }

        private void Select(Lane lane, int frame)
        {
            if (lane.thread == null || frame < 0) return;

            Mark(lane.thread, frame);
            onFrameSelected?.Invoke(lane.thread, frame);
        }

        // Highlights the bar holding a frame without reporting it; null clears.
        public void Mark(CapturedThread? thread, int frame)
        {
            _selectedThread = thread;
            _selectedFrame = frame;
            InvalidateArrange();
        }

        private bool IsSelected(Lane lane, int bar) =>
            _selectedThread != null && lane.thread == _selectedThread && _selectedFrame >= From(lane, bar) && _selectedFrame < From(lane, bar + 1);

        // The bars are not hit-testable, so the strip maps the point itself.
        public override bool OnPointerPress(PointerEvent e)
        {
            if (e.button != PointerEvent.leftButton || _lanes.Count == 0) return base.OnPointerPress(e);

            LayoutRect inner = arrangedRect.Shrink(padding);
            float laneHeight = LaneHeight(inner);
            if (laneHeight <= 0) return true;

            int laneIndex = (int)((e.point.Y - inner.y) / (laneHeight + laneSpacing));
            if (laneIndex < 0 || laneIndex >= _lanes.Count) return true;

            Lane lane = _lanes[laneIndex];
            float plotX = inner.x + labelWidth;
            float plotWidth = MathF.Max(1, inner.Right - plotX);

            int bar = (int)((e.point.X - plotX) / plotWidth * lane.frames.Length);
            Select(lane, lane.frames[Math.Clamp(bar, 0, lane.frames.Length - 1)]);
            return true;
        }

        private float LaneHeight(LayoutRect inner) =>
            (inner.height - laneSpacing * MathF.Max(0, _lanes.Count - 1)) / MathF.Max(1, _lanes.Count);

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            Vector2 size = base.MeasureCore(availableSize);

            foreach (Entity child in children)
                if (child is Control control) control.Measure(size);

            return size;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            bars.Arrange(finalRect);
            laneNames.Arrange(finalRect);

            LayoutRect inner = finalRect.Shrink(padding);
            float laneHeight = LaneHeight(inner);
            float plotX = inner.x + labelWidth;
            float plotWidth = MathF.Max(1, inner.Right - plotX);

            for (int i = 0; i < _lanes.Count; i++)
            {
                Lane lane = _lanes[i];
                float top = inner.y + i * (laneHeight + laneSpacing);

                PartsControl.PlaceTop(laneNames.Next(new TextPart(lane.name)), new LayoutRect(inner.x, top, labelWidth, laneHeight));

                float longest = lane.reference > 0 ? lane.longest + (lane.reference - lane.longest) * _referenceScale : lane.longest;
                float slot = plotWidth / lane.frames.Length;
                for (int bar = 0; bar < lane.frames.Length; bar++)
                {
                    if (lane.frames[bar] < 0) continue;

                    float height = MathF.Min(laneHeight, MathF.Max(1, laneHeight * lane.durations[bar] / longest));
                    bars.Next(new BarPart(IsSelected(lane, bar))).Arrange(new LayoutRect(
                        plotX + bar * slot,
                        top + laneHeight - height,
                        MathF.Max(1, slot - barGap),
                        height));
                }
            }

            bars.Settle(finalRect);
            laneNames.Settle(finalRect);
        }
    }
}
