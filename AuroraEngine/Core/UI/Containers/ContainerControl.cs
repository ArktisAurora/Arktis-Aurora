using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;

namespace ArctisAurora.Core.UI.Containers
{
    // The base every control that holds more than one child derives from. A plain Control takes one;
    // this takes any number and leaves the arranging to whoever derives from it.
    [A_XSDType("Container", "UI")]
    public class ContainerControl : Control
    {
        public ContainerControl()
        {
            horizontalAlignment = HorizontalAlignment.Stretch;
            verticalAlignment = VerticalAlignment.Stretch;
            role = PaletteRole.Clear;
        }

        public override void AddChild(Entity entity)
        {
            if (entity is not Control control)
                throw new Exception("Child entity must be a Control");

            WarnIfDestroyed(entity);
            children.Add(entity);
            control.parent = this;
            MarkTreeOrderDirty();
            InvalidateLayout();
        }

        #region ---- items ----
        // what its <Template>s say its items look like, and the items shown
        internal ItemList? items;

        // Items built after this are scaled too.
        internal override void ScaleBy(float factor)
        {
            base.ScaleBy(factor);
            if (items != null) items.scale *= factor;
        }

        // Takes the <Template>s for its items.
        internal void SetTemplates(ItemTemplate[] templates) => items = new ItemList { templates = templates };

        // Shows one built <Template> per item, in order, after the children written in its XML.
        public void Fill<T>(ReadOnlySpan<T> shown) where T : struct, IListItem
        {
            if (items == null) throw new Exception($"'{name}' has no <Template> to show a {typeof(T).Name} with.");
            if (items is not ItemList<T> list)
            {
                if (items.GetType() != typeof(ItemList)) throw new Exception($"'{name}' shows another kind of item than {typeof(T).Name}.");
                items = list = new ItemList<T>(this, items);
            }
            list.Fill(shown);
        }
        #endregion
    }
}
