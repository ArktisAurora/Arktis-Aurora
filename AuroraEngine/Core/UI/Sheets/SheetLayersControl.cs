using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.Sheets
{
    // One layer of the shown page.
    public readonly struct LayerItem : IListItem
    {
        public readonly SheetLayer layer;
        public readonly string name;
        public readonly string eye;
        public readonly PaletteRole ground;
        public readonly PaletteRole ink;

        public object Key => layer;

        public LayerItem(SheetLayer layer, bool isEdited)
        {
            this.layer = layer;
            name = layer.name;
            eye = layer.visible ? "bullet-disc" : "bullet-circle";
            ground = isEdited ? PaletteRole.Surface : PaletteRole.Clear;
            ink = isEdited ? PaletteRole.Ink : PaletteRole.MutedInk;
        }
    }

    // The shown page's layers, top first: a visibility toggle and a name per row, the edited one lit; then add and delete.
    [A_XSDType("SheetLayers", "UI")]
    public sealed class SheetLayersControl : StackPanelControl
    {
        private readonly SheetEditorControl editor;
        private readonly ContainerControl rows;

        // what a press on a row's two buttons does
        private readonly Func<PointerEvent, bool> toggle;
        private readonly Func<PointerEvent, bool> edit;

        public SheetLayersControl(SheetEditorControl editor)
        {
            this.editor = editor;
            ControlParts.Build(this);
            rows = (ContainerControl)FindByName("SheetLayers.Rows");
            toggle = e => PressRow(e, editor.ToggleLayer);
            edit = e => PressRow(e, editor.EditLayer);
            ((Control)FindByName("SheetLayers.Add")).RegisterOnPress(e => PressAction(e, editor.AddLayer));
            ((Control)FindByName("SheetLayers.Delete")).RegisterOnPress(e => PressAction(e, editor.DeleteLayer));
            Sync();
        }

        // Shows the page's layers as they are now.
        public void Sync()
        {
            List<SheetLayer> layers = editor.page.layers;
            LayerItem[] items = new LayerItem[layers.Count];
            for (int i = 0; i < items.Length; i++)
            {
                SheetLayer layer = layers[items.Length - 1 - i];
                items[i] = new LayerItem(layer, ReferenceEquals(layer, editor.editLayer));
            }
            rows.Fill<LayerItem>(items);

            for (int i = 0; i < items.Length; i++)
            {
                Control row = (Control)rows.children[i];
                ((Control)row.FindByName("SheetLayers.Eye")).RegisterOnPress(toggle);
                ((Control)row.FindByName("SheetLayers.Name")).RegisterOnPress(edit);
            }
        }

        private bool PressRow(PointerEvent e, Action<SheetLayer> act)
        {
            if (e.button != PointerEvent.leftButton || !ItemList.TryItem(e.target, out LayerItem item)) return false;

            act(item.layer);
            Engine.Post(() => { if (!destroyed) Sync(); });
            return true;
        }

        private bool PressAction(PointerEvent e, Action act)
        {
            if (e.button != PointerEvent.leftButton) return false;

            Engine.Post(() =>
            {
                if (destroyed) return;
                act();
                Sync();
            });
            return true;
        }
    }
}
