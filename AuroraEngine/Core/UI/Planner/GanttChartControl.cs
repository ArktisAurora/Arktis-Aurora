using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.EngineWork;
using Silk.NET.GLFW;
using System.Globalization;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    public enum PlannerZoom { Hour, Day, Week, Month }

    // A ticket's bar, block, deadline mark or checkbox on the chart and the calendar.
    public readonly struct TicketPart
    {
        public readonly string color;
        public readonly string heldName;
        public readonly bool isDone;
        public readonly bool isDue;
        public readonly bool isLate;

        public bool isDueDone => isDue && isDone;

        public bool holdsName => heldName.Length > 0;

        public TicketPart(string color, PlannerTicket ticket, bool isLate = false, string heldName = "")
        {
            this.color = color;
            this.heldName = heldName;
            this.isLate = isLate;
            isDone = ticket.isDone;
            isDue = ticket.time.shape == TimeShape.Deadline;
        }
    }

    // A date's name on the chart's and the calendar's header.
    public readonly struct HeaderName
    {
        public readonly string text;
        public readonly PaletteRole ink;
        public readonly bool isBold;
        public readonly bool isToday;

        public HeaderName(string text, PaletteRole ink, bool isBold = false, bool isToday = false)
        {
            this.text = text;
            this.ink = ink;
            this.isBold = isBold;
            this.isToday = isToday;
        }
    }

    // A ticket's name on the chart and the calendar, beside its mark when it is a deadline.
    public readonly struct TicketName
    {
        public readonly string text;
        public readonly PaletteRole ink;
        public readonly float struck;
        public readonly bool isBeside;

        public TicketName(string text, PlannerTicket ticket)
        {
            this.text = text;
            ink = ticket.isDone ? PaletteRole.MutedInk : PaletteRole.Ink;
            struck = ticket.isDone ? 1f : 0f;
            isBeside = ticket.time.shape == TimeShape.Deadline;
        }
    }

    // One line under an opened ticket on the chart and the calendar: of its description, or a sub-task.
    public readonly struct TicketLine
    {
        public readonly string text;
        public readonly PaletteRole ink;
        public readonly float struck;

        private TicketLine(string text, bool isDone)
        {
            this.text = text;
            ink = isDone ? PaletteRole.MutedInk : PaletteRole.Ink;
            struck = isDone ? 1f : 0f;
        }

        // The lines of a ticket, in a list used again.
        internal static void Read(PlannerTicket ticket, List<TicketLine> into)
        {
            into.Clear();
            if (ticket.description.Length > 0)
                foreach (string line in ticket.description.Split('\n')) into.Add(new TicketLine(line, false));
            for (int i = 0; i < (ticket.subTasks?.Count ?? 0); i++)
                into.Add(new TicketLine(ticket.subTasks![i].name, ticket.subTasks[i].done != null));
        }
    }

    // A planner's tickets as bars on a time axis, a row each under their category; only rows and units in the viewport have controls.
    [A_XSDType("GanttChart", "UI")]
    public class GanttChartControl : ContainerControl
    {
        private enum Unit { Hour, Day, Week, Month, Year }

        private enum Grip { Move, Start, End }

        #region ---- written sizes ----
        // rows and header, at 100% content zoom
        [A_XSDElementProperty("BandHeight", "UI", "Height of each of the date header's two bands in pixels.")]
        public float bandHeight;
        [A_XSDElementProperty("RowHeight", "UI", "Height of a category's or a ticket's row in pixels.")]
        public float rowHeight;
        [A_XSDElementProperty("BarInset", "UI", "Space over and under a bar in its row, in pixels.")]
        public float barInset;
        [A_XSDElementProperty("ElbowWidth", "UI", "How far a link runs right of its first ticket before it turns, in pixels.")]
        public float elbowWidth;
        [A_XSDElementProperty("LevelIndent", "UI", "How far a sub-task's name and checkbox stand in from its parent's, in pixels.")]
        public float levelIndent;

        // line widths, the same at every content zoom
        [A_XSDElementProperty("LineWidth", "UI", "Width of the grid's lines and the links in pixels.")]
        public float lineWidth;
        [A_XSDElementProperty("TodayWidth", "UI", "Width of the line at the current time in pixels.")]
        public float todayWidth;
        [A_XSDElementProperty("OutlineWidth", "UI", "Width of the outline round the selected bar in pixels.")]
        public float outlineWidth;

        // how wide a day is
        [A_XSDElementProperty("HourZoomDay", "UI", "Width of a day on the Hour zoom in pixels.")]
        public float hourZoomDay;
        [A_XSDElementProperty("DayZoomDay", "UI", "Width of a day on the Day zoom in pixels.")]
        public float dayZoomDay;
        [A_XSDElementProperty("WeekZoomDay", "UI", "Width of a day on the Week zoom in pixels.")]
        public float weekZoomDay;
        [A_XSDElementProperty("MonthZoomDay", "UI", "Width of a day on the Month zoom in pixels.")]
        public float monthZoomDay;

        // what the pointer drags
        [A_XSDElementProperty("MinNameWidth", "UI", "Narrowest the name column can be dragged, in pixels.")]
        public float minNameWidth;
        [A_XSDElementProperty("MaxNameWidth", "UI", "Widest the name column can be dragged, in pixels.")]
        public float maxNameWidth;
        [A_XSDElementProperty("NameGripSize", "UI", "How far from the name column's edge a press still takes it, in pixels.")]
        public float nameGripSize;
        [A_XSDElementProperty("GripSize", "UI", "How far from a bar's end a press still resizes it, in pixels.")]
        public float gripSize;
        #endregion

        private static readonly Vector2 unbounded = new Vector2(float.MaxValue, float.MaxValue);

        private readonly PlannerEditorControl editor;

        // the rows, top to bottom: a category, then its tickets
        private readonly List<(PlannerCategory category, PlannerTicket? ticket)> rows = new List<(PlannerCategory, PlannerTicket?)>();
        private bool rowsStale = true;

        // indexes rebuilt with the rows: ticket rows, resolved links, and the per-category buckets they are filed from
        private readonly Dictionary<PlannerTicket, int> rowOf = new Dictionary<PlannerTicket, int>();
        private readonly List<(PlannerTicket leader, PlannerTicket follower, int from, int to)> links = new List<(PlannerTicket, PlannerTicket, int, int)>();
        private readonly Dictionary<Guid, int> categoryIndex = new Dictionary<Guid, int>();
        private readonly Dictionary<Guid, PlannerTicket> ticketById = new Dictionary<Guid, PlannerTicket>();
        private readonly List<List<(PlannerTicket ticket, int index)>> filed = new List<List<(PlannerTicket, int)>>();

        // the expanded ticket's row, its description's lines and the height they add, and the width they were wrapped to
        private int expandedRow = -1;
        private readonly List<TicketLine> expandedText = new List<TicketLine>(8);
        private float expandedExtra;
        private float expandedSides;
        private float wrappedWidth;
        private bool rewrapPending;

        // the time span drawn, rebuilt with the rows
        public DateTime origin { get; private set; }
        public DateTime end { get; private set; }

        // what it draws, in Gantt.ui.axml
        private readonly PartsControl categoryRows;
        private readonly Control rowGlow;
        private readonly PartsControl lines;
        private readonly PartsControl linkLines;
        private readonly PartsControl bars;
        private readonly PartsControl attachments;
        private readonly PartsControl barNames;
        private readonly PartsControl description;
        private readonly PartsControl found;
        private readonly PartsControl foundNames;
        private readonly PartsControl outline;
        private readonly Control today;
        private readonly Control nameGround;
        private readonly Control nameEdge;
        private readonly Control nameGlow;
        private readonly PartsControl categoryNames;
        private readonly PartsControl ticketNames;
        private readonly PartsControl ticks;
        private readonly Control headerGround;
        private readonly PartsControl headerLines;
        private readonly PartsControl unitNames;
        private readonly PartsControl upperNames;

        // the content zoom the parts are at
        private float shownZoom = 1f;

        // the bar being dragged, as it was at the press
        private PlannerTicket? dragged;
        private PlannerTicket? draggedBefore;
        private Grip grip;
        private DateTime pressTime;
        private CursorShape shownCursor = CursorShape.Arrow;

        // where a checkbox sits in its row, from the row's top left, and the ticket whose one was pressed
        private LayoutRect tickRect;
        private PlannerTicket? pressedTick;

        // the name column edge being dragged
        private bool resizingNames;
        private float pressNameWidth;
        private float pressX;

        // the minute the now line was drawn at
        private DateTime shownMinute;

        // "Move to category": the categories of the planner the menu was opened on.
        static GanttChartControl() => ContextMenus.RegisterSource("planner-categories", () =>
        {
            List<ContextMenuEntry> entries = new List<ContextMenuEntry>();
            PlannerEditorControl? editor = null;
            for (Control? c = ContextMenus.target; c != null && editor == null; c = c.parent as Control)
                editor = c as PlannerEditorControl;
            if (editor?.selected == null) return entries;

            foreach (PlannerCategory category in editor.document.categories)
                entries.Add(new ContextMenuButton(category.name, () => editor.MoveSelected(category)));
            return entries;
        });

        public GanttChartControl(PlannerEditorControl editor)
        {
            this.editor = editor;
            ParseXML("gantt", this);
            categoryRows = Parts("Gantt.CategoryRows");
            rowGlow = FindByName("Gantt.RowGlow");
            lines = Parts("Gantt.Lines");
            linkLines = Parts("Gantt.Links");
            bars = Parts("Gantt.Bars");
            attachments = Parts("Gantt.Attachments");
            barNames = Parts("Gantt.BarNames");
            description = Parts("Gantt.Description");
            found = Parts("Gantt.Found");
            foundNames = Parts("Gantt.FoundNames");
            outline = Parts("Gantt.Outline");
            today = FindByName("Gantt.Today");
            nameGround = FindByName("Gantt.NameGround");
            nameEdge = FindByName("Gantt.NameEdge");
            nameGlow = FindByName("Gantt.NameGlow");
            categoryNames = Parts("Gantt.CategoryNames");
            ticketNames = Parts("Gantt.TicketNames");
            ticks = Parts("Gantt.Ticks");
            headerGround = FindByName("Gantt.HeaderGround");
            headerLines = Parts("Gantt.HeaderLines");
            unitNames = Parts("Gantt.UnitNames");
            upperNames = Parts("Gantt.UpperNames");

            Rezoom();
            SetTicking(true);
        }

        private PartsControl Parts(string part) => (PartsControl)FindByName(part);

        // Redraws when the minute turns, and asks for a frame then.
        public override void OnTick()
        {
            base.OnTick();
            DateTime now = editor.Now;
            DateTime minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
            if (minute != shownMinute)
            {
                shownMinute = minute;
                InvalidateArrange();
            }
            WorkScheduler.RequestFrameAt(Engine.totalTime + (minute.AddMinutes(1) - now).TotalSeconds);
        }

        // Tickets or categories changed; rows and span are rebuilt.
        internal void RowsChanged()
        {
            rowsStale = true;
            InvalidateLayout();
        }

        // Re-lays the chart at the editor's content zoom.
        internal void Rezoom()
        {
            ScaleBy(Zoom / shownZoom);
            shownZoom = Zoom;
            RowsChanged();
        }

        #region ---- geometry ----
        // sizes at the content zoom
        private float Zoom => editor.contentZoom;
        private float BandSize => bandHeight * Zoom;
        private float HeaderSize => bandHeight * 2f * Zoom;
        private float RowSize => rowHeight * Zoom;
        private float BarInset => barInset * Zoom;
        private float Elbow => elbowWidth * Zoom;
        private float LevelIndent => levelIndent * Zoom;

        public float nameWidth => editor.document.nameWidth * Zoom;

        private float DayWidth => Zoom * (editor.zoom switch
        {
            PlannerZoom.Hour => hourZoomDay,
            PlannerZoom.Day => dayZoomDay,
            PlannerZoom.Week => weekZoomDay,
            _ => monthZoomDay
        });

        private Unit Lower => (Unit)editor.zoom;

        private Unit Upper => editor.zoom switch
        {
            PlannerZoom.Hour => Unit.Day,
            PlannerZoom.Month => Unit.Year,
            _ => Unit.Month
        };

        // A time's distance from the chart's left edge of the time area.
        public float Offset(DateTime time) => (float)(time - origin).TotalDays * DayWidth;

        public float X(DateTime time) => arrangedRect.x + nameWidth + Offset(time);

        public DateTime TimeAt(float x) => origin.AddDays((x - arrangedRect.x - nameWidth) / DayWidth);

        public float RowTop(int row) => arrangedRect.y + HeaderSize + row * RowSize + (expandedRow >= 0 && row > expandedRow ? expandedExtra : 0f);

        public float RowHeight(int row) => row == expandedRow ? RowSize + expandedExtra : RowSize;

        // The row a y falls in, unclamped.
        private int RowIndex(float y)
        {
            float offset = y - RowTop(0);
            if (expandedRow >= 0 && offset >= (expandedRow + 1) * RowSize)
                offset = offset < (expandedRow + 1) * RowSize + expandedExtra ? expandedRow * RowSize : offset - expandedExtra;
            return (int)MathF.Floor(offset / RowSize);
        }

        private float DescriptionWidth => MathF.Max(0f, Viewport().width - nameWidth - expandedSides);

        public int RowOf(PlannerTicket ticket) => rowOf.TryGetValue(ticket, out int row) ? row : -1;

        // A deadline's middle: its time, or the middle of its day.
        private float DueX(TimeRange time) => X(time.allDay ? time.start.AddHours(12) : time.end);

        // A ticket's bar, or the square round a deadline's mark.
        public LayoutRect BarRect(PlannerTicket ticket)
        {
            float left = X(ticket.time.start);
            float top = RowTop(RowOf(ticket));
            if (ticket.time.shape == TimeShape.Deadline)
            {
                float side = RowSize - BarInset * 2f;
                return new LayoutRect(DueX(ticket.time) - side * 0.5f, top + BarInset, side, side);
            }
            return new LayoutRect(left, top + BarInset, MathF.Max(2f, X(ticket.time.end) - left), RowSize - BarInset * 2f);
        }

        // The bars in view, cut to what the names and the header leave of the viewport.
        internal void ShownTasks(List<ShownTask> into)
        {
            LayoutRect view = Viewport();
            LayoutRect body = new LayoutRect(view.x + nameWidth, view.y + HeaderSize, MathF.Max(0f, view.width - nameWidth), MathF.Max(0f, view.height - HeaderSize));
            for (int r = 0; r < rows.Count; r++)
                if (rows[r].ticket is PlannerTicket ticket && BarRect(ticket) is LayoutRect bar && bar.Overlaps(body))
                    into.Add(new ShownTask(ticket, LayoutRect.Intersect(bar, body)));
        }

        private LayoutRect Hidden => new LayoutRect(arrangedRect.x, arrangedRect.y, 0f, 0f);

        private LayoutRect Viewport() =>
            parent is ScrollableControl scroller ? scroller.arrangedRect.Shrink(scroller.padding) : arrangedRect;

        private static DateTime Floor(DateTime time, Unit unit) => unit switch
        {
            Unit.Hour => new DateTime(time.Year, time.Month, time.Day, time.Hour, 0, 0),
            Unit.Day => time.Date,
            Unit.Week => DateFormats.WeekStart(time),
            Unit.Month => new DateTime(time.Year, time.Month, 1),
            _ => new DateTime(time.Year, 1, 1)
        };

        private static DateTime Next(DateTime time, Unit unit) => unit switch
        {
            Unit.Hour => time.AddHours(1),
            Unit.Day => time.AddDays(1),
            Unit.Week => time.AddDays(7),
            Unit.Month => time.AddMonths(1),
            _ => time.AddYears(1)
        };

        private static string Name(DateTime time, Unit unit) => unit switch
        {
            Unit.Hour => DateFormats.ShortHour(time),
            Unit.Day => time.Day.ToString(CultureInfo.InvariantCulture),
            Unit.Week => time.ToString("d MMM", CultureInfo.InvariantCulture),
            Unit.Month => time.ToString("MMM", CultureInfo.InvariantCulture),
            _ => time.ToString("yyyy", CultureInfo.InvariantCulture)
        };

        private static string UpperName(DateTime time, Unit unit) => unit switch
        {
            Unit.Day => time.ToString("ddd d MMMM yyyy", CultureInfo.InvariantCulture),
            Unit.Month => time.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            _ => time.ToString("yyyy", CultureInfo.InvariantCulture)
        };
        #endregion

        #region ---- layout ----
        // Categories in order, each followed by its tickets; the span covers every ticket and today, padded by a few units.
        private void BuildRows()
        {
            rows.Clear();
            rowOf.Clear();
            links.Clear();
            categoryIndex.Clear();
            ticketById.Clear();
            PlannerDocument document = editor.document;

            for (int c = 0; c < document.categories.Count; c++)
            {
                categoryIndex.TryAdd(document.categories[c].id, c);
                if (filed.Count <= c) filed.Add(new List<(PlannerTicket, int)>());
                else filed[c].Clear();
            }
            if (document.categories.Count > 0)
                for (int i = 0; i < document.tickets.Count; i++)
                {
                    PlannerTicket ticket = document.tickets[i];
                    if (!ticket.hasTime) continue;
                    filed[categoryIndex.TryGetValue(ticket.categoryId, out int c) ? c : 0].Add((ticket, i));
                    ticketById.TryAdd(ticket.id, ticket);
                }

            for (int c = 0; c < document.categories.Count; c++)
            {
                PlannerCategory category = document.categories[c];
                rows.Add((category, null));
                filed[c].Sort(BoardOrder);
                foreach ((PlannerTicket ticket, _) in filed[c])
                {
                    rowOf[ticket] = rows.Count;
                    rows.Add((category, ticket));
                }
            }

            foreach (PlannerTicket follower in document.tickets)
                if (follower.follows is Guid id && ticketById.TryGetValue(id, out PlannerTicket? leader)
                    && rowOf.TryGetValue(leader, out int from) && rowOf.TryGetValue(follower, out int to))
                    links.Add((leader, follower, from, to));

            DateTime now = editor.Now;
            DateTime first = now;
            DateTime last = now;
            for (int i = 0; i < document.tickets.Count; i++)
            {
                PlannerTicket ticket = document.tickets[i];
                if (!ticket.hasTime) continue;
                first = Min(first, ticket.OuterStart);
                last = Max(last, ticket.OuterEnd);
            }

            Unit lower = Lower;
            int pad = lower == Unit.Hour ? 6 : 4;
            origin = Floor(first, lower);
            for (int i = 0; i < pad; i++) origin = Floor(origin.AddTicks(-1), lower);
            end = Floor(last, lower);
            for (int i = 0; i <= pad; i++) end = Next(end, lower);
        }

        // Board order, then start, then document order.
        private static int BoardOrder((PlannerTicket ticket, int index) a, (PlannerTicket ticket, int index) b)
        {
            int byOrder = a.ticket.order.CompareTo(b.ticket.order);
            if (byOrder != 0) return byOrder;
            int byStart = a.ticket.time.start.CompareTo(b.ticket.time.start);
            return byStart != 0 ? byStart : a.index.CompareTo(b.index);
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            if (rowsStale)
            {
                Profiling.Zone.Start("Gantt.BuildRows");
                BuildRows();
                Profiling.Zone.End("Gantt.BuildRows");
                rowsStale = false;
            }

            foreach (Entity child in children)
                if (child is Control control) control.Measure(unbounded);
            MeasureDescription();

            arrange.desired = new Vector2(nameWidth + Offset(end), HeaderSize + rows.Count * RowSize + expandedExtra);
            return arrange.desired;
        }

        // The expanded ticket's row, and its description wrapped across the viewport's body, a label per line.
        private void MeasureDescription()
        {
            description.Restart();
            expandedRow = editor.expanded is PlannerTicket open ? RowOf(open) : -1;
            expandedExtra = 0f;
            if (expandedRow < 0) return;

            TicketLine.Read(editor.expanded!, expandedText);
            for (int i = 0; i < expandedText.Count; i++)
            {
                Control line = description.Next(expandedText[i]);
                if (i == 0)
                {
                    expandedSides = line.margin.totalHorizontal;
                    expandedExtra = line.margin.bottom;
                    wrappedWidth = DescriptionWidth;
                }
                expandedExtra += line.Measure(new Vector2(wrappedWidth, float.MaxValue)).Y;
            }
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            Profiling.Zone.Start("Gantt.Arrange");
            WriteArranged(finalRect);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Arrange(finalRect);

            LayoutRect view = Viewport();
            float bodyTop = view.y + HeaderSize;
            int firstRow = Math.Max(0, RowIndex(bodyTop));
            int lastRow = Math.Min(rows.Count - 1, RowIndex(view.Bottom));
            DateTime from = TimeAt(view.x + nameWidth);
            DateTime to = TimeAt(view.Right);
            if (from < origin) from = origin;
            if (to > end) to = end;

            ArrangeRows(view, firstRow, lastRow);
            ArrangeUnits(view, from, to);
            ArrangeLinks(firstRow, lastRow);
            ArrangeBars(firstRow, lastRow);
            ArrangeDescription(view, firstRow, lastRow);
            ArrangeFound(view, firstRow, lastRow);
            ArrangeSelection();
            ArrangeToday(view);
            ArrangeNames(view, firstRow, lastRow);
            ArrangeHeader(view, from, to);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Settle(finalRect);
            Profiling.Zone.End("Gantt.Arrange");
        }

        // Category rows shaded, a line under every row.
        private void ArrangeRows(LayoutRect view, int firstRow, int lastRow)
        {
            float hairline = UIScaling.Hairline(this, lineWidth);
            for (int r = firstRow; r <= lastRow; r++)
            {
                float top = RowTop(r);
                if (rows[r].ticket == null) categoryRows.Next().Arrange(new LayoutRect(view.x, top, view.width, RowSize));
                float bottom = UIScaling.Snap(this, top + RowHeight(r));
                lines.Next().Arrange(new LayoutRect(view.x, bottom - hairline, view.width, hairline));
            }
        }

        // A line at the start of every lower unit in view, down to the last row.
        private void ArrangeUnits(LayoutRect view, DateTime from, DateTime to)
        {
            Unit lower = Lower;
            float height = MathF.Max(0f, MathF.Min(view.Bottom, RowTop(rows.Count)) - view.y);
            float hairline = UIScaling.Hairline(this, lineWidth);
            for (DateTime t = Floor(from, lower); t <= to; t = Next(t, lower))
            {
                float x = UIScaling.Snap(this, X(t));
                if (x < view.x + nameWidth) continue;
                lines.Next().Arrange(new LayoutRect(x, view.y, hairline, height));
            }
        }

        // Bars with their names in or beside them, and their attachments faint on either side.
        private void ArrangeBars(int firstRow, int lastRow)
        {
            PlannerDocument document = editor.document;
            DateTime now = editor.Now;
            for (int r = firstRow; r <= lastRow; r++)
            {
                if (rows[r].ticket is not PlannerTicket ticket) continue;
                string color = document.ColorOf(ticket);
                LayoutRect rect = BarRect(ticket);
                bool isDue = ticket.time.shape == TimeShape.Deadline;
                Control name = barNames.Next(new TicketName(DeadlineChip.NameOf(ticket, ticket.name, now), ticket));
                bool isInside = !isDue && name.Measure(unbounded).X + name.margin.totalHorizontal <= rect.width;
                bool isHeld = isInside && !ticket.isDone && rect.height >= UIEngine.detailCullSize;

                Control bar = bars.Next(new TicketPart(color, ticket, ticket.IsLate(now), isHeld ? ticket.name : ""));
                if (isDue) PartsControl.PlaceCentred(bar, rect);
                else
                {
                    bar.Measure(unbounded);
                    bar.Arrange(rect);
                }

                float beside = isDue ? rect.Right : rect.Right + Elbow;
                if (ticket.Attached(false) > TimeSpan.Zero) beside = MathF.Max(beside, X(ticket.OuterEnd));
                if (isHeld) name.Arrange(Hidden);
                else if (isInside && ticket.isDone) PartsControl.PlaceStart(name, rect);
                else PartsControl.PlaceStart(name, rect with { x = beside, width = MathF.Max(0f, arrangedRect.Right - beside) });

                DateTime before = ticket.OuterStart;
                DateTime after = ticket.time.end;
                foreach (PlannerAttachment attachment in ticket.attachments)
                {
                    ref DateTime cursor = ref attachment.before ? ref before : ref after;
                    float left = X(cursor);
                    cursor += attachment.duration;
                    string kindColor = PlannerAttachmentKinds.Find(attachment.kind)?.colorHex ?? color;
                    attachments.Next(new ColorPart(kindColor)).Arrange(new LayoutRect(left, rect.y, X(cursor) - left, rect.height));
                }
            }
        }

        // The expanded ticket's description under its bar, pinned to the viewport's body; a width change re-wraps it next frame.
        private void ArrangeDescription(LayoutRect view, int firstRow, int lastRow)
        {
            description.Restart();
            if (expandedRow >= firstRow && expandedRow <= lastRow)
            {
                float y = RowTop(expandedRow) + RowSize;
                for (int i = 0; i < expandedText.Count; i++)
                {
                    Control line = description.Next(expandedText[i]);
                    line.Arrange(new LayoutRect(view.x + nameWidth + line.margin.left, y, wrappedWidth, line.DesiredSize.Y));
                    y += line.DesiredSize.Y;
                }
            }

            if (expandedRow < 0 || rewrapPending || MathF.Abs(DescriptionWidth - wrappedWidth) < 0.5f) return;
            rewrapPending = true;
            Engine.Post(() =>
            {
                rewrapPending = false;
                if (!destroyed) InvalidateLayout();
            });
        }

        // An elbow from each leader's end to its follower's start, when either row is in view.
        private void ArrangeLinks(int firstRow, int lastRow)
        {
            float hairline = UIScaling.Hairline(this, lineWidth);
            foreach ((PlannerTicket leader, PlannerTicket follower, int from, int to) in links)
            {
                if (Math.Max(from, to) < firstRow || Math.Min(from, to) > lastRow) continue;

                float startX = UIScaling.Snap(this, leader.time.shape == TimeShape.Deadline ? DueX(leader.time) : X(leader.time.end));
                float bendX = UIScaling.Snap(this, startX + Elbow);
                float endX = UIScaling.Snap(this, follower.time.shape == TimeShape.Deadline ? DueX(follower.time) : X(follower.time.start));
                float fromY = UIScaling.Snap(this, RowTop(from) + RowSize * 0.5f);
                float toY = UIScaling.Snap(this, RowTop(to) + RowSize * 0.5f);
                linkLines.Next().Arrange(new LayoutRect(startX, fromY, bendX - startX, hairline));
                linkLines.Next().Arrange(new LayoutRect(bendX, MathF.Min(fromY, toY), hairline, MathF.Abs(toY - fromY) + hairline));
                linkLines.Next().Arrange(new LayoutRect(MathF.Min(bendX, endX), toY, MathF.Abs(endX - bendX), hairline));
            }
        }

        // A ring round the bar of every ticket search found something in, and round the name of every category.
        private void ArrangeFound(LayoutRect view, int firstRow, int lastRow)
        {
            if (!editor.hasFound) return;

            for (int r = firstRow; r <= lastRow; r++)
            {
                if (rows[r].ticket is PlannerTicket ticket)
                {
                    if (editor.IsFound(ticket, out _)) found.Next().Arrange(BarRect(ticket));
                }
                else if (editor.IsFound(rows[r].category, out _)) foundNames.Next().Arrange(new LayoutRect(view.x, RowTop(r), nameWidth, RowSize));
            }
        }

        // Where a ticket's bar or a category's row sits, with the pinned names left of it and the header above; null for one not here.
        internal LayoutRect? ScrollRect(object holder)
        {
            LayoutRect view = Viewport();
            if (holder is PlannerTicket ticket && RowOf(ticket) >= 0)
            {
                LayoutRect bar = BarRect(ticket);
                return new LayoutRect(bar.x - nameWidth, bar.y - HeaderSize, MathF.Min(bar.width + nameWidth, view.width), bar.height + HeaderSize);
            }

            for (int r = 0; r < rows.Count; r++)
                if (rows[r].ticket == null && ReferenceEquals(rows[r].category, holder)) return new LayoutRect(view.x, RowTop(r) - HeaderSize, 0f, RowSize + HeaderSize);
            return null;
        }

        // An outline around the selected ticket's bar.
        private void ArrangeSelection()
        {
            PlannerTicket? ticket = editor.selected;
            int row = ticket == null ? -1 : RowOf(ticket);
            if (ticket == null || row < 0)
            {
                rowGlow.Arrange(Hidden);
                return;
            }

            LayoutRect view = Viewport();
            rowGlow.Arrange(new LayoutRect(view.x + nameWidth, RowTop(row), view.width - nameWidth, RowHeight(row)));

            LayoutRect bar = BarRect(ticket);
            float left = UIScaling.Snap(this, bar.x - outlineWidth);
            float top = UIScaling.Snap(this, bar.y - outlineWidth);
            LayoutRect ring = new LayoutRect(left, top, UIScaling.Snap(this, bar.Right + outlineWidth) - left, UIScaling.Snap(this, bar.Bottom + outlineWidth) - top);
            outline.PlaceOutline(ring, UIScaling.Hairline(this, outlineWidth));
        }

        private void ArrangeToday(LayoutRect view)
        {
            float x = X(editor.Now);
            float bottom = MathF.Min(view.Bottom, RowTop(rows.Count));
            bool shown = x >= view.x + nameWidth && x <= view.Right;
            float width = UIScaling.Hairline(this, todayWidth);
            today.Arrange(shown ? new LayoutRect(UIScaling.Snap(this, x - width * 0.5f), view.y, width, MathF.Max(0f, bottom - view.y)) : Hidden);
        }

        // The name column, pinned to the viewport's left edge.
        private void ArrangeNames(LayoutRect view, int firstRow, int lastRow)
        {
            nameGround.Arrange(new LayoutRect(view.x, view.y, nameWidth, view.height));
            float hairline = UIScaling.Hairline(this, lineWidth);
            nameEdge.Arrange(new LayoutRect(UIScaling.Snap(this, view.x + nameWidth) - hairline, view.y, hairline, view.height));

            int selectedRow = editor.selected == null ? -1 : RowOf(editor.selected);
            nameGlow.Arrange(selectedRow < 0 ? Hidden : new LayoutRect(view.x, RowTop(selectedRow), nameWidth, RowHeight(selectedRow)));

            for (int r = firstRow; r <= lastRow; r++)
            {
                LayoutRect cell = new LayoutRect(view.x, RowTop(r), nameWidth, RowSize);
                if (rows[r].ticket is not PlannerTicket shown)
                {
                    PartsControl.PlaceStart(categoryNames.Next(new TextPart(rows[r].category.name)), cell);
                    continue;
                }

                cell = cell with { x = cell.x + shown.level * LevelIndent, width = MathF.Max(0f, cell.width - shown.level * LevelIndent) };
                PartsControl.PlaceStart(ticketNames.Next(new TicketName(shown.name, shown)), cell);
                Control tick = ticks.Next(new TicketPart(editor.document.ColorOf(shown), shown));
                PartsControl.PlaceStart(tick, cell);
                tickRect = tick.arrangedRect with { x = tick.arrangedRect.x - cell.x, y = tick.arrangedRect.y - cell.y };
            }
        }

        // Two bands pinned to the viewport's top: the larger unit above, the zoom's unit below.
        private void ArrangeHeader(LayoutRect view, DateTime from, DateTime to)
        {
            headerGround.Arrange(new LayoutRect(view.x, view.y, view.width, HeaderSize));
            float hairline = UIScaling.Hairline(this, lineWidth);
            headerLines.Next().Arrange(new LayoutRect(view.x + nameWidth, UIScaling.Snap(this, view.y + BandSize) - hairline, view.width - nameWidth, hairline));
            headerLines.Next().Arrange(new LayoutRect(view.x, UIScaling.Snap(this, view.y + HeaderSize) - hairline, view.width, hairline));
            headerLines.Next().Arrange(new LayoutRect(UIScaling.Snap(this, view.x + nameWidth) - hairline, view.y, hairline, HeaderSize));

            float left = view.x + nameWidth;
            DateTime now = editor.Now;
            Unit lower = Lower;
            DateTime today = lower == Unit.Hour ? DateTime.MinValue : Floor(now, lower);
            for (DateTime t = Floor(from, lower); t <= to; t = Next(t, lower))
            {
                float x = X(t);
                float width = X(Next(t, lower)) - x;
                if (x < left) continue;
                Control name = unitNames.Next(new HeaderName(Name(t, lower), PaletteRole.MutedInk, false, t == today));
                LayoutRect cell = new LayoutRect(x, view.y + BandSize, width, BandSize);
                if (t == today) PartsControl.PlaceBox(name, cell, 0.5f);
                else PartsControl.PlaceCentred(name, cell);
            }

            Unit upper = Upper;
            today = upper == Unit.Day ? now.Date : DateTime.MinValue;
            for (DateTime t = Floor(from, upper); t <= to; t = Next(t, upper))
            {
                float start = MathF.Max(left, X(t));
                float stop = MathF.Min(view.Right, X(Next(t, upper)));
                if (stop <= start) continue;
                Control name = upperNames.Next(new HeaderName(UpperName(t, upper), PaletteRole.Ink, false, t == today));
                LayoutRect cell = new LayoutRect(start, view.y, stop - start, BandSize);
                if (t == today) PartsControl.PlaceBox(name, cell, 0f);
                else PartsControl.PlaceStart(name, cell);
            }
        }
        #endregion

        #region ---- pointer ----
        // The ticket whose row is under a point, below the header.
        public PlannerTicket? TicketAt(Vector2 point) => RowAt(point) is int row ? rows[row].ticket : null;

        // The category of the row under a point: its own row or one of its tickets'.
        public PlannerCategory? CategoryAt(Vector2 point) => RowAt(point) is int row ? rows[row].category : null;

        private int? RowAt(Vector2 point)
        {
            if (point.Y < Viewport().y + HeaderSize) return null;
            int row = RowIndex(point.Y);
            return row >= 0 && row < rows.Count ? row : null;
        }

        // Where a row's checkbox sits.
        public LayoutRect TickRect(int row) =>
            tickRect with { x = Viewport().x + (rows[row].ticket?.level ?? 0) * LevelIndent + tickRect.x, y = RowTop(row) + tickRect.y };

        // The ticket whose checkbox is under a point.
        private PlannerTicket? TickAt(Vector2 point) =>
            RowAt(point) is int row && rows[row].ticket is PlannerTicket ticket && TickRect(row).Contains(point) ? ticket : null;

        private bool OnNameEdge(Vector2 point) => MathF.Abs(point.X - (Viewport().x + nameWidth)) <= nameGripSize;

        // The bar under a point and which part of it: an edge resizes, the middle moves.
        private bool GripAt(Vector2 point, out PlannerTicket ticket, out Grip at)
        {
            ticket = null!;
            at = Grip.Move;
            if (point.X < Viewport().x + nameWidth || TicketAt(point) is not PlannerTicket hit) return false;

            LayoutRect bar = BarRect(hit);
            if (point.X < bar.x - gripSize || point.X > bar.Right + gripSize || point.Y < bar.y || point.Y > bar.Bottom) return false;

            float inside = MathF.Min(gripSize, bar.width / 3f);
            ticket = hit;
            if (hit.time.shape == TimeShape.Deadline) return true;
            at = point.X <= bar.x + inside ? Grip.Start : point.X >= bar.Right - inside ? Grip.End : Grip.Move;
            return true;
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            base.OnPointerPress(e);
            editor.PickCategory(CategoryAt(e.point), this, e.point);
            if (e.button == PointerEvent.rightButton)
            {
                editor.Select(TicketAt(e.point));
                return false;
            }
            if (e.button != PointerEvent.leftButton) return false;

            pressedTick = TickAt(e.point);
            if (OnNameEdge(e.point))
            {
                resizingNames = true;
                pressNameWidth = editor.document.nameWidth;
                pressX = e.point.X;
                StartDrag();
            }
            else if (GripAt(e.point, out PlannerTicket ticket, out Grip at))
            {
                editor.Select(ticket);
                dragged = ticket;
                draggedBefore = ticket.Clone();
                grip = at;
                pressTime = TimeAt(e.point.X);
                StartDrag();
            }
            else editor.Select(TicketAt(e.point));
            return true;
        }

        // Moves or resizes in whole units: hours on Hour zoom for a timed ticket, days otherwise.
        public override void OnDrag(PointerEvent e)
        {
            base.OnDrag(e);
            if (resizingNames)
            {
                editor.document.nameWidth = Math.Clamp(pressNameWidth + (e.point.X - pressX) / Zoom, minNameWidth, maxNameWidth);
                InvalidateLayout();
                return;
            }
            if (dragged == null || draggedBefore == null) return;

            TimeRange was = draggedBefore.time;
            TimeSpan unit = was.allDay || editor.zoom != PlannerZoom.Hour ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1);
            long steps = (long)Math.Round((double)(TimeAt(e.point.X) - pressTime).Ticks / unit.Ticks);
            TimeSpan delta = TimeSpan.FromTicks(steps * unit.Ticks);

            dragged.time = grip switch
            {
                Grip.Move => was with { start = was.start + delta, end = was.end + delta },
                Grip.Start => was with { start = Min(was.start + delta, was.end - unit) },
                _ => was with { end = Max(was.end + delta, was.start + unit) }
            };
            InvalidateLayout();
        }

        public override void OnDragStop(bool accepted)
        {
            base.OnDragStop(accepted);
            if (resizingNames)
            {
                resizingNames = false;
                if (editor.document.nameWidth != pressNameWidth) editor.document.unsaved = true;
                ShowCursor(CursorShape.Arrow);
                return;
            }
            if (dragged == null || draggedBefore == null) return;

            PlannerTicket ticket = dragged;
            PlannerTicket before = draggedBefore;
            dragged = null;
            draggedBefore = null;
            editor.CommitTime(ticket, before, grip == Grip.Move ? "Move ticket" : "Resize ticket");
            ShowCursor(CursorShape.Arrow);
        }

        public override bool OnPointerMove(PointerEvent e)
        {
            bool handled = base.OnPointerMove(e);
            if (dragged == null && !resizingNames)
                ShowCursor(OnNameEdge(e.point) || GripAt(e.point, out _, out Grip at) && at != Grip.Move ? CursorShape.HResize : CursorShape.Arrow);
            return handled;
        }

        public override bool OnPointerExit(PointerEvent e)
        {
            if (dragged == null && !resizingNames) ShowCursor(CursorShape.Arrow);
            return base.OnPointerExit(e);
        }

        // A click on a ticket's row opens its description; anywhere else folds it away.
        public override bool OnPointerRelease(PointerEvent e)
        {
            if (e.button == PointerEvent.leftButton && pressedTick is PlannerTicket ticked)
            {
                pressedTick = null;
                if (ReferenceEquals(TickAt(e.point), ticked)) Engine.Post(() => { if (!destroyed) editor.SetDone(ticked, !ticked.isDone); });
            }
            else if (e.button == PointerEvent.leftButton && e.tapCount == 1 && !OnNameEdge(e.point)) editor.Expand(TicketAt(e.point));
            return base.OnPointerRelease(e);
        }

        public override bool OnPointerTap(PointerEvent e)
        {
            if (e.tapCount != 2 || RowAt(e.point) == null || TickAt(e.point) != null) return base.OnPointerTap(e);

            if (TicketAt(e.point) is PlannerTicket ticket)
            {
                editor.Select(ticket);
                editor.EditSelected();
            }
            else editor.EditPickedCategory();
            return true;
        }

        private void ShowCursor(CursorShape shape)
        {
            if (shownCursor == shape) return;
            shownCursor = shape;
            UIEngine.WindowOf(this)?.os.ChangeCursor(shape);
        }

        private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

        private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
        #endregion
    }
}
