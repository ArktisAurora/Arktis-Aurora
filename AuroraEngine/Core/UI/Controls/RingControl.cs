using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;

namespace ArctisAurora.Core.UI.Controls
{
    // Its edge alone, with nothing filled inside it.
    [A_XSDType("Ring", "UI")]
    public sealed class RingControl : PanelControl
    {
        public RingControl()
        {
            role = PaletteRole.None;
            SetPaint(Palettes.clear);
        }
    }
}
