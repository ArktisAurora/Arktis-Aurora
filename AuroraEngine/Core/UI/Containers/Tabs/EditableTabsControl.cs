using ArctisAurora.Core.Registry;

namespace ArctisAurora.Core.UI.Containers.Tabs
{
    // A TabView whose captions rename in place on a double click. What the new name does is the
    // tab's business, not this control's.
    [A_XSDType("EditableTabs", "UI")]
    public class EditableTabsControl : TabViewControl
    {
        protected internal override TabViewControl NewOfSameKind() => new EditableTabsControl();
    }
}
