using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Text;

namespace ArctisAurora.Core.UI.Containers.Tabs
{
    // A TabView whose captions rename in place on a double click. What the new name does is the
    // tab's business, not this control's.
    [A_XSDType("EditableTabs", "UI")]
    public class EditableTabsControl : TabViewControl
    {
        protected override Control BuildCaption(TabItemControl item, TabStripButtonControl tab)
        {
            LabelControl label = new LabelControl { text = item.header, fontSize = captionSize };
            label.PaintOr(tabInkColorHex, PaletteRole.Ink);
            EditableLabelControl caption = new EditableLabelControl { horizontalPosition = 0f };
            caption.AddChild(label);

            tab.RegisterOnTap(e =>
            {
                if (e.tapCount != 2) return false;
                BeginRename(item, caption);
                return true;
            });
            return caption;
        }

        protected override void SetCaption(Control caption, string header)
        {
            if (caption is EditableLabelControl editable) editable.label.text = header;
        }

        protected internal override TabViewControl NewOfSameKind() => new EditableTabsControl();

        private static void BeginRename(TabItemControl item, EditableLabelControl caption)
        {
            if (item.onRename == null) return;
            caption.BeginEdit(name => item.onRename(name));
        }
    }
}
