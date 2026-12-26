using ArctisAurora.Core.Filing;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.Files
{
    // Files dragged in from another program, in place of the row a listed file has. It is in no window.
    public sealed class DroppedFilesControl : Control, ITabSource
    {
        public delegate string OfferFiles(string[] paths, TabViewControl pane, ref SplitViewControl.SplitEdge? edge);

        // what the application does with files on a pane; without open it takes none
        public static OfferFiles? offer;
        public static Action<string[], TabViewControl, SplitViewControl.SplitEdge?>? open;

        public readonly string[] paths;

        // whether what is under them would move them, and whether it was lit before the drop
        internal bool isMoving;
        internal bool isShown = true;

        internal DroppedFilesControl(string[] paths) => this.paths = paths;

        // The files of a kind the application opens.
        internal static string[] Understood(string[] paths)
        {
            int count = 0;
            for (int i = 0; i < paths.Length; i++)
                if (IsUnderstood(paths[i])) count++;
            if (count == paths.Length) return paths;
            if (count == 0) return Array.Empty<string>();

            string[] understood = new string[count];
            for (int i = 0, k = 0; i < paths.Length; i++)
                if (IsUnderstood(paths[i])) understood[k++] = paths[i];
            return understood;
        }

        private static bool IsUnderstood(string path) =>
            (FileTypes.Of(path) != null || SheetCsv.IsCsv(path)) && File.Exists(path);

        public string Offer(TabViewControl pane, ref SplitViewControl.SplitEdge? edge) => offer?.Invoke(paths, pane, ref edge) ?? "";

        public void Drop(TabViewControl pane, SplitViewControl.SplitEdge? edge) => Open(paths, pane, edge);

        internal static void Open(string[] paths, TabViewControl pane, SplitViewControl.SplitEdge? edge) =>
            Engine.Post(() => { if (!pane.destroyed) open?.Invoke(paths, pane, edge); });
    }
}
