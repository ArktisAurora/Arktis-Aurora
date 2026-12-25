using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.EngineWork;
using Silk.NET.GLFW;
using System.Globalization;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    [A_XSDType("CalendarSpan", "Settings")]
    public enum CalendarSpan { Day, Week, Month }

    // Whose tickets a calendar shows, what of it is shown and picked, and what its gestures do.
    public interface ICalendarHost
    {
        List<PlannerTicket> tickets { get; }
        string ColorOf(PlannerTicket ticket);
        DateTime Now { get; }

        // what is shown
        CalendarSpan span { get; }
        DateOnly anchor { get; }
        bool unsnapped { get; }
        float contentZoom { get; }
        void StepDays(int days);

        // what is picked
        PlannerTicket? selected { get; }
        PlannerTicket? expanded { get; }
        void Select(PlannerTicket? ticket);
        void Expand(PlannerTicket? ticket);
        void PressedOn(PlannerTicket? ticket, Control from, Vector2 point);

        // the day picked by a press on its name or its month cell; null for a host that picks none
        DateOnly? pickedDay => null;
        void PickDay(DateOnly day) { }

        // what search found
        bool hasFound { get; }
        bool IsFound(PlannerTicket ticket);

        // edits
        void EditSelected();
        void NewAt(TimeRange time, Control from, Vector2 point);
        void CommitTime(PlannerTicket ticket, PlannerTicket before, string label);
    }

    // A planner's tickets on a Day/Week time grid or a Month grid; only what is in the viewport has controls.
    [A_XSDType("Calendar", "UI")]
    public class CalendarControl : ContainerControl
    {
        private enum PieceKind { Timed, AllDay, Chip }

        private enum Grip { Move, Start, End }

        // one ticket's block in a day column, an all-day lane or a month cell
        private struct Piece
        {
            public PlannerTicket ticket;
            public PieceKind kind;
            public int day;
            public int lastDay;
            public int column;
            public int columns;
            public LayoutRect rect;
        }

        #region ---- written sizes ----
        // the grid, at 100% content zoom
        [A_XSDElementProperty("GutterWidth", "UI", "Width of the column of hours in pixels.")]
        public float gutterWidth;
        [A_XSDElementProperty("DayNameWidth", "UI", "Narrowest a day's column shows its weekday beside its number, in pixels.")]
        public float dayNameWidth;
        [A_XSDElementProperty("HeaderHeight", "UI", "Height of the row of day names in pixels.")]
        public float headerHeight;
        [A_XSDElementProperty("LaneHeight", "UI", "Height of one lane of the all-day strip in pixels.")]
        public float laneHeight;
        [A_XSDElementProperty("HourHeight", "UI", "Height of an hour on the day grid in pixels.")]
        public float hourHeight;
        [A_XSDElementProperty("CellHeader", "UI", "Height of a month cell's day number in pixels.")]
        public float cellHeader;
        [A_XSDElementProperty("ChipHeight", "UI", "Height of a ticket in a month cell in pixels, the space under it included.")]
        public float chipHeight;
        [A_XSDElementProperty("LabelHeight", "UI", "Height of a block's name in pixels. A block lower than this shows none.")]
        public float labelHeight;
        [A_XSDElementProperty("BlockInset", "UI", "Space round a block in its column, lane or cell, in pixels.")]
        public float blockInset;
        [A_XSDElementProperty("MinBlockHeight", "UI", "Lowest a block gets, however short its ticket, in pixels.")]
        public float minBlockHeight;
        [A_XSDElementProperty("DotSize", "UI", "Size of the dot where the line at the current time starts, in pixels.")]
        public float dotSize;

        // the same at every content zoom
        [A_XSDElementProperty("LineWidth", "UI", "Width of the grid's lines in pixels.")]
        public float lineWidth;
        [A_XSDElementProperty("NowWidth", "UI", "Width of the line at the current time in pixels.")]
        public float nowWidth;
        [A_XSDElementProperty("OutlineWidth", "UI", "Width of the outline round the selected block in pixels.")]
        public float outlineWidth;
        [A_XSDElementProperty("GripSize", "UI", "How far inside a block's top or bottom a press still resizes it, in pixels.")]
        public float gripSize;

        // sliding sideways, and the all-day strip changing height
        [A_XSDElementProperty("SlideRate", "UI", "How much of a day, or of a week on the Month grid, one tick of the wheel slides.")]
        public float slideRate;
        [A_XSDElementProperty("SnapSeconds", "UI", "How long the view takes to settle on a whole day once the wheel stops, in seconds.")]
        public float snapSeconds;
        [A_XSDElementProperty("LaneSeconds", "UI", "How fast the all-day strip follows its lanes: the seconds it takes to close two thirds of the way.")]
        public float laneSeconds;
        #endregion

        public static readonly TimeSpan snap = TimeSpan.FromMinutes(15);
        private static readonly Vector2 unbounded = new Vector2(float.MaxValue, float.MaxValue);

        private readonly ICalendarHost editor;
        private readonly List<Piece> pieces = new List<Piece>();
        private int lanes;

        // what it draws, in Calendar.ui.axml
        private readonly PartsControl lines;
        private readonly PartsControl blockGrounds;
        private readonly PartsControl weekStarts;
        private readonly PartsControl todayWash;
        private readonly PartsControl pickedCell;
        private readonly PartsControl blocks;
        private readonly PartsControl edges;
        private readonly PartsControl attachments;
        private readonly PartsControl blockTimes;
        private readonly PartsControl blockNames;
        private readonly PartsControl numbers;
        private readonly PartsControl nowMarks;
        private readonly PartsControl hours;
        private readonly Control headerGround;
        private readonly PartsControl pickedName;
        private readonly PartsControl dayNames;
        private readonly PartsControl stripBlocks;
        private readonly PartsControl stripEdges;
        private readonly PartsControl stripNames;
        private readonly PartsControl card;
        private readonly PartsControl cardTime;
        private readonly PartsControl cardName;
        private readonly PartsControl cardTexts;
        private readonly PartsControl found;
        private readonly PartsControl outline;

        // what slides sideways with the days, and what does so on the pinned header
        private readonly Control[] sliding;
        private readonly Control[] slidingHeader;

        // the content zoom the parts are at
        private float shownZoom = 1f;

        // the expanded ticket's card this arrange, empty when none is shown
        private LayoutRect expandedRect;

        // the block being dragged, as it was at the press
        private PlannerTicket? dragged;
        private PlannerTicket? draggedBefore;
        private PieceKind draggedKind;
        private Grip grip;
        private Vector2 pressPoint;
        private CursorShape shownCursor = CursorShape.Arrow;

        // the time the grid is placed by; arranging reads this, never the clock, so a second pass places the same
        private DateTime shownMinute;
        private float slide;
        private float shownLanes = -1f;

        // the slide easing onto a whole day or week once the scroll gesture ends
        private bool forward;
        private bool settling;
        private float settleFrom;
        private float settleTo;
        private double settleStart;
        private CalendarSpan laidSpan;

        public CalendarControl(ICalendarHost editor)
        {
            this.editor = editor;
            shownMinute = MinuteOf(editor.Now);
            ParseXML("calendar", this);
            lines = Parts("Calendar.Lines");
            blockGrounds = Parts("Calendar.BlockGrounds");
            weekStarts = Parts("Calendar.WeekStarts");
            todayWash = Parts("Calendar.Today");
            pickedCell = Parts("Calendar.PickedCell");
            blocks = Parts("Calendar.Blocks");
            edges = Parts("Calendar.Edges");
            attachments = Parts("Calendar.Attachments");
            blockTimes = Parts("Calendar.BlockTimes");
            blockNames = Parts("Calendar.BlockNames");
            numbers = Parts("Calendar.Numbers");
            nowMarks = Parts("Calendar.Now");
            hours = Parts("Calendar.Hours");
            headerGround = FindByName("Calendar.HeaderGround");
            pickedName = Parts("Calendar.PickedName");
            dayNames = Parts("Calendar.DayNames");
            stripBlocks = Parts("Calendar.StripBlocks");
            stripEdges = Parts("Calendar.StripEdges");
            stripNames = Parts("Calendar.StripNames");
            card = Parts("Calendar.Card");
            cardTime = Parts("Calendar.CardTime");
            cardName = Parts("Calendar.CardName");
            cardTexts = Parts("Calendar.CardTexts");
            found = Parts("Calendar.Found");
            outline = Parts("Calendar.Outline");
            sliding = new Control[] { lines, blockGrounds, weekStarts, todayWash, pickedCell, blocks, edges, attachments, blockTimes, blockNames, numbers, nowMarks, card, cardTime, cardName, cardTexts, found };
            slidingHeader = new Control[] { headerGround, pickedName, dayNames, stripBlocks, stripEdges, stripNames };

            Rezoom();
            SetTicking(true);
        }

        private PartsControl Parts(string part) => (PartsControl)FindByName(part);

        // Tickets, span or anchor changed; the pieces are rebuilt.
        internal void Changed() => InvalidateLayout();

        // Re-lays the calendar at the editor's content zoom.
        internal void Rezoom()
        {
            ScaleBy(Zoom / shownZoom);
            shownZoom = Zoom;
            InvalidateLayout();
        }

        // Horizontal wheel steps through days, or weeks on the Month grid.
        public override bool OnPointerScroll(PointerEvent e)
        {
            if (e.delta.X == 0f) return base.OnPointerScroll(e);

            if (!editor.unsnapped)
            {
                slide = 0f;
                editor.StepDays(first.DayNumber - editor.anchor.DayNumber);
            }
            slide -= e.delta.X * slideRate;
            int steps = (int)MathF.Floor(slide);
            slide -= steps;
            if (steps != 0) editor.StepDays(IsMonth ? steps * 7 : steps);
            forward = e.delta.X < 0f;
            settling = false;
            Changed();
            return true;
        }

        // Settles the slide onto the next whole day or week in the direction it was moving.
        public override void OnPointerScrollEnd()
        {
            if (!editor.unsnapped || slide <= 0f) return;
            settleFrom = slide;
            settleTo = forward ? 1f : 0f;
            settleStart = Engine.totalTime;
            settling = true;
            Changed();
        }

        private static DateTime MinuteOf(DateTime time) => new DateTime(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0);

        // Redraws when the minute turns, and asks for a frame then.
        public override void OnTick()
        {
            base.OnTick();
            if (settling && !editor.unsnapped) settling = false;
            if (settling)
            {
                float t = (float)Math.Min(1.0, (Engine.totalTime - settleStart) / snapSeconds);
                float rest = 1f - t;
                slide = settleFrom + (settleTo - settleFrom) * (1f - rest * rest * rest);
                if (t >= 1f)
                {
                    settling = false;
                    slide = 0f;
                    if (settleTo > 0f) editor.StepDays(IsMonth ? 7 : 1);
                }
                else WorkScheduler.RequestFrameAt(Engine.totalTime + 0.001);
                Changed();
            }
            float target = Math.Max(1, lanes);
            if (shownLanes != target)
            {
                shownLanes += (target - shownLanes) * (1f - MathF.Exp(-(float)Engine.deltaTime.TotalSeconds / laneSeconds));
                if (MathF.Abs(target - shownLanes) < 0.01f) shownLanes = target;
                else WorkScheduler.RequestFrameAt(Engine.totalTime + 0.001);
                InvalidateLayout();
            }
            DateTime now = editor.Now;
            DateTime minute = MinuteOf(now);
            if (minute != shownMinute)
            {
                shownMinute = minute;
                InvalidateArrange();
            }
            WorkScheduler.RequestFrameAt(Engine.totalTime + (minute.AddMinutes(1) - now).TotalSeconds);
        }

        #region ---- geometry ----
        private CalendarSpan Span => editor.span;

        private bool IsMonth => editor.span == CalendarSpan.Month;

        // The first day shown: the anchor, its week's start, or the week start on or before its month's first.
        public DateOnly first
        {
            get
            {
                DateOnly anchor = editor.anchor;
                if (editor.unsnapped) return Span == CalendarSpan.Month ? DateFormats.WeekStart(anchor) : anchor;
                DateOnly from = Span == CalendarSpan.Month ? new DateOnly(anchor.Year, anchor.Month, 1) : anchor;
                return Span == CalendarSpan.Day ? from : DateFormats.WeekStart(from);
            }
        }

        private DateTime First => first.ToDateTime(TimeOnly.MinValue);

        private int Days => Span switch
        {
            CalendarSpan.Day => 1,
            CalendarSpan.Week => 7,
            _ => 42
        };

        // the part of a day (a week on the Month grid) the view has slid past first
        private float Slide => editor.unsnapped ? slide : 0f;

        private int Shown => Days + (Slide > 0f ? (IsMonth ? 7 : 1) : 0);

        // sizes at the content zoom
        private float Zoom => editor.contentZoom;
        private float Gutter => gutterWidth * Zoom;
        private float HeaderSize => headerHeight * Zoom;
        private float LaneSize => laneHeight * Zoom;
        private float HourSize => hourHeight * Zoom;
        private float BlockInset => blockInset * Zoom;
        private float MinBlock => minBlockHeight * Zoom;
        private float LabelSize => labelHeight * Zoom;
        private float CellHeader => cellHeader * Zoom;
        private float ChipSize => chipHeight * Zoom;
        private float DotSize => dotSize * Zoom;

        // The pinned header and all-day strip.
        public float TopHeight => HeaderSize + shownLanes * LaneSize;

        public float BodyTop => arrangedRect.y + TopHeight;

        private float ColumnWidth => (arrangedRect.width - Gutter) / Days;

        private float ColumnX(int day) => arrangedRect.x + Gutter + (day - Slide) * ColumnWidth;

        private float Y(DateTime day, DateTime time) => BodyTop + (float)(time - day).TotalHours * HourSize;

        private float CellWidth => arrangedRect.width / 7f;

        private float CellHeight => (arrangedRect.height - HeaderSize) / 6f;

        private LayoutRect Cell(int index) =>
            new LayoutRect(arrangedRect.x + index % 7 * CellWidth, arrangedRect.y + HeaderSize + (index / 7 - Slide) * CellHeight, CellWidth, CellHeight);

        private LayoutRect Hidden => new LayoutRect(arrangedRect.x, arrangedRect.y, 0f, 0f);

        private LayoutRect Viewport() =>
            parent is ScrollableControl scroller ? scroller.arrangedRect.Shrink(scroller.padding) : arrangedRect;

        // A point on the Day/Week grid at a time, in the middle of its day's column.
        public Vector2 PointAt(DateTime time)
        {
            int day = (time.Date - First).Days;
            return new Vector2(ColumnX(day) + ColumnWidth * 0.5f, Y(time.Date, time));
        }

        // The time under a point on the Day/Week grid, unsnapped.
        public DateTime TimeAt(Vector2 point)
        {
            int day = Math.Clamp((int)MathF.Floor((point.X - ColumnX(0)) / ColumnWidth), 0, Shown - 1);
            float hoursIn = Math.Clamp((point.Y - BodyTop) / HourSize, 0f, 24f);
            return First.AddDays(day).AddHours(hoursIn);
        }

        // The day under a point: its column, or its month cell.
        public DateOnly DayAt(Vector2 point) => first.AddDays(DayIndex(point));

        private int DayIndex(Vector2 point)
        {
            if (!IsMonth) return Math.Clamp((int)MathF.Floor((point.X - ColumnX(0)) / ColumnWidth), 0, Shown - 1);
            int column = Math.Clamp((int)MathF.Floor((point.X - arrangedRect.x) / CellWidth), 0, 6);
            int row = Math.Clamp((int)MathF.Floor((point.Y - arrangedRect.y - HeaderSize) / CellHeight + Slide), 0, Shown / 7 - 1);
            return row * 7 + column;
        }

        // The first shown block of a ticket.
        public LayoutRect? BlockRect(PlannerTicket ticket)
        {
            foreach (Piece piece in pieces)
                if (ReferenceEquals(piece.ticket, ticket) && piece.rect.width > 0f) return piece.rect;
            return null;
        }

        public PlannerTicket? TicketAt(Vector2 point) => PieceAt(point) is int index ? pieces[index].ticket : null;

        // A ticket that runs all day or a day or more sits in the all-day strip.
        private static bool Long(PlannerTicket ticket) => ticket.time.allDay || ticket.time.end - ticket.time.start >= TimeSpan.FromDays(1);

        private static bool IsDue(PlannerTicket ticket) => ticket.time.shape == TimeShape.Deadline;

        // Whether a timed ticket, its attachments included, takes any of a day.
        private static bool Touches(PlannerTicket ticket, DateTime dayStart, DateTime dayEnd) =>
            ticket.OuterStart < dayEnd && ticket.OuterEnd > dayStart || (IsDue(ticket) || IsMoment(ticket)) && ticket.time.end >= dayStart && ticket.time.end < dayEnd;

        // Ends as it starts; drawn one line of text high.
        private static bool IsMoment(PlannerTicket ticket) => ticket.time.shape == TimeShape.Range && ticket.time.end == ticket.time.start;

        // Columns for overlapping spans: each takes the first free column of its cluster, sized by the cluster's column count.
        public static (int column, int columns)[] Pack(IReadOnlyList<(DateTime start, DateTime end)> spans)
        {
            (int column, int columns)[] packed = new (int, int)[spans.Count];
            List<int> order = Enumerable.Range(0, spans.Count).OrderBy(i => spans[i].start).ThenByDescending(i => spans[i].end).ToList();
            List<DateTime> columnEnds = new List<DateTime>();
            List<int> cluster = new List<int>();
            DateTime clusterEnd = DateTime.MinValue;

            foreach (int i in order)
            {
                (DateTime start, DateTime end) = spans[i];
                if (cluster.Count > 0 && start >= clusterEnd)
                {
                    foreach (int member in cluster)
                        packed[member].columns = columnEnds.Count;
                    cluster.Clear();
                    columnEnds.Clear();
                }

                int column = columnEnds.FindIndex(taken => taken <= start);
                if (column < 0)
                {
                    column = columnEnds.Count;
                    columnEnds.Add(end);
                }
                else columnEnds[column] = end;

                packed[i].column = column;
                cluster.Add(i);
                if (cluster.Count == 1 || end > clusterEnd) clusterEnd = end;
            }
            foreach (int member in cluster)
                packed[member].columns = columnEnds.Count;
            return packed;
        }
        #endregion

        #region ---- layout ----
        // Pieces from the tickets: all-day lanes and packed day columns, or month chips.
        private void BuildPieces()
        {
            pieces.Clear();
            lanes = 0;
            List<PlannerTicket> tickets = editor.tickets;
            DateTime start = First;
            int days = Shown;

            if (IsMonth)
            {
                for (int d = 0; d < days; d++)
                {
                    DateTime dayStart = start.AddDays(d);
                    DateTime dayEnd = dayStart.AddDays(1);
                    List<PlannerTicket> on = tickets
                        .Where(ticket => ticket.hasTime && ticket.time.start < dayEnd && (ticket.time.end > dayStart || ticket.time.start >= dayStart))
                        .OrderByDescending(Long).ThenBy(ticket => ticket.time.start).ToList();
                    for (int i = 0; i < on.Count; i++)
                        pieces.Add(new Piece { ticket = on[i], kind = PieceKind.Chip, day = d, column = i, columns = on.Count });
                }
                return;
            }

            DateTime last = start.AddDays(days);
            List<(DateTime, DateTime)> spans = new List<(DateTime, DateTime)>();
            foreach (PlannerTicket ticket in tickets)
            {
                if (!ticket.hasTime || !Long(ticket) || ticket.time.end <= start || ticket.time.start >= last) continue;
                int from = Math.Max(0, (ticket.time.start.Date - start).Days);
                int to = Math.Min(days - 1, (ticket.time.end.AddTicks(-1).Date - start).Days);
                pieces.Add(new Piece { ticket = ticket, kind = PieceKind.AllDay, day = from, lastDay = to });
                spans.Add((start.AddDays(from), start.AddDays(to + 1)));
            }
            (int column, int columns)[] packed = Pack(spans);
            for (int i = 0; i < packed.Length; i++)
            {
                Piece piece = pieces[i];
                piece.column = packed[i].column;
                pieces[i] = piece;
                lanes = Math.Max(lanes, piece.column + 1);
            }

            for (int d = 0; d < days; d++)
            {
                DateTime dayStart = start.AddDays(d);
                DateTime dayEnd = dayStart.AddDays(1);
                int firstPiece = pieces.Count;
                spans.Clear();
                foreach (PlannerTicket ticket in tickets)
                {
                    if (!ticket.hasTime || Long(ticket) || !Touches(ticket, dayStart, dayEnd)) continue;
                    pieces.Add(new Piece { ticket = ticket, kind = PieceKind.Timed, day = d });

                    // a deadline takes the room its name is drawn in, half of it on either side of its time
                    TimeSpan around = IsDue(ticket) ? TimeSpan.FromHours(labelHeight / hourHeight * 0.5f) : TimeSpan.Zero;
                    TimeSpan below = IsMoment(ticket) ? TimeSpan.FromHours(labelHeight / hourHeight) : around;
                    spans.Add((Max(Min(ticket.OuterStart, ticket.time.end - around), dayStart), Min(Max(ticket.OuterEnd, ticket.time.end + below), dayEnd)));
                }
                packed = Pack(spans);
                for (int i = 0; i < packed.Length; i++)
                {
                    Piece piece = pieces[firstPiece + i];
                    (piece.column, piece.columns) = packed[i];
                    pieces[firstPiece + i] = piece;
                }
            }
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            BuildPieces();
            if (shownLanes < 0f || Span != laidSpan) shownLanes = Math.Max(1, lanes);
            laidSpan = Span;
            foreach (Entity child in children)
                if (child is Control control) control.Measure(unbounded);

            arrange.desired = new Vector2(availableSize.X, IsMonth ? availableSize.Y : TopHeight + 24f * HourSize);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Arrange(finalRect);

            LayoutRect view = Viewport();
            if (IsMonth) ArrangeMonth();
            else ArrangeWeek(view);
            ArrangeExpanded(view);
            ArrangeFound(view);
            ArrangeSelection(view);

            for (int i = 0; i < children.Count; i++)
                if (children[i] is PartsControl parts) parts.Settle(finalRect);
            if (Slide > 0f) ClipSlid(view);
            if (IsMonth) return;

            LayoutRect pinned = new LayoutRect(arrangedRect.x, view.y, arrangedRect.width, TopHeight);
            ClipSubtree(stripBlocks, pinned);
            ClipSubtree(stripEdges, pinned);
            ClipSubtree(stripNames, pinned);
        }

        // Keeps slid days off the hour gutter, or slid weeks off the weekday header.
        private void ClipSlid(LayoutRect view)
        {
            if (IsMonth)
            {
                float top = arrangedRect.y + HeaderSize;
                LayoutRect cells = new LayoutRect(arrangedRect.x, top, arrangedRect.width, arrangedRect.Bottom - top);
                for (int i = 0; i < sliding.Length; i++)
                    ClipSubtree(sliding[i], cells);
                return;
            }

            float left = arrangedRect.x + Gutter;
            LayoutRect days = new LayoutRect(left, arrangedRect.y, arrangedRect.Right - left, arrangedRect.height);
            for (int i = 0; i < sliding.Length; i++)
                ClipSubtree(sliding[i], days);
            for (int i = 0; i < slidingHeader.Length; i++)
                ClipSubtree(slidingHeader[i], days);
            float pinned = view.y + TopHeight;
            ClipSubtree(hours, new LayoutRect(arrangedRect.x, pinned, Gutter, arrangedRect.Bottom - pinned));
        }

        private void ArrangeWeek(LayoutRect view)
        {
            DateTime start = First;
            float columnWidth = ColumnWidth;
            float left = arrangedRect.x + Gutter;
            float pinned = view.y + TopHeight;

            int fromHour = Math.Clamp((int)MathF.Floor((pinned - BodyTop) / HourSize), 0, 24);
            int toHour = Math.Clamp((int)MathF.Ceiling((view.Bottom - BodyTop) / HourSize), 0, 24);
            float hairline = UIScaling.Hairline(this, lineWidth);
            for (int h = fromHour; h <= toHour; h++)
            {
                float y = BodyTop + h * HourSize;
                lines.Next().Arrange(new LayoutRect(left, UIScaling.Snap(this, y), arrangedRect.width - Gutter, hairline));
                if (h < 24) PartsControl.PlaceStart(hours.Next(new TextPart(DateFormats.Hour(start.AddHours(h)))), new LayoutRect(arrangedRect.x, y, Gutter, LabelSize));
            }
            for (int d = 0; d <= Shown; d++)
                lines.Next().Arrange(new LayoutRect(UIScaling.Snap(this, ColumnX(d)) - hairline, view.y, hairline, view.height));
            int weekStart = ((int)DateFormats.FirstDay - (int)start.DayOfWeek + 7) % 7;
            for (int d = weekStart; d < Shown; d += 7)
                weekStarts.Next().Arrange(new LayoutRect(ColumnX(d), view.y, columnWidth, view.height));

            DateTime now = shownMinute;
            int today = (now.Date - start).Days;
            if (today >= 0 && today < Shown)
                todayWash.Next().Arrange(new LayoutRect(ColumnX(today), view.y, columnWidth, view.height));

            for (int i = 0; i < pieces.Count; i++)
            {
                Piece piece = pieces[i];
                if (piece.kind != PieceKind.Timed) continue;

                PlannerTicket ticket = piece.ticket;
                DateTime dayStart = start.AddDays(piece.day);
                DateTime dayEnd = dayStart.AddDays(1);
                float x = ColumnX(piece.day) + columnWidth * piece.column / piece.columns + BlockInset;
                float width = MathF.Max(0f, columnWidth / piece.columns - BlockInset * 2f);

                DateTime from = Max(ticket.time.start, dayStart);
                DateTime to = Min(ticket.time.end, dayEnd);
                piece.rect = Hidden;
                if (IsDue(ticket))
                {
                    if (ticket.time.end >= dayStart && ticket.time.end < dayEnd)
                    {
                        piece.rect = new LayoutRect(x, Y(dayStart, ticket.time.end) - LabelSize * 0.5f, width, LabelSize);
                        blockGrounds.Next().Arrange(piece.rect);
                        PlaceBlock(blocks, edges, blockNames, ticket, ticket.name, piece.rect, now);
                    }
                }
                else if (to > from || IsMoment(ticket) && to == from)
                {
                    float top = Y(dayStart, from);
                    piece.rect = new LayoutRect(x, top, width, MathF.Max(IsMoment(ticket) ? LabelSize : MinBlock, Y(dayStart, to) - top));
                    string color = editor.ColorOf(ticket);
                    blockGrounds.Next().Arrange(piece.rect);
                    blocks.Next(new TicketPart(color, ticket)).Arrange(piece.rect);
                    PlaceEdge(edges, color, piece.rect);
                    LayoutRect line = new LayoutRect(x, top, width, LabelSize);
                    if (ShowsTime(ticket, piece.rect))
                    {
                        PartsControl.PlaceStart(blockTimes.Next(new TicketName(TimeText(ticket), ticket)), line);
                        line = line with { y = top + LabelSize };
                    }
                    if (piece.rect.height >= LabelSize) PartsControl.PlaceStart(blockNames.Next(new TicketName(ticket.name, ticket)), line);
                }
                pieces[i] = piece;

                DateTime before = ticket.OuterStart;
                DateTime after = ticket.time.end;
                foreach (PlannerAttachment attachment in ticket.attachments)
                {
                    ref DateTime cursor = ref attachment.before ? ref before : ref after;
                    DateTime a = Max(cursor, dayStart);
                    DateTime b = Min(cursor + attachment.duration, dayEnd);
                    cursor += attachment.duration;
                    if (b <= a) continue;
                    float top = Y(dayStart, a);
                    LayoutRect rect = new LayoutRect(x, top, width, Y(dayStart, b) - top);
                    blockGrounds.Next().Arrange(rect);
                    attachments.Next(new ColorPart(KindColor(attachment, ticket))).Arrange(rect);
                }
            }

            if (today >= 0 && today < Shown)
            {
                float y = Y(now.Date, now);
                nowMarks.Next().Arrange(new LayoutRect(ColumnX(today), y - nowWidth * 0.5f, columnWidth, nowWidth));
                nowMarks.Next().Arrange(new LayoutRect(ColumnX(today) - DotSize * 0.5f, y - DotSize * 0.5f, DotSize, DotSize));
            }

            headerGround.Arrange(new LayoutRect(view.x, view.y, view.width, TopHeight));
            lines.Next().Arrange(new LayoutRect(view.x, UIScaling.Snap(this, view.y + HeaderSize) - hairline, view.width, hairline));
            lines.Next().Arrange(new LayoutRect(view.x, UIScaling.Snap(this, pinned) - hairline, view.width, hairline));
            string nameFormat = columnWidth >= dayNameWidth * Zoom ? "ddd d" : "%d";
            for (int d = 0; d < Shown; d++)
            {
                DateTime day = start.AddDays(d);
                bool startsWeek = (d - weekStart) % 7 == 0;
                bool isToday = day == now.Date;
                Control name = dayNames.Next(new HeaderName(day.ToString(nameFormat, CultureInfo.InvariantCulture), startsWeek ? PaletteRole.MutedInk : PaletteRole.Ink, startsWeek, isToday));
                LayoutRect cell = new LayoutRect(ColumnX(d), view.y, columnWidth, HeaderSize);
                if (editor.pickedDay == DateOnly.FromDateTime(day)) pickedName.Next().Arrange(cell);
                if (isToday) PartsControl.PlaceBox(name, cell, 0.5f);
                else PartsControl.PlaceCentred(name, cell);
            }

            for (int i = 0; i < pieces.Count; i++)
            {
                Piece piece = pieces[i];
                if (piece.kind != PieceKind.AllDay) continue;
                float x = ColumnX(piece.day) + BlockInset;
                piece.rect = new LayoutRect(x, view.y + HeaderSize + piece.column * LaneSize + BlockInset,
                    ColumnX(piece.lastDay + 1) - x - BlockInset, LaneSize - BlockInset * 2f);
                PlaceBlock(stripBlocks, stripEdges, stripNames, piece.ticket, piece.ticket.name, piece.rect, now);
                pieces[i] = piece;
            }
        }

        // A block one name high and its edge, or a deadline's mark, with its name on or beside it.
        private void PlaceBlock(PartsControl into, PartsControl edges, PartsControl names, PlannerTicket ticket, string text, LayoutRect rect, DateTime now)
        {
            string color = editor.ColorOf(ticket);
            Control block = into.Next(new TicketPart(color, ticket, ticket.IsLate(now)));
            if (IsDue(ticket)) PartsControl.PlaceStart(block, rect);
            else
            {
                block.Arrange(rect);
                PlaceEdge(edges, color, rect);
            }
            PartsControl.PlaceStart(names.Next(new TicketName(DeadlineChip.NameOf(ticket, text, now), ticket)), rect);
        }

        // The solid edge down a block's left side.
        private static void PlaceEdge(PartsControl into, string color, LayoutRect rect)
        {
            Control edge = into.Next(new ColorPart(color));
            edge.Arrange(rect with { width = MathF.Min(rect.width, edge.Measure(unbounded).X) });
        }

        // Whether a block has its time over its name: one on the day grid with room for both.
        private bool ShowsTime(PlannerTicket ticket, LayoutRect rect) =>
            !IsMonth && !Long(ticket) && !IsDue(ticket) && rect.height >= LabelSize * 2f;

        private static string TimeText(PlannerTicket ticket) =>
            $"{DateFormats.Time(ticket.time.start)}\u2013{DateFormats.Time(ticket.time.end)}";

        // Weekday names over six weeks of cells; a cell lists what fits and "+N more".
        private void ArrangeMonth()
        {
            DateTime start = First;
            DateTime now = shownMinute;
            DateTime today = now.Date;
            int month = editor.anchor.Month;
            float cellWidth = CellWidth;
            float cellHeight = CellHeight;
            int fits = Math.Max(0, (int)MathF.Floor((cellHeight - CellHeader - BlockInset) / ChipSize));

            headerGround.Arrange(new LayoutRect(arrangedRect.x, arrangedRect.y, arrangedRect.width, HeaderSize));
            for (int c = 0; c < 7; c++)
                PartsControl.PlaceCentred(dayNames.Next(new HeaderName(start.AddDays(c).ToString("ddd", CultureInfo.InvariantCulture), PaletteRole.MutedInk)),
                    new LayoutRect(arrangedRect.x + c * cellWidth, arrangedRect.y, cellWidth, HeaderSize));
            float hairline = UIScaling.Hairline(this, lineWidth);
            for (int r = 0; r <= Shown / 7; r++)
                lines.Next().Arrange(new LayoutRect(arrangedRect.x, UIScaling.Snap(this, arrangedRect.y + HeaderSize + (r - Slide) * cellHeight) - (r == 6 && Slide == 0f ? hairline : 0f), arrangedRect.width, hairline));
            for (int c = 1; c < 7; c++)
                lines.Next().Arrange(new LayoutRect(UIScaling.Snap(this, arrangedRect.x + c * cellWidth), arrangedRect.y + HeaderSize, hairline, arrangedRect.height - HeaderSize));
            weekStarts.Next().Arrange(new LayoutRect(arrangedRect.x, arrangedRect.y + HeaderSize, cellWidth, arrangedRect.height - HeaderSize));

            for (int d = 0; d < Shown; d++)
            {
                DateTime day = start.AddDays(d);
                Control number = numbers.Next(new HeaderName(day.Day.ToString(CultureInfo.InvariantCulture), day.Month == month ? PaletteRole.Ink : PaletteRole.MutedInk, false, day == today));
                LayoutRect line = Cell(d) with { height = MathF.Min(CellHeader, LabelSize) };
                if (editor.pickedDay == DateOnly.FromDateTime(day)) pickedCell.Next().Arrange(Cell(d));
                if (day != today)
                {
                    PartsControl.PlaceStart(number, line);
                    continue;
                }
                PartsControl.PlaceBox(number, line, 0f);
                todayWash.Next().Arrange(Cell(d));
            }

            for (int i = 0; i < pieces.Count; i++)
            {
                Piece piece = pieces[i];
                LayoutRect cell = Cell(piece.day);
                int shown = piece.columns <= fits ? piece.columns : Math.Max(0, fits - 1);
                piece.rect = Hidden;
                if (piece.column < shown)
                {
                    piece.rect = new LayoutRect(cell.x + BlockInset, cell.y + CellHeader + piece.column * ChipSize, cellWidth - BlockInset * 2f, ChipSize - BlockInset);
                    string text = Long(piece.ticket) ? piece.ticket.name
                        : DateFormats.Time(piece.ticket.time.start) + " " + piece.ticket.name;
                    PlaceBlock(blocks, edges, blockNames, piece.ticket, text, piece.rect, now);
                }
                else if (piece.column == shown && fits > 0)
                    PartsControl.PlaceStart(numbers.Next(new HeaderName($"+{piece.columns - shown} more", PaletteRole.MutedInk)),
                        new LayoutRect(cell.x, cell.y + CellHeader + shown * ChipSize, cellWidth, ChipSize));
                pieces[i] = piece;
            }
        }

        // A ticket's first block that is not under the pinned header.
        private LayoutRect? ShownBlock(PlannerTicket ticket, LayoutRect view)
        {
            foreach (Piece piece in pieces)
                if (ReferenceEquals(piece.ticket, ticket) && piece.rect.width > 0f && !(piece.kind == PieceKind.Timed && piece.rect.y < view.y + TopHeight))
                    return piece.rect;
            return null;
        }

        // The first block in view of every ticket.
        internal void ShownTasks(List<ShownTask> into)
        {
            LayoutRect view = Viewport();
            List<PlannerTicket> tickets = editor.tickets;
            for (int i = 0; i < tickets.Count; i++)
                if (tickets[i].hasTime && ShownBlock(tickets[i], view) is LayoutRect block && block.Overlaps(view))
                    into.Add(new ShownTask(tickets[i], LayoutRect.Intersect(block, view)));
        }

        // the lines under the expanded ticket's name
        private readonly List<TicketLine> expandedText = new List<TicketLine>(8);

        // The expanded ticket's block grown down over what lies below it, deep enough for its description.
        private void ArrangeExpanded(LayoutRect view)
        {
            expandedRect = LayoutRect.Empty;
            if (editor.expanded is not PlannerTicket ticket || ShownBlock(ticket, view) is not LayoutRect block) return;

            LayoutRect title = block with { height = LabelSize };
            if (ShowsTime(ticket, block))
            {
                PartsControl.PlaceStart(cardTime.Next(new TextPart(TimeText(ticket))), title);
                title = title with { y = title.y + LabelSize };
            }

            float y = title.Bottom;
            TicketLine.Read(ticket, expandedText);
            for (int i = 0; i < expandedText.Count; i++)
            {
                Control text = cardTexts.Next(expandedText[i]);
                float room = MathF.Max(0f, block.width - text.margin.totalHorizontal);
                float height = text.Measure(new Vector2(room, float.MaxValue)).Y;
                text.Arrange(new LayoutRect(block.x + text.margin.left, y, room, height));
                y += height;
            }

            Control ground = card.Next(new ColorPart(editor.ColorOf(ticket)));
            expandedRect = block with { height = MathF.Max(block.height, y + ground.margin.bottom - block.y) };
            ground.Arrange(expandedRect);
            string name = !IsMonth || Long(ticket) ? ticket.name : DateFormats.Time(ticket.time.start) + " " + ticket.name;
            PartsControl.PlaceStart(cardName.Next(new TextPart(DeadlineChip.NameOf(ticket, name, shownMinute))), title);
        }

        // A ring round every block of a ticket search found something in that is not under the pinned header.
        private void ArrangeFound(LayoutRect view)
        {
            if (!editor.hasFound) return;

            for (int i = 0; i < pieces.Count; i++)
            {
                Piece piece = pieces[i];
                if (piece.rect.width <= 0f || piece.kind == PieceKind.Timed && piece.rect.y < view.y + TopHeight || !editor.IsFound(piece.ticket)) continue;

                bool isExpanded = ReferenceEquals(piece.ticket, editor.expanded) && expandedRect.width > 0f && piece.rect.x == expandedRect.x && piece.rect.y == expandedRect.y;
                found.Next().Arrange(isExpanded ? expandedRect : piece.rect);
            }
        }

        // Where a ticket sits on the scrolled grid, with the pinned header's height above it; null for one that does not scroll.
        internal LayoutRect? ScrollRect(PlannerTicket ticket)
        {
            if (IsMonth) return null;

            for (int i = 0; i < pieces.Count; i++)
                if (ReferenceEquals(pieces[i].ticket, ticket) && pieces[i].kind == PieceKind.Timed && pieces[i].rect.width > 0f)
                    return new LayoutRect(pieces[i].rect.x, pieces[i].rect.y - TopHeight, pieces[i].rect.width, pieces[i].rect.height + TopHeight);
            return null;
        }

        // An outline around the selected ticket's first block that is not under the pinned header, or its expanded card.
        private void ArrangeSelection(LayoutRect view)
        {
            LayoutRect? found = editor.selected is PlannerTicket selected ? ShownBlock(selected, view) : null;
            if (found != null && ReferenceEquals(editor.selected, editor.expanded) && expandedRect.width > 0f) found = expandedRect;

            if (found is not LayoutRect block) return;

            outline.PlaceOutline(new LayoutRect(block.x - outlineWidth, block.y - outlineWidth, block.width + outlineWidth * 2f, block.height + outlineWidth * 2f), outlineWidth);
        }

        private string KindColor(PlannerAttachment attachment, PlannerTicket ticket) =>
            PlannerAttachmentKinds.Find(attachment.kind)?.colorHex ?? editor.ColorOf(ticket);
        #endregion

        #region ---- pointer ----
        // The top-most shown piece under a point; timed blocks under the pinned header do not count.
        private int? PieceAt(Vector2 point)
        {
            LayoutRect view = Viewport();
            bool underHeader = !IsMonth && point.Y < view.y + TopHeight;
            for (int i = pieces.Count - 1; i >= 0; i--)
            {
                Piece piece = pieces[i];
                if (piece.rect.width <= 0f || (piece.kind == PieceKind.Timed && underHeader)) continue;
                if (piece.rect.Contains(point)) return i;
            }
            return null;
        }

        // Whether a point is on a day's name, or on a month cell.
        private bool IsOnDay(Vector2 point)
        {
            if (IsMonth) return point.Y >= arrangedRect.y + HeaderSize;
            return point.X >= arrangedRect.x + Gutter && point.Y < Viewport().y + HeaderSize;
        }

        // A timed block's top edge moves its start, its bottom edge its end; anywhere else moves it.
        private Grip GripOf(Piece piece, Vector2 point)
        {
            if (piece.kind != PieceKind.Timed || IsDue(piece.ticket)) return Grip.Move;
            DateTime dayStart = First.AddDays(piece.day);
            float inside = MathF.Min(gripSize, piece.rect.height / 3f);
            if (piece.ticket.time.start >= dayStart && point.Y <= piece.rect.y + inside) return Grip.Start;
            if (piece.ticket.time.end <= dayStart.AddDays(1) && point.Y >= piece.rect.Bottom - inside) return Grip.End;
            return Grip.Move;
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            base.OnPointerPress(e);
            int? hit = PieceAt(e.point);
            PlannerTicket? ticket = hit is int index ? pieces[index].ticket : null;
            editor.PressedOn(ticket, this, e.point);
            if (e.button == PointerEvent.rightButton)
            {
                editor.Select(ticket);
                return false;
            }
            if (e.button != PointerEvent.leftButton) return false;

            editor.Select(ticket);
            if (hit == null && IsOnDay(e.point) && !expandedRect.Contains(e.point)) editor.PickDay(DayAt(e.point));
            if (hit is int pressed && ticket != null)
            {
                dragged = ticket;
                draggedBefore = ticket.Clone();
                draggedKind = pieces[pressed].kind;
                grip = GripOf(pieces[pressed], e.point);
                pressPoint = e.point;
                StartDrag();
            }
            return true;
        }

        // A click on a block opens its description; anywhere else folds it away.
        public override bool OnPointerRelease(PointerEvent e)
        {
            if (e.button == PointerEvent.leftButton && e.tapCount == 1) editor.Expand(TicketAt(e.point));
            return base.OnPointerRelease(e);
        }

        // Timed blocks move and resize in 15-minute steps; all-day blocks and month chips move by days.
        public override void OnDrag(PointerEvent e)
        {
            base.OnDrag(e);
            if (dragged == null || draggedBefore == null) return;

            TimeRange was = draggedBefore.time;
            TimeSpan unit = draggedKind == PieceKind.Timed ? snap : TimeSpan.FromDays(1);
            TimeSpan delta = draggedKind == PieceKind.Timed
                ? TimeSpan.FromTicks((long)Math.Round((double)(TimeAt(e.point) - TimeAt(pressPoint)).Ticks / snap.Ticks) * snap.Ticks)
                : TimeSpan.FromDays(DayIndex(e.point) - DayIndex(pressPoint));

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
            if (dragged == null)
                ShowCursor(PieceAt(e.point) is int index && GripOf(pieces[index], e.point) != Grip.Move ? CursorShape.VResize : CursorShape.Arrow);
            return handled;
        }

        public override bool OnPointerExit(PointerEvent e)
        {
            if (dragged == null) ShowCursor(CursorShape.Arrow);
            return base.OnPointerExit(e);
        }

        // A double click edits the ticket under it, or opens a new one there: an hour on the grid, all day in the strip or a month cell.
        public override bool OnPointerTap(PointerEvent e)
        {
            if (e.tapCount != 2) return base.OnPointerTap(e);

            if (TicketAt(e.point) is PlannerTicket ticket)
            {
                editor.Select(ticket);
                editor.EditSelected();
                return true;
            }

            LayoutRect view = Viewport();
            if (IsMonth)
            {
                if (e.point.Y < arrangedRect.y + HeaderSize) return base.OnPointerTap(e);
                DateOnly day = DayAt(e.point);
                editor.NewAt(TimeRange.Days(day, day), this, e.point);
            }
            else if (e.point.X < arrangedRect.x + Gutter || e.point.Y < view.y + HeaderSize) return base.OnPointerTap(e);
            else if (e.point.Y < view.y + TopHeight)
            {
                DateOnly day = DayAt(e.point);
                editor.NewAt(TimeRange.Days(day, day), this, e.point);
            }
            else
            {
                DateTime at = TimeAt(e.point);
                DateTime start = new DateTime(at.Ticks - at.Ticks % snap.Ticks);
                editor.NewAt(new TimeRange(start, start.AddHours(1), false, null), this, e.point);
            }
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
