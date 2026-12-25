namespace ArctisAurora.Core.UI.Graph
{
    // One of the chips over a graph, the line between them, or a row of its legend.
    public readonly struct GraphFilterItem : IListItem
    {
        public readonly GraphHidden which;
        public readonly string name;
        public readonly string held;
        public readonly PaletteRole kind;
        public readonly bool isOn;

        public object Key => which;
        public bool IsLine => which == GraphHidden.None;
        public PaletteRole Ground => isOn ? PaletteRole.SubField : PaletteRole.Clear;
        public PaletteRole Dot => isOn ? kind : PaletteRole.DrainedLine;
        public PaletteRole Ink => isOn ? PaletteRole.Ink : PaletteRole.MutedInk;

        public GraphFilterItem(GraphHidden which, string name, int held, PaletteRole kind, bool isOn)
        {
            this.which = which;
            this.name = name;
            this.held = held.ToString();
            this.kind = kind;
            this.isOn = isOn;
        }
    }

    // The document picked on a graph.
    public readonly struct GraphPickItem : IListItem
    {
        public readonly string key;
        public readonly string name;
        public readonly string meta;
        public readonly PaletteRole kind;
        public readonly bool isMissing;

        public object Key => key;

        public GraphPickItem(string key, string name, string meta, PaletteRole kind, bool isMissing)
        {
            this.key = key;
            this.name = name;
            this.meta = meta;
            this.kind = kind;
            this.isMissing = isMissing;
        }
    }

    // A document linked with the picked one, the heading over a group of them, or what an empty group says.
    public readonly struct GraphLinkItem : IListItem
    {
        public readonly int node;
        public readonly string name;
        public readonly string word;
        public readonly PaletteRole kind;
        public readonly bool isHeading;
        public readonly bool isNone;

        // its place in the list
        public object Key { get; }

        public GraphLinkItem(int place, string text, bool isHeading)
        {
            Key = place;
            node = -1;
            name = text;
            word = string.Empty;
            this.isHeading = isHeading;
            isNone = !isHeading;
        }

        public GraphLinkItem(int place, int node, string name, string word, PaletteRole kind)
        {
            Key = place;
            this.node = node;
            this.name = name;
            this.word = word;
            this.kind = kind;
        }
    }
}
