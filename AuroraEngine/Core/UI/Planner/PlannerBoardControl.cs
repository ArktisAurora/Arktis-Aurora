using ArctisAurora.Core.Animation;
using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.Core.Users;
using ArctisAurora.EngineWork;
using CursorShape = Silk.NET.GLFW.CursorShape;
using System.Numerics;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.UI.Planner
{
    // One category's column, or the Done column without a category. Its edge has the column's own colour unless a dragged
    // card would land in it.
    public readonly struct ColumnItem : IListItem
    {
        public readonly PlannerCategory? category;
        public readonly float width;
        public readonly string title;
        public readonly string count;
        public readonly PaletteRole edge;

        public bool isDone => category == null;
        public string color => category?.colorHex ?? PlannerDocument.defaultColor;
        public object Key => category ?? (object)nameof(isDone);

        public ColumnItem(PlannerCategory? category, float width, string title, string count, PaletteRole edge = PaletteRole.Chrome)
        {
            this.category = category;
            this.width = width;
            this.title = title;
            this.count = count;
            this.edge = edge;
        }

        public ColumnItem With(float width, PaletteRole edge) => new ColumnItem(category, width, title, count, edge);
    }

    // One ticket in a column, the row a new one is typed in, or the row that opens the archive.
    public readonly struct CardItem : IListItem
    {
        public readonly PlannerTicket? ticket;
        public readonly bool isAdd;
        public readonly bool isArchive;

        // the archive row's
        public readonly string count;
        public readonly string arrow;

        public object Key => ticket ?? (object)(isAdd ? nameof(isAdd) : nameof(isArchive));

        public static CardItem Add => new CardItem(null, true, false, "", "");

        public CardItem(PlannerTicket ticket) : this(ticket, false, false, "", "") { }

        private CardItem(PlannerTicket? ticket, bool isAdd, bool isArchive, string count, string arrow)
        {
            this.ticket = ticket;
            this.isAdd = isAdd;
            this.isArchive = isArchive;
            this.count = count;
            this.arrow = arrow;
        }

        public static CardItem Archive(int count, bool isOpen) =>
            new CardItem(null, false, true, count.ToString(), isOpen ? "chevron-down" : "chevron-right");
    }

    // A card's checkbox.
    public readonly struct CardTick : IListItem
    {
        public readonly bool isDone;
        public readonly string color;

        public object Key => nameof(CardTick);

        public CardTick(bool isDone, string color)
        {
            this.isDone = isDone;
            this.color = color;
        }
    }

    // The colour over a card.
    public readonly struct CardStrip : IListItem
    {
        public readonly string color;

        public object Key => nameof(CardStrip);

        public CardStrip(string color)
        {
            this.color = color;
        }
    }

    // One line of a card's text, known by its place.
    public readonly struct CardLine : IListItem
    {
        private readonly int place;
        public readonly string text;
        public readonly PaletteRole ink;
        public readonly float struck;

        // a sub-task's, with its own checkbox
        public readonly bool isSubTask;
        public readonly string color;

        public bool isTitle => place == 0;
        public bool isSubDone => isSubTask && struck > 0f;
        public object Key => place;

        public CardLine(int place, string text, PaletteRole ink, bool isStruck = false)
        {
            this.place = place;
            this.text = text;
            this.ink = ink;
            struck = isStruck ? 1f : 0f;
            color = PlannerDocument.defaultColor;
        }

        public CardLine(int place, PlannerTicket subTask, string color) : this(place, subTask.name, subTask.done != null ? PaletteRole.MutedInk : PaletteRole.Ink, subTask.done != null)
        {
            isSubTask = true;
            this.color = color;
        }
    }

    // How many of a card's sub-tasks are done.
    public readonly struct CardProgress : IListItem
    {
        public readonly string text;

        public object Key => nameof(CardProgress);

        public CardProgress(string text)
        {
            this.text = text;
        }
    }

    // One assignee of a card's ticket, known by its place.
    public readonly struct CardChip : IListItem
    {
        private readonly int place;
        public readonly string initials;

        public object Key => place;

        public CardChip(int place, string initials)
        {
            this.place = place;
            this.initials = initials;
        }
    }

    // A planner's tickets as cards in a column per category, the done ones in a last column with the archive under them.
    [A_XSDType("PlannerBoard", "UI")]
    public class PlannerBoardControl : StackPanelControl
    {
        [A_XSDElementProperty("MinColumnWidth", "UI", "Narrowest a column can be dragged, in pixels.")]
        public float minColumnWidth;
        [A_XSDElementProperty("MaxColumnWidth", "UI", "Widest a column can be dragged, in pixels.")]
        public float maxColumnWidth;
        [A_XSDElementProperty("GripSize", "UI", "How far from a column's right edge a press still takes it, in pixels.")]
        public float gripSize;
        [A_XSDElementProperty("DropGap", "UI", "Height of the gap opened where a dragged card would land, in pixels.")]
        public float dropGap;

        private readonly PlannerEditorControl editor;

        // the columns shown, left to right, and their cards one column after another
        private readonly List<ColumnItem> columns = new List<ColumnItem>(8);
        private readonly List<CardItem> cards = new List<CardItem>(64);
        private readonly List<int> cardStarts = new List<int>(8);

        // one card's text and assignees while it is written
        private readonly List<CardLine> lines = new List<CardLine>(8);
        private readonly List<CardChip> chips = new List<CardChip>(4);

        // the drop marker: the column outlined and the card a gap is opened beside
        private int markedColumn = -1;
        private int markedIndex = -1;
        private TicketCard? markedCard;
        private bool rebuildPending;

        // the archive's tickets shown under Done, the card closing before its ticket moves, and the ticket to open a card for
        private bool archiveOpen;
        private TicketCard? leaving;
        private PlannerTicket? arriving;

        // the content zoom the columns are at
        private float shownZoom = 1f;

        // the column whose right edge is being dragged
        private int resizing = -1;
        private float pressWidth;
        private float pressX;
        private CursorShape shownCursor = CursorShape.Arrow;

        public PlannerBoardControl(PlannerEditorControl editor)
        {
            this.editor = editor;
            ParseXML("planner-board", this);
            Rezoom();
        }

        private float Zoom => editor.contentZoom;

        // Re-lays the board at the editor's content zoom.
        internal void Rezoom()
        {
            ScaleBy(Zoom / shownZoom);
            shownZoom = Zoom;
            Refill();
        }

        // Tickets or categories changed; the columns are filled again next tick, once however many edits land.
        internal void RebuildSoon()
        {
            if (rebuildPending) return;
            rebuildPending = true;
            Engine.Post(() =>
            {
                rebuildPending = false;
                if (!destroyed && leaving == null) Refill();
            });
        }

        #region ---- ticking ----
        // A card's checkbox was pressed: its ticket is ticked or unticked at once, and its card closes before it moves.
        private void Tick(TicketCard card)
        {
            if (leaving != null) Refill();
            if (card.destroyed) return;

            PlannerTicket ticket = card.ticket;
            bool isDone = !ticket.isDone;
            leaving = card;
            arriving = ticket;
            editor.SetDone(ticket, isDone);

            Action close = () =>
            {
                if (!ReferenceEquals(leaving, card)) return;
                leaving = null;
                RebuildSoon();
            };
            if (!isDone)
            {
                Animations.Play(card.slide, "expander-close", false, close);
                return;
            }
            card.tick.Fill<CardTick>([new CardTick(true, editor.document.ColorOf(ticket))]);
            Animations.Play(((Control)card.tick.children[0]).children[0], "tick-check", false);
            Animations.Play(card.lines.children[0], "tick-strike", false);
            Animations.Play(card.slide, "tick-leave", false, close);
        }

        // Shows the archived tickets under Done, or folds them away.
        private bool ToggleArchive(PointerEvent e)
        {
            if (e.button != PointerEvent.leftButton) return false;
            archiveOpen = !archiveOpen;
            RebuildSoon();
            return true;
        }

        internal void OpenArchive()
        {
            if (archiveOpen) return;
            archiveOpen = true;
            Refill();
        }
        #endregion

        #region ---- filling ----
        // Every column and card as the document has them.
        private void Refill()
        {
            leaving = null;
            if (!IsTyping())
                for (Control? control = UIEngine.activeControl?.parent as Control; control != null; control = control.parent as Control)
                    if (ReferenceEquals(control, this))
                    {
                        UIEngine.SetActiveControl(this);
                        break;
                    }
            Unmark();

            PlannerDocument document = editor.document;
            columns.Clear();
            cards.Clear();
            cardStarts.Clear();
            foreach (PlannerCategory category in document.categories)
            {
                cardStarts.Add(cards.Count);
                List<PlannerTicket> open = document.OpenIn(category);
                AddCards(open);
                cards.Add(CardItem.Add);
                columns.Add(new ColumnItem(category, category.width * Zoom, category.name, open.Count.ToString(), RestEdge(category)));
            }

            cardStarts.Add(cards.Count);
            List<PlannerTicket> done = document.DoneTickets(false);
            List<PlannerTicket> archived = document.DoneTickets(true);
            AddCards(done);
            if (archived.Count > 0) cards.Add(CardItem.Archive(archived.Count, archiveOpen));
            if (archiveOpen) AddCards(archived);
            columns.Add(new ColumnItem(null, PlannerCategory.defaultWidth * Zoom, "Done", done.Count.ToString()));
            cardStarts.Add(cards.Count);

            Fill<ColumnItem>(CollectionsMarshal.AsSpan(columns));
            ReadOnlySpan<CardItem> shown = CollectionsMarshal.AsSpan(cards);
            for (int i = 0; i < columns.Count; i++)
            {
                PlannerColumnControl column = Column(i);
                ReadOnlySpan<CardItem> own = shown[cardStarts[i]..cardStarts[i + 1]];
                column.board = this;
                column.category = columns[i].category;
                column.Fill<CardItem>(own);

                int heading = column.children.Count - own.Length;
                for (int k = 0; k < own.Length; k++)
                {
                    Control row = (Control)column.children[heading + k];
                    if (own[k].ticket is PlannerTicket ticket) Write((TicketCard)row, ticket);
                    else if (own[k].isAdd) WireAdd((TextBoxControl)row.FindByName("PlannerColumn.Add"), columns[i].category!);
                    else row.RegisterOnRelease(ToggleArchive);
                }
            }
            arriving = null;
        }

        // Whether a new ticket is being typed in a column that stays.
        private bool IsTyping()
        {
            if (UIEngine.activeControl is not TextBoxControl) return false;
            for (Control? control = UIEngine.activeControl; control != null; control = control.parent as Control)
                if (control is PlannerColumnControl column) return column.category != null && editor.document.categories.Contains(column.category);
            return false;
        }

        private void AddCards(List<PlannerTicket> tickets)
        {
            for (int i = 0; i < tickets.Count; i++)
                cards.Add(new CardItem(tickets[i]));
        }

        // Enter adds a ticket with the typed name, and the box stays ready for the next.
        private void WireAdd(TextBoxControl box, PlannerCategory category)
        {
            box.onCommit = typed =>
            {
                string name = typed.Trim();
                box.text = "";
                box.Focus();
                if (name.Length > 0) editor.AddNamed(category, name);
            };
            box.onCancel = () =>
            {
                box.text = "";
                UIEngine.SetActiveControl(this);
            };
        }

        // A card's colour, checkbox, name, deadline and assignees; opened, its description, dates and creator too.
        private void Write(TicketCard card, PlannerTicket ticket)
        {
            string color = editor.document.ColorOf(ticket);
            card.board = this;
            card.ticket = ticket;
            card.Fill<CardStrip>([new CardStrip(color)]);
            card.tick.Fill<CardTick>([new CardTick(ticket.isDone, color)]);
            ((Control)card.tick.children[0]).RegisterOnRelease(e =>
            {
                if (e.button == PointerEvent.leftButton) Engine.Post(() => { if (!card.destroyed && !destroyed) Tick(card); });
                return true;
            });

            int subTasks = ticket.subTasks?.Count ?? 0;
            card.firstSubTask = int.MaxValue;
            lines.Clear();
            lines.Add(new CardLine(0, ticket.name, ticket.isDone ? PaletteRole.MutedInk : PaletteRole.Ink, ticket.isDone));
            if (ReferenceEquals(ticket, editor.expanded))
            {
                if (ticket.description.Length > 0)
                    foreach (string line in ticket.description.Split('\n'))
                        lines.Add(new CardLine(lines.Count, line, PaletteRole.Ink));
                if (ticket.hasTime) lines.Add(new CardLine(lines.Count, Dates(ticket.time), PaletteRole.MutedInk));
                if (ticket.creator is User creator) lines.Add(new CardLine(lines.Count, $"by {creator.name}", PaletteRole.MutedInk));
                card.firstSubTask = lines.Count;
                for (int i = 0; i < subTasks; i++) lines.Add(new CardLine(lines.Count, ticket.subTasks![i], color));
            }
            card.lines.Fill<CardLine>(CollectionsMarshal.AsSpan(lines));

            bool hasDeadline = ticket.hasTime && !ticket.isDone;
            if (hasDeadline) card.due.Fill<DeadlineChip>([DeadlineChip.Of(ticket.time, editor.Now)]);
            card.due.hidden = !hasDeadline;

            chips.Clear();
            foreach (User assignee in ticket.assignees)
                chips.Add(new CardChip(chips.Count, assignee.initials));
            card.chips.Fill<CardChip>(CollectionsMarshal.AsSpan(chips));
            card.chips.hidden = chips.Count == 0 && subTasks == 0;

            int done = 0;
            for (int i = 0; i < subTasks; i++)
                if (ticket.subTasks![i].done != null) done++;
            if (subTasks > 0) card.progress.Fill<CardProgress>([new CardProgress($"{done} / {subTasks}")]);
            card.progress.hidden = subTasks == 0;
            card.foot.hidden = !hasDeadline && chips.Count == 0 && subTasks == 0;
            card.ShowFound(editor.IsFound(ticket, out bool isPicked), isPicked);

            Animations.StopAll(card.slide);
            card.slide.reveal = 1f;
            if (ReferenceEquals(ticket, arriving)) Animations.Play(card.slide, "expander-open", false);
        }

        // Rings the cards search found something in, and edges the columns whose names it did.
        internal void ShowFound()
        {
            if (columns.Count != children.Count) return;

            for (int i = 0; i < columns.Count; i++)
            {
                if (i != markedColumn && columns[i].edge != RestEdge(columns[i].category)) SetColumn(i, columns[i].width, RestEdge(columns[i].category));
                foreach (Entity child in Column(i).children)
                    if (child is TicketCard card) card.ShowFound(editor.IsFound(card.ticket, out bool isPicked), isPicked);
            }
        }

        // A column's edge while no card is dragged over it.
        private PaletteRole RestEdge(PlannerCategory? category) => category != null && editor.IsFound(category, out _) ? PaletteRole.Accent : PaletteRole.Chrome;

        // Where a ticket's card or a category's heading sits; null for one not here.
        internal LayoutRect? ScrollRect(object holder)
        {
            if (holder is PlannerTicket ticket) return CardOf(ticket)?.arrangedRect;

            for (int i = 0; i < columns.Count; i++)
                if (ReferenceEquals(columns[i].category, holder)) return Column(i).arrangedRect with { height = 0f };
            return null;
        }

        // Shows a column at another width or with another edge.
        private void SetColumn(int column, float width, PaletteRole edge)
        {
            columns[column] = columns[column].With(width, edge);
            Fill<ColumnItem>(CollectionsMarshal.AsSpan(columns));
        }

        private PlannerColumnControl Column(int index) => (PlannerColumnControl)children[index];

        // The cards in view.
        internal void ShownTasks(List<ShownTask> into)
        {
            LayoutRect view = parent is Control viewport ? viewport.arrangedRect : arrangedRect;
            for (int i = 0; i < columns.Count; i++)
                foreach (Entity child in Column(i).children)
                    if (child is TicketCard card && card.arrangedRect.Overlaps(view)) into.Add(new ShownTask(card.ticket, card.arrangedRect));
        }
        #endregion

        public TicketCard? CardOf(PlannerTicket ticket)
        {
            for (int i = 0; i < columns.Count; i++)
                foreach (Entity child in Column(i).children)
                    if (child is TicketCard card && ReferenceEquals(card.ticket, ticket)) return card;
            return null;
        }

        // A category's cards, or the Done column's when it is null.
        public IReadOnlyList<TicketCard> CardsIn(PlannerCategory? category)
        {
            List<TicketCard> found = new List<TicketCard>(8);
            for (int i = 0; i < columns.Count; i++)
                if (ReferenceEquals(columns[i].category, category))
                    foreach (Entity child in Column(i).children)
                        if (child is TicketCard card) found.Add(card);
            return found;
        }

        #region ---- drop ----
        // The column under a point, the nearest one beside it otherwise, and how many of its other cards sit above the point.
        private bool DropAt(Control dragged, Vector2 point, out int column, out int index)
        {
            column = -1;
            index = 0;
            if (dragged is not TicketCard card || !ReferenceEquals(card.board, this) || columns.Count == 0) return false;

            float nearest = float.MaxValue;
            for (int i = 0; i < columns.Count; i++)
            {
                LayoutRect rect = Column(i).arrangedRect;
                float distance = point.X < rect.x ? rect.x - point.X : point.X > rect.Right ? point.X - rect.Right : 0f;
                if (distance < nearest)
                {
                    nearest = distance;
                    column = i;
                }
            }

            foreach (Entity child in Column(column).children)
                if (child is TicketCard other && !ReferenceEquals(other, card) && other.arrangedRect.y + other.arrangedRect.height * 0.5f < point.Y) index++;
            return true;
        }

        public override bool DraggingOverStart(Control dragged, Vector2 point) => Mark(dragged, point);

        public override bool DraggingOver(Control dragged, Vector2 point) => Mark(dragged, point);

        public override bool DraggingOverEnd(Control dragged)
        {
            if (dragged is not TicketCard) return false;
            Unmark();
            return true;
        }

        public override bool FinishDrag(Control dragged, Vector2 point)
        {
            if (!DropAt(dragged, point, out int column, out int index)) return false;
            PlannerTicket ticket = ((TicketCard)dragged).ticket;
            PlannerCategory? category = columns[column].category;
            Engine.Post(() =>
            {
                if (destroyed) return;
                if (category != null) editor.MoveTicket(ticket, category, index);
                else editor.SetDone(ticket, true);
            });
            return true;
        }

        private bool Mark(Control dragged, Vector2 point)
        {
            if (!DropAt(dragged, point, out int column, out int index)) return false;
            if (column == markedColumn && index == markedIndex) return true;

            Unmark();
            markedColumn = column;
            markedIndex = index;
            SetColumn(column, columns[column].width, PaletteRole.Accent);
            if (columns[column].isDone) return true;

            // the gap is over the card the drop lands before, or under the last one
            int passed = 0;
            bool isBefore = false;
            foreach (Entity child in Column(column).children)
            {
                if (child is not TicketCard other || ReferenceEquals(other, dragged)) continue;
                markedCard = other;
                isBefore = passed++ == index;
                if (isBefore) break;
            }
            if (markedCard == null) return true;

            float gap = dropGap * Zoom;
            markedCard.margin = isBefore ? new Thickness(gap, 0f, 0f, 0f) : new Thickness(0f, 0f, gap, 0f);
            return true;
        }

        private void Unmark()
        {
            if (markedColumn >= 0) SetColumn(markedColumn, columns[markedColumn].width, RestEdge(columns[markedColumn].category));
            if (markedCard != null) markedCard.margin = new Thickness(0f);
            markedColumn = -1;
            markedCard = null;
            markedIndex = -1;
        }
        #endregion

        #region ---- column resize ----
        private int EdgeAt(Vector2 point)
        {
            for (int i = 0; i < columns.Count; i++)
                if (!columns[i].isDone && MathF.Abs(point.X - Column(i).arrangedRect.Right) <= gripSize) return i;
            return -1;
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            if (e.button == PointerEvent.leftButton && EdgeAt(e.point) is int edge && edge >= 0)
            {
                resizing = edge;
                pressWidth = columns[edge].category!.width;
                pressX = e.point.X;
                StartDrag();
                return true;
            }
            return base.OnPointerPress(e);
        }

        // A click off every card folds the expanded one away.
        public override bool OnPointerRelease(PointerEvent e)
        {
            if (e.button == PointerEvent.leftButton && e.tapCount == 1) editor.Expand(null);
            return base.OnPointerRelease(e);
        }

        public override void OnDrag(PointerEvent e)
        {
            base.OnDrag(e);
            if (resizing < 0) return;
            float width = Math.Clamp(pressWidth + (e.point.X - pressX) / Zoom, minColumnWidth, maxColumnWidth);
            columns[resizing].category!.width = width;
            SetColumn(resizing, width * Zoom, columns[resizing].edge);
        }

        public override void OnDragStop(bool accepted)
        {
            base.OnDragStop(accepted);
            if (resizing < 0) return;
            if (columns[resizing].category!.width != pressWidth) editor.document.unsaved = true;
            resizing = -1;
            ShowCursor(CursorShape.Arrow);
        }

        public override bool OnPointerMove(PointerEvent e)
        {
            if (resizing < 0) ShowCursor(EdgeAt(e.point) >= 0 ? CursorShape.HResize : CursorShape.Arrow);
            return base.OnPointerMove(e);
        }

        public override bool OnPointerExit(PointerEvent e)
        {
            if (resizing < 0) ShowCursor(CursorShape.Arrow);
            return base.OnPointerExit(e);
        }

        private void ShowCursor(CursorShape shape)
        {
            if (shownCursor == shape) return;
            shownCursor = shape;
            UIEngine.WindowOf(this)?.os.ChangeCursor(shape);
        }
        #endregion

        // One category's column, or Done without one: a press picks its category, a double click edits it.
        [A_XSDType("PlannerColumn", "UI")]
        public sealed class PlannerColumnControl : StackPanelControl
        {
            internal PlannerBoardControl board = null!;
            internal PlannerCategory? category;

            public PlannerColumnControl() => ParseXML("planner-column", this);

            public override bool OnPointerPress(PointerEvent e)
            {
                bool handled = base.OnPointerPress(e);
                board.editor.PickCategory(category, this, e.point);
                return handled;
            }

            public override bool OnPointerTap(PointerEvent e)
            {
                if (e.tapCount != 2) return base.OnPointerTap(e);
                board.editor.EditPickedCategory();
                return true;
            }
        }

        // One ticket's card; a press dragged past a few pixels carries it to another place on the board.
        [A_XSDType("PlannerCard", "UI")]
        public sealed class TicketCard : OverlayControl
        {
            [A_XSDElementProperty("DragDistance", "UI", "How far a press moves before the card is carried, in pixels.")]
            public float dragDistance;

            public PlannerBoardControl board { get; internal set; } = null!;
            public PlannerTicket ticket { get; internal set; } = null!;

            // its parts, in PlannerCard.ui.axml
            internal readonly ContainerControl lines;
            internal readonly ContainerControl chips;
            internal readonly ContainerControl tick;
            internal readonly ContainerControl due;
            internal readonly ContainerControl progress;
            internal readonly Control foot;
            internal readonly RevealControl slide;
            private readonly Control found;
            private readonly Control foundPicked;

            // the line its sub-tasks start at, while it is open
            internal int firstSubTask = int.MaxValue;

            private Vector2 grab;
            private bool armed;

            public TicketCard()
            {
                ParseXML("planner-card", this);
                lines = (ContainerControl)FindByName("PlannerCard.Lines");
                chips = (ContainerControl)FindByName("PlannerCard.Chips");
                tick = (ContainerControl)FindByName("PlannerCard.Tick");
                due = (ContainerControl)FindByName("PlannerCard.Due");
                progress = (ContainerControl)FindByName("PlannerCard.Progress");
                foot = FindByName("PlannerCard.Foot");
                slide = (RevealControl)FindByName("PlannerCard.Slide");
                found = FindByName("PlannerCard.Found");
                foundPicked = FindByName("PlannerCard.FoundPicked");
            }

            // Rings the card when search found something in it, more strongly for the picked hit's.
            internal void ShowFound(bool isFound, bool isPicked)
            {
                Show(found, isFound && !isPicked);
                Show(foundPicked, isFound && isPicked);
            }

            private static void Show(Control ring, bool isShown)
            {
                if (ring.hidden != isShown) return;
                if (isShown) ring.Show(); else ring.Hide();
            }

            public override bool OnPointerPress(PointerEvent e)
            {
                base.OnPointerPress(e);
                board.editor.PickCategory(board.editor.document.CategoryOf(ticket), this, e.point);
                armed = e.button == PointerEvent.leftButton;
                grab = e.point;
                return armed;
            }

            // Keeps taps from reaching the column.
            public override bool OnPointerTap(PointerEvent e)
            {
                base.OnPointerTap(e);
                return true;
            }

            public override bool OnPointerMove(PointerEvent e)
            {
                if (armed)
                {
                    if (!InputHandler.instance.IsKeyDown(Keys.MouseLeft)) armed = false;
                    else if ((e.point - grab).Length() >= dragDistance)
                    {
                        armed = false;
                        StartDrag();
                        DragGhost.Show(this);
                    }
                }
                return base.OnPointerMove(e);
            }

            // A click selects the card and opens its description.
            public override bool OnPointerRelease(PointerEvent e)
            {
                armed = false;
                if (e.button != PointerEvent.leftButton || e.tapCount != 1) return base.OnPointerRelease(e);
                base.OnPointerRelease(e);
                if (SubTaskAt(e.point) is PlannerTicket subTask)
                {
                    Engine.Post(() => { if (!destroyed) board.editor.SetDone(subTask, subTask.done == null); });
                    return true;
                }
                board.editor.Select(ticket);
                board.editor.Expand(ticket);
                return true;
            }

            // The sub-task whose checkbox is under a point.
            private PlannerTicket? SubTaskAt(Vector2 point)
            {
                for (int i = firstSubTask; i < lines.children.Count; i++)
                    if (((Control)((Control)lines.children[i]).children[0]).arrangedRect.Contains(point)) return ticket.subTasks?[i - firstSubTask];
                return null;
            }

            public override void OnDragStop(bool accepted)
            {
                DragGhost.Hide();
                base.OnDragStop(accepted);
            }
        }

        // "7 Oct - 9 Oct" for whole days, with times otherwise, "Due 7 Oct" for a deadline.
        public static string Dates(TimeRange time)
        {
            if (time.shape == TimeShape.Deadline)
                return time.allDay ? $"Due {DateFormats.DayMonth(time.lastDay, true)}" : $"Due {DateFormats.DayMonth(time.end, false)} {DateFormats.Time(time.end)}";
            if (time.allDay)
            {
                DateTime last = time.end.AddDays(-1);
                return last <= time.start
                    ? DateFormats.DayMonth(time.start, true)
                    : $"{DateFormats.DayMonth(time.start, false)} - {DateFormats.DayMonth(last, true)}";
            }
            return $"{DateFormats.DayMonth(time.start, false)} {DateFormats.Time(time.start)} - {DateFormats.DayMonth(time.end, false)} {DateFormats.Time(time.end)}";
        }
    }
}
