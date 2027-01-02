using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Core.UI.Controls
{
    // A file or folder the host found for the box, and what taking it does in the box's window.
    public readonly struct CommandItem
    {
        public readonly string name;
        public readonly string place;
        public readonly PaletteRole colour;
        public readonly Action<RenderWindow> run;

        public CommandItem(string name, string place, PaletteRole colour, Action<RenderWindow> run)
        {
            this.name = name;
            this.place = place;
            this.colour = colour;
            this.run = run;
        }
    }

    // One row of the box's list: a heading, the line between the groups, or something to take.
    public readonly struct CommandRow : IListItem
    {
        private readonly int row;

        // its place among the rows that can be taken
        public readonly int index;

        public readonly string name;
        public readonly string place;
        public readonly PaletteRole colour;
        private readonly bool isHighlit;

        public bool isFilesHeading { get; init; }
        public bool isMenusHeading { get; init; }
        public bool isLine { get; init; }

        public PaletteRole ground => isHighlit ? PaletteRole.SubField : PaletteRole.Clear;
        public AccentRole accent => isHighlit ? AccentRole.Row : AccentRole.None;

        public object Key => row;

        internal CommandRow(int row)
        {
            this.row = row;
            index = -1;
            name = "";
            place = "";
        }

        internal CommandRow(int row, int index, string name, string place, PaletteRole colour, bool isHighlit)
        {
            this.row = row;
            this.index = index;
            this.name = name;
            this.place = place;
            this.colour = colour;
            this.isHighlit = isHighlit;
        }
    }

    // The title bar's box: lists the files, folders and menu entries whose names match what is typed.
    [A_XSDType("CommandBox", "UI")]
    public sealed class CommandBoxControl : TextBoxControl
    {
        // How the host finds files and folders by name; it hands them back on the main thread, again when more were
        // read, and says whether these are the last.
        public static Action<string, Action<CommandItem[], bool>>? findFiles;

        // the box whose list is open
        private static CommandBoxControl? open;

        [A_XSDElementProperty("Menus", "UI", "The menus whose entries the box finds, by name, separated by commas.")]
        public string menus = string.Empty;
        [A_XSDElementProperty("MenuRows", "UI", "The most menu entries the list shows.")]
        public int menuRows;
        [A_XSDElementProperty("Gap", "UI", "Space between the box and its list, in pixels.")]
        public float gap;
        [A_XSDElementProperty("FocusEdge", "UI", "The palette colour the box's edge takes while it is typed in.")]
        public PaletteRole focusEdge;

        private ContainerControl? list;
        private int highlight;

        // what had the focus before the box, and the edge the box had
        private Control? previous;
        private PaletteRole restEdge;

        // what the query found
        private CommandItem[] files = Array.Empty<CommandItem>();
        private (ContextMenuButton button, string place, int score)[] entries = Array.Empty<(ContextMenuButton, string, int)>();
        private int entryCount;

        // whether the query's files are still to come, or more of them, and whether Enter was pressed before them
        private bool isWaiting;
        private bool isPartial;
        private bool takesWhenFound;

        private readonly List<(ContextMenuButton button, string place)> buttons = new List<(ContextMenuButton, string)>(32);

        private int Count => files.Length + entryCount;

        public override bool takesActiveControl => false;

        public CommandBoxControl()
        {
            onEdited = Edited;
            onCommit = _ => Entered();
            onCancel = GiveBack;
            onBlur = Blurred;
        }

        public override void OnDestroy()
        {
            if (open == this) ContextMenus.Close();
            base.OnDestroy();
        }

        #region ---- focus ----
        [A_XSDActionDependency("CommandBox.Focus", "Any", "Puts the caret in the title bar box of the window being worked in")]
        public static void FocusBox()
        {
            if (In(UIActions.Invoking()?.ui?.uiRoot) is not CommandBoxControl box) return;

            if (!box.isEditing) box.TakeFocus();
            box.Focus();
            box.Show();
        }

        private static CommandBoxControl? In(Control? control)
        {
            if (control == null) return null;
            if (control is CommandBoxControl box) return box;

            List<Entity> parts = control.children;
            for (int i = 0; i < parts.Count; i++)
                if (parts[i] is Control part && In(part) is CommandBoxControl found) return found;

            return null;
        }

        public override bool OnPointerPress(PointerEvent e)
        {
            if (e.button != PointerEvent.leftButton) return false;

            if (!isEditing) TakeFocus();
            base.OnPointerPress(e);
            Show();
            return true;
        }

        private void TakeFocus()
        {
            Control active = UIEngine.activeControl;
            if (active != null && active != this) previous = active;
            UIEngine.SetActiveControl(this);

            if (edgeRole != focusEdge) restEdge = edgeRole;
            edgeRole = focusEdge;

            buttons.Clear();
            foreach (string menu in menus.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                ContextMenus.CollectButtons(menu, this, buttons);
        }

        // Empties the box and gives the focus back to what had it, unless that is gone or in another window.
        private void GiveBack()
        {
            Control? back = previous;
            Empty();
            bool canTake = back != null && !back.destroyed && UIEngine.WindowOf(back) == UIEngine.WindowOf(this);
            UIEngine.SetActiveControl(canTake ? back! : this);
        }

        private void Blurred()
        {
            for (Control? c = UIEngine.activeControl; c != null; c = c.parent as Control)
                if (c == list) return;

            Empty();
        }

        private void Empty()
        {
            previous = null;
            text = string.Empty;
            files = Array.Empty<CommandItem>();
            entryCount = 0;
            isWaiting = false;
            isPartial = false;
            takesWhenFound = false;
            edgeRole = restEdge;
            if (open == this) ContextMenus.Close();
        }
        #endregion

        #region ---- finding ----
        private void Edited(string text)
        {
            string query = text.Trim();
            highlight = 0;
            takesWhenFound = false;
            MatchEntries(query);
            if (query.Length == 0) files = Array.Empty<CommandItem>();

            isWaiting = query.Length > 0 && findFiles != null;
            isPartial = false;
            Show();
            if (isWaiting) findFiles!(query, (found, isFinal) => Found(query, found, isFinal));
        }

        private void Found(string query, CommandItem[] found, bool isFinal)
        {
            if (destroyed || !isEditing || text.Trim() != query) return;

            // a highlight moved onto a menu entry stays on it
            if (highlight > 0 && highlight >= files.Length) highlight += found.Length - files.Length;
            files = found;
            isWaiting = false;
            isPartial = !isFinal;
            highlight = Math.Clamp(highlight, 0, Math.Max(0, Count - 1));
            Show();

            bool takes = takesWhenFound && CanTake;
            if (takes || isFinal) takesWhenFound = false;
            if (takes) Commit();
        }

        // Whether Enter takes the highlighted row now: a file is listed, the highlight was moved, or no more files come.
        private bool CanTake => !isWaiting && Count > 0 && (!isPartial || files.Length > 0 || highlight > 0);

        // The menu entries closest to the query, equal ones in their menus' order.
        private void MatchEntries(string query)
        {
            if (entries.Length != menuRows) entries = new (ContextMenuButton, string, int)[menuRows];
            entryCount = 0;
            string folded = TextFolder.Fold(query);
            for (int i = 0; i < buttons.Count; i++)
            {
                (ContextMenuButton button, string place) = buttons[i];
                int score = NameIndex.Score(button.text, TextFolder.Fold(button.text), query, folded);
                if (score < 0) continue;
                if (entryCount < entries.Length) entryCount++;
                else if (entryCount == 0 || entries[entryCount - 1].score <= score) continue;

                int at = entryCount - 1;
                for (; at > 0 && entries[at - 1].score > score; at--) entries[at] = entries[at - 1];
                entries[at] = (button, place, score);
            }
        }
        #endregion

        #region ---- list ----
        private void Show()
        {
            if (Count == 0)
            {
                if (open == this) ContextMenus.Close();
                return;
            }

            CommandRow[] rows = Rows();
            if (list != null)
            {
                list.Fill<CommandRow>(rows);
                return;
            }

            ContainerControl opened = (ContainerControl)ParseXML("command-list");
            opened.Fill<CommandRow>(rows);
            ContextMenus.Open(new List<ContextMenuEntry>(1) { new ContextMenuContent(opened) }, this,
                new Vector2(arrangedRect.x, arrangedRect.Bottom + gap), onClosed: Closed);
            list = opened;
            open = this;
        }

        private void Closed()
        {
            list = null;
            if (open == this) open = null;
        }

        private CommandRow[] Rows()
        {
            int headings = files.Length > 0 && entryCount > 0 ? 3 : 1;
            CommandRow[] rows = new CommandRow[Count + headings];
            int row = 0;
            if (files.Length > 0) rows[row] = new CommandRow(row++) { isFilesHeading = true };
            for (int i = 0; i < files.Length; i++)
                rows[row] = new CommandRow(row++, i, files[i].name, files[i].place, files[i].colour, i == highlight);

            if (files.Length > 0 && entryCount > 0) rows[row] = new CommandRow(row++) { isLine = true };
            if (entryCount > 0) rows[row] = new CommandRow(row++) { isMenusHeading = true };
            for (int i = 0; i < entryCount; i++)
            {
                int index = files.Length + i;
                rows[row] = new CommandRow(row++, index, entries[i].button.text, entries[i].place, PaletteRole.Clear, index == highlight);
            }
            return rows;
        }

        // Up and Down move the highlight while the list is open.
        public override void MoveCaret(CaretMove move, bool extend)
        {
            if (open != this || move != CaretMove.Up && move != CaretMove.Down)
            {
                base.MoveCaret(move, extend);
                return;
            }

            highlight = (highlight + (move == CaretMove.Down ? 1 : Count - 1)) % Count;
            Show();
        }
        #endregion

        #region ---- taking ----
        private void Entered()
        {
            if (CanTake)
            {
                Take(highlight);
                return;
            }

            takesWhenFound = isWaiting || isPartial;
            Focus();
        }

        [A_XSDActionDependency("CommandBox.Take", "UI", "Opens or runs the clicked row of the title bar box's list")]
        public static void TakePressed()
        {
            if (open is not CommandBoxControl box || !ItemList.TryItem(UIEngine.pressTarget, out CommandRow row)) return;

            if (row.index < 0 || row.index >= box.Count) return;

            Action take = box.TakeOf(row.index);
            Engine.Post(() => { if (open == box) take(); });
        }

        private void Take(int index) => TakeOf(index)();

        // What taking a row does: opens its file or folder in the box's window, or runs its menu entry on what had the focus.
        private Action TakeOf(int index)
        {
            if (index < files.Length)
            {
                CommandItem item = files[index];
                return () =>
                {
                    RenderWindow window = UIEngine.WindowOf(this);
                    Empty();
                    UIEngine.SetActiveControl(this);
                    item.run(window);
                };
            }

            ContextMenuButton button = entries[index - files.Length].button;
            return () =>
            {
                GiveBack();
                button.action?.Invoke();
            };
        }
        #endregion
    }
}
