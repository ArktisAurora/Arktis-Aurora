using System.Runtime.InteropServices;
using System.Text;
using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;

namespace Carbon.Editor.CustomControls
{
    public enum ZoneItemKind { Heading, Separator, Gone, Pool, Zone, Compared }

    // One row of the zone table, known by its place; its kind says which of its texts it has.
    public readonly struct ZoneItem : IListItem
    {
        private readonly int place;
        private readonly ZoneItemKind kind;
        public readonly string name;
        public readonly string total;
        public readonly string detail;
        public readonly int depth;

        // the change against the baseline, in the one of these that fits it
        public string slower { get; init; } = string.Empty;
        public string faster { get; init; } = string.Empty;
        public string unchanged { get; init; } = string.Empty;

        public bool isHeading => kind == ZoneItemKind.Heading;
        public bool isSeparator => kind == ZoneItemKind.Separator;
        public bool isGone => kind == ZoneItemKind.Gone;
        public bool isPool => kind == ZoneItemKind.Pool;
        public bool isCompared => kind == ZoneItemKind.Compared;
        public object Key => place;

        public ZoneItem(int place, ZoneItemKind kind, string name = "", string total = "", string detail = "", int depth = 0)
        {
            this.place = place;
            this.kind = kind;
            this.name = name;
            this.total = total;
            this.detail = detail;
            this.depth = depth;
        }
    }

    // Every zone of a capture, per thread, longest first — the numbers the one-second report prints,
    // but over the whole file. Rolled up from the span stream, which records every instance, so a
    // zone that re-enters itself totals more here than the report's outermost-only rule gives it.
    [A_XSDType("ZoneTable", "UI")]
    public class ZoneTableControl : ScrollableControl
    {
        // one zone over a whole capture, plus where it sits in the nesting
        private struct Rolled
        {
            public long calls;
            public long total;
            public long bytes;
            public long min;
            public long max;
            public int depth;
            public string parent;
        }

        // one data pool over a whole capture
        private struct RolledPool
        {
            public long min;
            public long max;
            public long last;
            public long capacity;
            public long bytes;
        }

        // the rows, in ZoneTable.ui.axml, and what they show
        private readonly ContainerControl rows;
        private readonly List<ZoneItem> items = new List<ZoneItem>(64);
        private CaptureSession? _session;
        private CaptureSession? _baseline;

        public ZoneTableControl()
        {
            ParseXML("zone-table", this);
            rows = (ContainerControl)FindByName("ZoneTable.Rows");
        }

        public void SetSession(CaptureSession session)
        {
            _session = session;
            items.Clear();

            if (_baseline != null) Add(ZoneItemKind.Heading, $"compared with {_baseline.name}");

            bool first = true;
            foreach (CapturedThread thread in session.threads)
            {
                if (!first) Add(ZoneItemKind.Separator);
                first = false;
                Fill(thread, _baseline?.threads.Find(t => t.thread == thread.thread));
                Pools(thread);
            }

            if (_baseline != null)
                foreach (CapturedThread gone in _baseline.threads)
                    if (!session.threads.Exists(t => t.thread == gone.thread))
                    {
                        Add(ZoneItemKind.Separator);
                        Add(ZoneItemKind.Heading, $"{gone.thread} — only in baseline");
                    }

            rows.Fill<ZoneItem>(CollectionsMarshal.AsSpan(items));
        }

        private void Add(ZoneItemKind kind, string name = "", string total = "", string detail = "") =>
            items.Add(new ZoneItem(items.Count, kind, name, total, detail));

        // Compares every session shown after this against the baseline, or stops comparing on null.
        public void SetBaseline(CaptureSession? baseline)
        {
            _baseline = baseline;
            if (_session != null) SetSession(_session);
        }

