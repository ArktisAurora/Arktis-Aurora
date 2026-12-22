using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Text;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers.Tabs
{
    // A row of small tool buttons an editor shows on its pane's tab row while its tab is active.
    // Buttons act on press and leave the active control where it was.
    [A_XSDType("TabTools", "UI")]
    public class TabToolsControl : StackPanelControl
    {
        public override bool takesActiveControl => false;

        public TabToolsControl() => ControlParts.Build(this);

        public IconControl Icon(string icon, Action<TabToolButton> press)
        {
            IconTool tool = new IconTool { pressed = press };
            tool.ink.iconName = icon;
            AddChild(tool);
            return tool.ink;
        }

        // A caption, with a chevron when it drops a menu.
        public LabelControl Text(string text, Action<TabToolButton> press, bool drops = false)
        {
            TextTool tool = new TextTool { pressed = press };
            tool.caption.text = text;
            if (!drops) tool.arrow.Hide();
            AddChild(tool);
            return tool.caption;
        }

        public void Separator() => AddChild(new ToolLine());

        // Lights a glyph the way the format bar does; a call that changes nothing writes nothing.
        public static void Light(IconControl ink, bool on, ref bool? shown)
        {
            if (shown == on) return;

            shown = on;
            ink.PaintOr(null, on ? PaletteRole.Accent : PaletteRole.MutedInk);
        }

        public static void Drop(Control owner, List<ContextMenuEntry> entries)
        {
            if (ContextMenus.ClosedOn(owner)) return;
            ContextMenus.Open(entries, owner, new Vector2(owner.arrangedRect.x, owner.arrangedRect.Bottom));
        }

        // Acts on press, not release: with the active control left alone, no release arrives.
        [A_XSDType("ToolButton", "UI")]
        public class TabToolButton : ButtonControl
        {
            public Action<TabToolButton>? pressed;

            public override bool takesActiveControl => false;

            public override bool OnPointerPress(PointerEvent e)
            {
                base.OnPointerPress(e);
                if (e.button == PointerEvent.leftButton) pressed?.Invoke(this);
                return true;
            }
        }

        // A tool shown as a glyph.
        [A_XSDType("IconTool", "UI")]
        public sealed class IconTool : TabToolButton
        {
            internal readonly IconControl ink;

            public IconTool()
            {
                ControlParts.Build(this);
                ink = (IconControl)FindByName("IconTool.Ink");
            }
        }

        // A tool shown as its caption, with an arrow for one that drops a menu.
        [A_XSDType("TextTool", "UI")]
        public sealed class TextTool : TabToolButton
        {
            internal readonly LabelControl caption;
            internal readonly Control arrow;

            public TextTool()
            {
                ControlParts.Build(this);
                caption = (LabelControl)FindByName("TextTool.Caption");
                arrow = FindByName("TextTool.Arrow");
            }
        }

        // The line between two groups of tools.
        [A_XSDType("ToolLine", "UI")]
        public sealed class ToolLine : PanelControl
        {
            public ToolLine() => ControlParts.Build(this);
        }
    }
}
