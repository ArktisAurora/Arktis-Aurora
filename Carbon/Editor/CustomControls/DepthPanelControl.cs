using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;

namespace Carbon.Editor.CustomControls
{
    // A panel painted by how deep it is nested, from a list of colours taken in turn.
    [A_XSDType("DepthPanel", "UI")]
    public sealed class DepthPanelControl : PanelControl
    {
        // every list written so far, read once
        private static readonly Dictionary<string, string[]> lists = new Dictionary<string, string[]>();

        private string[] colors = Array.Empty<string>();

        [A_XSDElementProperty("ColorsHex", "UI", "Comma separated colours, one per level of nesting, taken in turn.")]
        public string colorsHex
        {
            get => field;
            set
            {
                field = value;
                if (!lists.TryGetValue(value, out string[]? list))
                {
                    list = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    lists[value] = list;
                }
                colors = list;
                PaintDepth();
            }
        } = string.Empty;

        [A_XSDElementProperty("Depth", "UI", "How many levels deep it is.")]
        public int depth
        {
            get => field;
            set
            {
                field = value;
                PaintDepth();
            }
        }

        private void PaintDepth()
        {
            if (colors.Length > 0) colorHex = colors[depth % colors.Length];
        }
    }
}
