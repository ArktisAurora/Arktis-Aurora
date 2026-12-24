using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Document;

namespace ArctisAurora.Core.UI.Containers.Tabs
{
    // One page of a TabView: a caption for the strip and the single control it shows.
    [A_XSDType("TabItem", "UI")]
    public class TabItemControl : PanelControl
    {
        [A_XSDElementProperty("Header", "UI", "Caption shown on the tab strip.")]
        public string header = "Tab";

        [A_XSDElementProperty("Closable", "UI", "On by default. Off, the tab has no close button and its menu's Close does nothing.")]
        public bool closable
        {
            get => field;
            set
            {
                if (field == value) return;
                field = value;
                (parent as TabViewControl)?.ShowTabs();
            }
        } = true;

        // What a committed caption edit does. Null on a tab nobody can rename.
        public Action<string>? onRename;

        // Whether it shows a note marked as a list.
        internal bool isList
        {
            get
            {
                for (int i = 0; i < children.Count; i++)
                    if (children[i] is DocumentEditorControl { IsList: true }) return true;
                return false;
            }
        }

        public TabItemControl()
        {
            alpha = 0f;
        }

        // A page parsed from XML gets its editor after its view took it, so the view looks at it again.
        public override void AddChild(ECS.EngineEntity.Entity entity)
        {
            base.AddChild(entity);
            (parent as TabViewControl)?.SyncBare();
        }
    }
}
