using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Sheets
{
    // One page's tab.
    public readonly struct PageItem : IListItem
    {
        public readonly SheetPage page;
        public readonly int index;
        public readonly string name;
        public readonly PaletteRole ground;
        public readonly PaletteRole ink;

        public object Key => page;

        public PageItem(SheetPage page, int index, bool isShown)
        {
            this.page = page;
            this.index = index;
            name = page.name;
            ground = isShown ? PaletteRole.Surface : PaletteRole.Chrome;
            ink = isShown ? PaletteRole.Ink : PaletteRole.MutedInk;
        }
    }

    // The page tabs under a sheet: one per page, the shown one lit, a button adding a page, and the layer panel's button.
    [A_XSDType("SheetPageStrip", "UI")]
    public sealed class SheetPageStripControl : StackPanelControl
    {
        [A_XSDElementProperty("MenuInset", "UI", "How far the layer panel sits inside its menu's edge, in pixels.")]
        public float menuInset;

        private SheetEditorControl editor = null!;
        private ContainerControl tabs = null!;

        // what a press and a double click on a tab do
        private readonly Func<PointerEvent, bool> show;
        private readonly Func<PointerEvent, bool> rename;

        // the page last pressed, and the work a press posts
        private SheetPage? pressed;
        private readonly Action showPressed;
        private readonly Action addPage;

        static SheetPageStripControl() => ContextMenus.Register("sheet-page", new ContextMenu
        {
            entries =
            {
                new ContextMenuButton("Rename", () => StripOf(ContextMenus.target)?.BeginRename(ContextMenus.target)),
                new ContextMenuButton("Delete", () =>
                {
                    if (ItemList.TryItem(ContextMenus.target, out PageItem item)) StripOf(ContextMenus.target)?.editor.DeletePage(item.index);
                }),
                new ContextMenuButton("Export as CSV", () =>
                {
                    if (ItemList.TryItem(ContextMenus.target, out PageItem item)) StripOf(ContextMenus.target)?.editor.ExportPage(item.index);
                })
            }
        });

        public SheetPageStripControl()
        {
            show = ShowPage;
            rename = e => e.tapCount == 2 && BeginRename(e.target);
            showPressed = () => { if (!destroyed) editor.ShowPage(editor.document.pages.IndexOf(pressed!)); };
            addPage = () => { if (!destroyed) editor.AddPage(); };
        }

        // Wires the parts to the editor whose pages they show.
        internal void Attach(SheetEditorControl owner)
        {
            editor = owner;
            tabs = (ContainerControl)FindByName("SheetPageStrip.Tabs");
            ((Control)FindByName("SheetPageStrip.Add")).RegisterOnPress(e =>
            {
                if (e.button != PointerEvent.leftButton) return false;
                Engine.Post(addPage);
                return true;
            });

            Control layers = (Control)FindByName("SheetPageStrip.Layers");
            layers.RegisterOnPress(e =>
            {
                if (e.button != PointerEvent.leftButton) return false;
                OpenLayers(layers);
                return true;
            });
        }

        // The layer panel, opened upward from the button so it stays over the sheet.
        private void OpenLayers(Control button)
        {
            SheetLayersControl panel = new SheetLayersControl(editor);
            float height = panel.Measure(new Vector2(panel.preferredWidth, float.MaxValue)).Y + menuInset * 2f;
            float width = panel.preferredWidth + menuInset * 2f;
            ContextMenus.Open(new List<ContextMenuEntry> { new ContextMenuContent(panel) }, button,
                new Vector2(button.arrangedRect.Right - width, button.arrangedRect.y - height));
        }

        // Shows the document's pages as they are now.
        public void Sync()
        {
            List<SheetPage> pages = editor.document.pages;
            PageItem[] items = new PageItem[pages.Count];
            for (int i = 0; i < items.Length; i++)
                items[i] = new PageItem(pages[i], i, i == editor.pageIndex);
            tabs.Fill<PageItem>(items);

            for (int i = 0; i < items.Length; i++)
            {
                Control tab = (Control)tabs.children[i];
                tab.RegisterOnPress(show);
                tab.RegisterOnTap(rename);
            }
        }

        private bool ShowPage(PointerEvent e)
        {
            if (e.button != PointerEvent.leftButton || !ItemList.TryItem(e.target, out PageItem item)) return false;

            pressed = item.page;
            Engine.Post(showPressed);
            return true;
        }

        private bool BeginRename(Control? on)
        {
            if (!ItemList.TryItem(on, out PageItem item)) return false;

            Control tab = (Control)tabs.children[item.index];
            ((EditableLabelControl)tab.FindByName("SheetPageStrip.Caption")).BeginEdit(name => editor.RenamePage(item.index, name));
            return true;
        }

        private static SheetPageStripControl? StripOf(Control? control)
        {
            for (; control != null; control = control.parent as Control)
                if (control is SheetPageStripControl strip) return strip;
            return null;
        }
    }
}
