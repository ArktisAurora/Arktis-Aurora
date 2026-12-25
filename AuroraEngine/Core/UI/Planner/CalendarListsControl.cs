using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Planner
{
    public enum ListColumnRow : byte { Folder, List, End, Source, Status, Outside }

    // One row of the full calendar's list column: a folder, a list in it, the place under the last of them, or where
    // outside calendars come from, what is wrong there and a calendar of it.
    public readonly struct ListColumnItem : IListItem
    {
        public readonly ListColumnRow row;
        public readonly ListIndex? folder;
        public readonly string path;
        public readonly string text;

        public string caption { get; init; } = string.Empty;
        public string color { get; init; } = PlannerDocument.defaultColor;
        public bool hasColor { get; init; }
        public bool isPlanner { get; init; }
        public bool isTicked { get; init; }
        public bool isTarget { get; init; }
        public OutsideCalendar? outside { get; init; }

        // whether it can be dragged, and whether a drop lands over it
        public bool isRanked { get; init; }
        public bool isMarked { get; init; }

        public object Key => (row, path);

        public ListColumnItem(ListColumnRow row, ListIndex? folder, string path, string text)
        {
            this.row = row;
            this.folder = folder;
            this.path = path;
            this.text = text;
        }

        public bool isFolder => row == ListColumnRow.Folder;
        public bool isList => row == ListColumnRow.List;
        public bool isSource => row == ListColumnRow.Source;
        public bool isStatus => row == ListColumnRow.Status;
        public bool isOutside => row == ListColumnRow.Outside;

        // what picks its look
        public bool isNotPlanner => !isPlanner;
        public bool isNotColoured => isPlanner || !hasColor;
        public bool isNotPlain => isPlanner || hasColor;
        public bool isNotTarget => !isTarget;
        public bool isNotRanked => !isRanked;
        public PaletteRole mark => isMarked ? PaletteRole.Accent : PaletteRole.Clear;
        public PaletteRole ink => isTicked ? PaletteRole.Ink : PaletteRole.MutedInk;
    }

    // The full calendar's lists by folder: ticked to show them, dragged by their grips to rank them.
    [A_XSDType("CalendarListColumn", "UI")]
    public sealed class CalendarListsControl : StackPanelControl
    {
        // its parts, in Controls.ui.axml
        private readonly ContainerControl rows;
        private readonly LabelControl hint;

        private ListColumnItem[] items = new ListColumnItem[32];
        private int count;
        private readonly List<ListIndex> folders = new List<ListIndex>(8);

        private readonly Action refill;
        private readonly Action<TabToolsControl.TabToolButton> tick;
        private readonly Action<TabToolsControl.TabToolButton> grab;

        // the row a drop would land over; -1 while nothing is dragged here
        private int marked = -1;

        public CalendarListsControl()
        {
            ControlParts.Build(this);
            rows = (ContainerControl)FindByName("CalendarListColumn.Rows");
            hint = (LabelControl)FindByName("CalendarListColumn.Hint");
            refill = () => { if (!destroyed) Refill(); };
            tick = Tick;
            grab = static button => button.StartDrag();
        }

        #region ---- filling ----
        public void Refill()
        {
            PaletteDefinition look = palette ?? Palettes.Default;
            string? target = AppCalendar.target?.path;
            count = 0;
            bool isRead = true;
            AppCalendar.Ranked(folders);
            for (int i = 0; i < folders.Count; i++)
            {
                isRead &= folders[i].isRead;
                AddFolder(folders[i], look, target);
            }
            bool isEmpty = count == 0;
            Add(new ListColumnItem(ListColumnRow.End, null, string.Empty, string.Empty));
            isEmpty &= !AddOutside();
            hint.text = !isEmpty ? "Tick a list to show it in the calendar." : isRead ? "No lists found" : "Looking for lists...";
            FillRows();
        }

        private void AddFolder(ListIndex folder, PaletteDefinition look, string? target)
        {
            int heading = count;
            bool isRanked = false;
            CalendarLists ticked = SettingsRegistry.Get<CalendarLists>();
            List<CalendarEntry> entries = ticked.entries;
            for (int e = 0; e < entries.Count; e++)
            {
                if (ticked.IndexOf(entries[e].path) != e) continue;
                for (int l = 0; l < folder.lists.Length; l++)
                {
                    if (!string.Equals(folder.lists[l].path, entries[e].path, StringComparison.OrdinalIgnoreCase) || AppCalendar.FolderOf(entries[e].path) != folder) continue;
                    if (!isRanked) Add(default);
                    isRanked = true;
                    Add(RowOf(folder, folder.lists[l], true, target));
                }
            }
            for (int l = 0; l < folder.lists.Length; l++)
            {
                if (AppCalendar.IsTicked(folder.lists[l].path) || AppCalendar.FolderOf(folder.lists[l].path) != folder) continue;
                if (count == heading) Add(default);
                Add(RowOf(folder, folder.lists[l], false, target));
            }
            if (count > heading)
                items[heading] = new ListColumnItem(ListColumnRow.Folder, folder, folder.root, folder.name)
                {
                    color = AppCalendar.folderColor?.Invoke(folder.root, look) ?? PlannerDocument.defaultColor,
                    isRanked = isRanked
                };
        }

        // The calendars that are no file, under where they come from; true when there are any.
        private bool AddOutside()
        {
            if (AppCalendar.outside is not IOutsideSource source || source.name.Length == 0) return false;

            Add(new ListColumnItem(ListColumnRow.Source, null, source.name, source.name));
            if (source.status.Length > 0) Add(new ListColumnItem(ListColumnRow.Status, null, string.Empty, source.status));
            OutsideCalendar[] calendars = source.calendars;
            for (int i = 0; i < calendars.Length; i++)
                Add(new ListColumnItem(ListColumnRow.Outside, null, calendars[i].key, calendars[i].name)
                {
                    caption = calendars[i].isWritable ? "Can be edited" : "Read-only",
                    color = calendars[i].colorHex,
                    hasColor = true,
                    isTicked = calendars[i].isTicked,
                    outside = calendars[i]
                });
            return calendars.Length > 0;
        }

        private static ListColumnItem RowOf(ListIndex folder, in FoundList list, bool isTicked, string? target)
        {
            NoteListSettings settings = list.settings;
            ReadOnlySpan<CalendarList> shown = AppCalendar.shown;
            for (int i = 0; i < shown.Length; i++)
                if (string.Equals(shown[i].path, list.path, StringComparison.OrdinalIgnoreCase)) settings = shown[i].settings;

            return new ListColumnItem(ListColumnRow.List, folder, list.path, list.name)
            {
                caption = Caption(settings, list.isPlanner),
                color = settings.colorHex ?? PlannerDocument.defaultColor,
                hasColor = settings.colorHex != null,
                isPlanner = list.isPlanner,
                isTicked = isTicked,
                isTarget = string.Equals(list.path, target, StringComparison.OrdinalIgnoreCase),
                isRanked = isTicked
            };
        }

        // "Always, 2 levels": how the list shows and how far down.
        private static string Caption(in NoteListSettings settings, bool isPlanner)
        {
            int step = settings.depthStep;
            string depth = isPlanner ? "tasks" : step == 0 ? "one entry" : step == 1 ? "1 level" : step == NoteListSettings.depths.Length - 1 ? "all levels" : $"{step} levels";
            return $"{(settings.isDatedOnly ? "Dated only" : "Always")} \u00B7 {depth}";
        }

        private void Add(in ListColumnItem item)
        {
            if (count == items.Length) Array.Resize(ref items, count * 2);
            items[count++] = item;
        }

        private void FillRows()
        {
            for (int i = 0; i < count; i++)
                if (items[i].isMarked != (i == marked)) items[i] = items[i] with { isMarked = i == marked };
            rows.Fill<ListColumnItem>(items.AsSpan(0, count));
            for (int i = 0; i < count; i++)
            {
                Control row = (Control)rows.children[i];
                if (items[i].isFolder || items[i].isList)
                    ((TabToolsControl.TabToolButton)row.FindByName("CalendarListColumn.Grip")).pressed = items[i].isRanked ? grab : null;
                if (!items[i].isList && !items[i].isOutside) continue;

                ((TabToolsControl.TabToolButton)row.FindByName("CalendarListColumn.Tick")).pressed = tick;
                ((TaskTickControl)row.FindByName("CalendarListColumn.Box")).Fill<TaskTick>(new[] { new TaskTick(items[i].isTicked, items[i].hasColor ? items[i].color : null) });
            }
        }
        #endregion

        private static void Tick(TabToolsControl.TabToolButton button)
        {
            if (!ItemList.TryItem(button, out ListColumnItem item)) return;

            Engine.Post(() =>
            {
                if (item.outside != null) AppCalendar.Tick(item.outside, !item.isTicked);
                else AppCalendar.Tick(item.path, !item.isTicked);
            });
        }

        #region ---- ranking ----
        public override bool DraggingOverStart(Control dragged, Vector2 point) => Mark(dragged, point);

        public override bool DraggingOver(Control dragged, Vector2 point) => Mark(dragged, point);

        public override bool DraggingOverEnd(Control dragged)
        {
            if (!ItemList.TryItem(dragged, out ListColumnItem _)) return false;

            marked = -1;
            Engine.Post(refill);
            return true;
        }

        public override bool FinishDrag(Control dragged, Vector2 point)
        {
            if (!ItemList.TryItem(dragged, out ListColumnItem item) || DropAt(item, point) is not int at) return false;

            ListColumnItem over = items[at];
            Engine.Post(() =>
            {
                if (item.isList) AppCalendar.Move(item.path, over is { isList: true, isRanked: true } && over.folder == item.folder ? over.path : null);
                else AppCalendar.MoveFolder(item.folder!, over is { isFolder: true, isRanked: true } ? over.folder : null);
            });
            return true;
        }

        private bool Mark(Control dragged, Vector2 point)
        {
            if (!ItemList.TryItem(dragged, out ListColumnItem item) || DropAt(item, point) is not int at) return false;
            if (at == marked) return true;

            marked = at;
            Engine.Post(refill);
            return true;
        }

        // The row nearest a point that a dragged one can land over.
        private int? DropAt(in ListColumnItem dragged, Vector2 point)
        {
            int? nearest = null;
            float least = float.MaxValue;
            bool wasPlace = false;
            for (int i = 0; i < count && i < rows.children.Count; i++)
            {
                bool isPlace = dragged.isList ? items[i].isList && items[i].isRanked && items[i].folder == dragged.folder : items[i].isFolder && items[i].isRanked;
                bool isAfter = wasPlace && !isPlace && (dragged.isList || !items[i].isList);
                if (dragged.isList || !items[i].isList) wasPlace = isPlace;
                if (!isPlace && !isAfter) continue;

                float distance = MathF.Abs(((Control)rows.children[i]).arrangedRect.y - point.Y);
                if (distance >= least) continue;
                least = distance;
                nearest = i;
            }
            return nearest;
        }
        #endregion
    }
}