        private void Fill(CapturedThread thread, CapturedThread? baseThread)
        {
            Dictionary<(string zone, string name), long> counters = new Dictionary<(string, string), long>();
            Dictionary<string, Rolled> zones = Roll(thread, counters, out long threadBytes);
            Dictionary<string, Rolled>? baseZones = baseThread != null
                ? Roll(baseThread, new Dictionary<(string, string), long>(), out _)
                : null;

            string compared = _baseline == null ? "" : baseThread != null ? $" vs {baseThread.frames.Count}" : ", not in baseline";
            Add(ZoneItemKind.Heading, $"{thread.thread} — {thread.frames.Count} frames{compared}, {CapturedThread.Bytes(threadBytes)} allocated{(thread.dropped > 0 ? $", {thread.dropped} dropped" : "")}{(thread.truncated ? ", truncated" : "")}");

            HashSet<string> emitted = new HashSet<string>();
            Emit(thread, zones, counters, string.Empty, 0, emitted, baseThread, baseZones);

            // A zone whose parent never became a row would otherwise vanish from a diagnostic table.
            foreach (KeyValuePair<string, Rolled> zone in zones.OrderByDescending(z => z.Value.total))
                if (emitted.Add(zone.Key))
                    AddZone(thread, zone.Key, zone.Value, counters, 0, baseThread, baseZones);

            if (baseThread == null || baseZones == null) return;

            foreach (KeyValuePair<string, Rolled> zone in baseZones.OrderByDescending(z => z.Value.total))
                if (!zones.ContainsKey(zone.Key))
                    Add(ZoneItemKind.Gone, $"{zone.Key} — gone, was {PerFrame(baseThread, zone.Value.total):F2}ms/f");
        }

        // Every data pool the thread recorded, with its item range and peak size.
        private void Pools(CapturedThread thread)
        {
            if (thread.pools.Count == 0) return;

            Dictionary<int, RolledPool> pools = new Dictionary<int, RolledPool>();
            foreach (CapturedPool pool in thread.pools)
            {
                if (!pools.TryGetValue(pool.name, out RolledPool rolled))
                    rolled = new RolledPool { min = long.MaxValue };

                rolled.min = Math.Min(rolled.min, pool.count);
                rolled.max = Math.Max(rolled.max, pool.count);
                rolled.last = pool.count;
                rolled.capacity = Math.Max(rolled.capacity, pool.capacity);
                rolled.bytes = Math.Max(rolled.bytes, pool.bytes);
                pools[pool.name] = rolled;
            }

            Add(ZoneItemKind.Heading, "pools");

            foreach (KeyValuePair<int, RolledPool> pool in pools)
                Add(ZoneItemKind.Pool, thread.NameOf(pool.Key), CapturedThread.Bytes(pool.Value.bytes),
                    $"items {pool.Value.min}-{pool.Value.max}, last {pool.Value.last}, capacity {pool.Value.capacity}");
        }

        // Every zone of one thread over the whole capture, and its counters into the table given.
        private static Dictionary<string, Rolled> Roll(CapturedThread thread,
            Dictionary<(string zone, string name), long> counters, out long threadBytes)
        {
            Dictionary<string, Rolled> zones = new Dictionary<string, Rolled>();

            // Spans arrive in pre-order, so whatever is open one level up is the parent.
            string[] open = new string[32];
            threadBytes = 0;

            foreach (CapturedFrame frame in thread.frames)
            {
                threadBytes += frame.bytes;

                for (int i = 0; i < frame.spanCount; i++)
                {
                    CapturedSpan span = thread.spans[frame.firstSpan + i];
                    long elapsed = span.end - span.begin;
                    string name = thread.NameOf(span.name);

                    while (span.depth >= open.Length) Array.Resize(ref open, open.Length * 2);
                    open[span.depth] = name;

                    zones.TryGetValue(name, out Rolled rolled);
                    if (rolled.calls == 0)
                    {
                        rolled.min = elapsed;
                        rolled.max = elapsed;
                        rolled.depth = span.depth;
                        rolled.parent = span.depth > 0 ? open[span.depth - 1] : string.Empty;
                    }
                    rolled.calls++;
                    rolled.total += elapsed;
                    rolled.bytes += span.bytes;
                    if (elapsed < rolled.min) rolled.min = elapsed;
                    if (elapsed > rolled.max) rolled.max = elapsed;
                    zones[name] = rolled;
                }

                for (int i = 0; i < frame.counterCount; i++)
                {
                    CapturedCounter counter = thread.counters[frame.firstCounter + i];
                    string zone = counter.span >= 0 ? thread.NameOf(thread.spans[counter.span].name) : "(frame)";
                    counters.TryGetValue((zone, thread.NameOf(counter.name)), out long tally);
                    counters[(zone, thread.NameOf(counter.name))] = tally + counter.value;
                }
            }

            return zones;
        }

