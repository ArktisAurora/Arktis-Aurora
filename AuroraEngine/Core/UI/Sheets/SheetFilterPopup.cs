using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Sheets
{
    // One value of a filtered column.
    public readonly struct FilterValueItem : IListItem
    {
        public readonly int index;
        public readonly string text;
        public readonly bool isTicked;

        public object Key => index;

        public FilterValueItem(int index, string text, bool isTicked)
        {
            this.index = index;
            this.text = text;
            this.isTicked = isTicked;
        }
    }

    // What a filter keeps of one column, asked in a popup under the button on its header: a condition and a tick per value.
    internal sealed class SheetFilterPopup
    {
        private const string document = "sheet-filter";

        // how many values are listed at once; a search finds the others
        private const int mostListed = 200;

        private readonly SheetEditorControl editor;
        private readonly Control from;
        private readonly int column;

        private readonly Control content;
        private readonly DropdownControl test;
        private readonly TextBoxControl value;
        private readonly TextBoxControl other;
        private readonly TextBoxControl search;
        private readonly CheckBoxControl all;
        private readonly ContainerControl rows;
        private readonly Control more;

        // the column's values in sort order, and which are kept
        private readonly string[] values;
        private readonly bool[] ticked;

        // the popup on screen; null when none is open
        private static SheetFilterPopup? open;

        public static void Open(SheetEditorControl editor, Control from, Vector2 point, int column)
        {
            if (editor.editing || editor.page.filter is not SheetFilter filter || column < filter.range.left || column > filter.range.right) return;
            new SheetFilterPopup(editor, from, column, filter).Show(point);
        }

        private SheetFilterPopup(SheetEditorControl editor, Control from, int column, SheetFilter filter)
        {
            this.editor = editor;
            this.from = from;
            this.column = column;
            content = Control.ParseXML(document);
            test = (DropdownControl)content.FindByName("SheetFilter.Test");
            value = (TextBoxControl)content.FindByName("SheetFilter.Value");
            other = (TextBoxControl)content.FindByName("SheetFilter.Other");
            search = (TextBoxControl)content.FindByName("SheetFilter.Search");
            all = (CheckBoxControl)content.FindByName("SheetFilter.AllTick");
            rows = (ContainerControl)content.FindByName("SheetFilter.Values");
            more = content.FindByName("SheetFilter.More");

            SheetCondition? condition = filter.ConditionOn(column);
            values = ValuesOf(editor.page, filter, column);
            ticked = new bool[values.Length];
            for (int i = 0; i < ticked.Length; i++) ticked[i] = condition == null || condition.IsPicked(values[i]);

            test.selected = test.options[(int)(condition?.test ?? SheetTest.None)];
            value.text = condition?.value ?? string.Empty;
            other.text = condition?.other ?? string.Empty;
        }

        // What the column shows in the rows the other columns keep, each once, in sort order.
        private static string[] ValuesOf(SheetPage page, SheetFilter filter, int column)
        {
            SheetRange range = filter.Grown(page) with { top = filter.range.top + 1 };
            int[] order = SheetSort.Order(page, in range, column, false);
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> values = new List<string>(64);
            for (int i = 0; i < order.Length; i++)
            {
                if (!filter.Passes(page, order[i], column)) continue;
                string text = SheetFilter.TextOf(page, order[i], column, out _);
                if (seen.Add(text)) values.Add(text);
            }
            return values.ToArray();
        }

        private void Show(Vector2 point)
        {
            test.onPicked = _ => SyncTest();
            search.onEdited = _ => Engine.Post(List);
            value.onCommit = other.onCommit = _ => Finish();
            search.onCommit = _ => search.Focus();
            value.onCancel = other.onCancel = search.onCancel = Close;
            SyncTest();
            List();

            ContextMenus.Open(new List<ContextMenuEntry>(1) { new ContextMenuContent(content) }, from, point, onClosed: () =>
            {
                if (open == this) open = null;
            });
            open = this;
        }

        #region ---- showing ----
        private SheetTest Test
        {
            get
            {
                for (int i = 0; i < test.options.Count; i++)
                    if (test.options[i] == test.selected) return (SheetTest)i;
                return SheetTest.None;
            }
        }

        // Shows the boxes the test takes.
        private void SyncTest()
        {
            SheetTest picked = Test;
            bool isBetween = picked is SheetTest.Between or SheetTest.NotBetween;
            SetShown(value, picked is not (SheetTest.None or SheetTest.Empty or SheetTest.Filled));
            SetShown(other, isBetween);
        }

        private static void SetShown(Control control, bool isShown)
        {
            if (isShown) control.Show();
            else control.Hide();
        }

        private bool IsSearched(int index) => values[index].Contains(search.text, StringComparison.OrdinalIgnoreCase);

        // Lists the values the search finds.
        private void List()
        {
            if (content.destroyed) return;

            int found = 0;
            bool isAll = true;
            for (int i = 0; i < values.Length; i++)
            {
                if (!IsSearched(i)) continue;
                found++;
                isAll &= ticked[i];
            }

            FilterValueItem[] items = new FilterValueItem[Math.Min(found, mostListed)];
            for (int i = 0, next = 0; next < items.Length; i++)
                if (IsSearched(i)) items[next++] = new FilterValueItem(i, values[i].Length > 0 ? values[i] : "(Empty)", ticked[i]);
            rows.Fill<FilterValueItem>(items);
            all.isChecked = isAll;
            SetShown(more, found > items.Length);
        }
        #endregion

        #region ---- changing ----
        private void Flip(int index)
        {
            ticked[index] = !ticked[index];
            List();
        }

        // Ticks every value the search finds, or unticks them when they all are.
        private void FlipAll()
        {
            bool isAll = all.isChecked;
            for (int i = 0; i < values.Length; i++)
                if (IsSearched(i)) ticked[i] = !isAll;
            List();
        }

        // Filters by what the popup says; with nothing ticked it stays open.
        private void Finish()
        {
            if (open != this) return;

            int count = 0;
            for (int i = 0; i < ticked.Length; i++)
                if (ticked[i]) count++;
            if (count == 0 && ticked.Length > 0) return;

            string[]? shown = null;
            if (count < ticked.Length)
            {
                shown = new string[count];
                for (int i = 0, next = 0; i < ticked.Length; i++)
                    if (ticked[i]) shown[next++] = values[i];
            }

            SheetTest picked = Test;
            bool isBetween = picked is SheetTest.Between or SheetTest.NotBetween;
            bool isAsking = picked is not (SheetTest.None or SheetTest.Empty or SheetTest.Filled);
            Close();
            editor.SetCondition(column, picked == SheetTest.None && shown == null ? null
                : new SheetCondition(picked, isAsking ? value.text.Trim() : "", isBetween ? other.text.Trim() : "", shown));
        }

        private void Close()
        {
            if (open != this) return;
            open = null;
            ContextMenus.Close();
            if (!from.destroyed) UIEngine.SetActiveControl(from);
        }
        #endregion

        #region ---- actions ----
        // Runs on the open popup once the press is through.
        private static void Act(Action<SheetFilterPopup> act)
        {
            SheetFilterPopup? popup = open;
            if (popup == null) return;
            Engine.Post(() =>
            {
                if (open == popup) act(popup);
            });
        }

        private static void Sort(bool isDescending) => Act(popup =>
        {
            popup.Close();
            popup.editor.SortFiltered(popup.column, isDescending);
        });

        [A_XSDActionDependency("SheetFilter.SortUp", "UI", "Sorts the filter's rows by its popup's column, A to Z")]
        private static void SortUp() => Sort(false);

        [A_XSDActionDependency("SheetFilter.SortDown", "UI", "Sorts the filter's rows by its popup's column, Z to A")]
        private static void SortDown() => Sort(true);

        [A_XSDActionDependency("SheetFilter.Flip", "UI", "Ticks or unticks the pressed value in the filter popup")]
        private static void FlipPressed()
        {
            if (ItemList.TryItem(UIEngine.pressTarget, out FilterValueItem item)) Act(popup => popup.Flip(item.index));
        }

        [A_XSDActionDependency("SheetFilter.FlipAll", "UI", "Ticks or unticks every value listed in the filter popup")]
        private static void FlipEvery() => Act(popup => popup.FlipAll());

        [A_XSDActionDependency("SheetFilter.Clear", "UI", "Keeps every row again as far as the filter popup's column goes")]
        private static void ClearColumn() => Act(popup =>
        {
            popup.Close();
            popup.editor.SetCondition(popup.column, null);
        });

        [A_XSDActionDependency("SheetFilter.Apply", "UI", "Filters the rows by what the filter popup says")]
        private static void Apply() => Act(popup => popup.Finish());
        #endregion
    }
}
