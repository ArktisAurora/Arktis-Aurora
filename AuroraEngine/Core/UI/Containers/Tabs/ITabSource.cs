namespace ArctisAurora.Core.UI.Containers.Tabs
{
    // Something dragged that is no tab itself and opens what it holds where it is dropped.
    public interface ITabSource
    {
        // What dropping it on the pane does, in a few words. Clears the edge when the drop would not split there.
        string Offer(TabViewControl pane, ref SplitViewControl.SplitEdge? edge);

        // Opens what it holds in the pane, or beside it at an edge.
        void Drop(TabViewControl pane, SplitViewControl.SplitEdge? edge);
    }
}