        // Children under their parent, and siblings by cost.
        private void Emit(CapturedThread thread, Dictionary<string, Rolled> zones,
            Dictionary<(string zone, string name), long> counters, string parent, int depth, HashSet<string> emitted,
            CapturedThread? baseThread, Dictionary<string, Rolled>? baseZones)
        {
            foreach (KeyValuePair<string, Rolled> zone in zones
                .Where(z => z.Value.depth == depth && z.Value.parent == parent)
                .OrderByDescending(z => z.Value.total)
                .ToList())
            {
                if (!emitted.Add(zone.Key)) continue;

                AddZone(thread, zone.Key, zone.Value, counters, depth, baseThread, baseZones);
                Emit(thread, zones, counters, zone.Key, depth + 1, emitted, baseThread, baseZones);
            }
        }

        // One zone's row, with its change against the baseline when there is one.
        private void AddZone(CapturedThread thread, string name, Rolled rolled,
            Dictionary<(string zone, string name), long> counters, int depth,
            CapturedThread? baseThread, Dictionary<string, Rolled>? baseZones)
        {
            string detail = $"x{rolled.calls}  min {thread.Ms(rolled.min):F3}  max {thread.Ms(rolled.max):F3}  {CapturedThread.Bytes(rolled.bytes)}{Counters(name, counters)}";
            if (_baseline == null)
            {
                items.Add(new ZoneItem(items.Count, ZoneItemKind.Zone, name, $"{thread.Ms(rolled.total):F2}ms", detail, depth));
                return;
            }

            double now = PerFrame(thread, rolled.total);
            string change = Change(now, name, baseThread, baseZones, out int direction);
            items.Add(new ZoneItem(items.Count, ZoneItemKind.Compared, name, $"{now:F2}ms/f", detail, depth)
            {
                slower = direction > 0 ? change : string.Empty,
                faster = direction < 0 ? change : string.Empty,
                unchanged = direction == 0 ? change : string.Empty
            });
        }

        // A zone's change in milliseconds per frame against the same zone in the baseline; direction is above zero when it got slower.
        private static string Change(double now, string name, CapturedThread? baseThread, Dictionary<string, Rolled>? baseZones, out int direction)
        {
            direction = 0;
            if (baseThread == null || baseZones == null || !baseZones.TryGetValue(name, out Rolled before)) return "new";

            double then = PerFrame(baseThread, before.total);
            double change = now - then;
            double shown = Math.Round(change, 2);
            direction = shown > 0 ? 1 : shown < 0 ? -1 : 0;
            return then > 0
                ? $"{change:+0.00;-0.00;0.00} {change / then * 100:+0;-0;0}%"
                : $"{change:+0.00;-0.00;0.00}";
        }

        private static double PerFrame(CapturedThread thread, long ticks) =>
            thread.Ms(ticks) / Math.Max(1, thread.frames.Count);

        private static string Counters(string zone, Dictionary<(string zone, string name), long> counters)
        {
            StringBuilder? line = null;
            foreach (KeyValuePair<(string zone, string name), long> entry in counters)
            {
                if (entry.Key.zone != zone) continue;
                line ??= new StringBuilder("  —");
                line.Append(' ').Append(entry.Key.name).Append(' ').Append(entry.Value);
            }
            return line?.ToString() ?? string.Empty;
        }
    }
}
