using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;

namespace Carbon.Editor
{
    // One capture session folder in the list.
    public readonly struct SessionItem : IListItem
    {
        public readonly string directory;
        public readonly string name;
        public readonly string threads;
        public readonly bool isLoaded;

        public object Key => directory;

        public SessionItem(CaptureSessionInfo session, bool isLoaded)
        {
            directory = session.directory;
            name = session.name;
            threads = string.Join(", ", session.threads);
            this.isLoaded = isLoaded;
        }
    }

    // Capture session folders under the configured root, newest first. Loading one reads every
    // thread file in it; the folders themselves are listed without parsing anything.
    public static class Sessions
    {
        private static readonly LogChannel Log = LogChannel.For("Carbon");

        private static ContainerControl rows = null!;
        private static string loaded = string.Empty;

        public static void Attach(ContainerControl rows)
        {
            Sessions.rows = rows;
            List();
        }

        // Re-reads the capture root and shows what is in it.
        public static void List()
        {
            string root = SettingsRegistry.Get<CarbonSettings>().captureRoot.Resolved;
            List<CaptureSessionInfo> sessions = FrameCaptureReader.Enumerate(root);
            if (sessions.Count == 0) Log.Info($"no capture sessions under {root}");

            SessionItem[] items = new SessionItem[sessions.Count];
            for (int i = 0; i < items.Length; i++)
                items[i] = new SessionItem(sessions[i], string.Equals(sessions[i].directory, loaded, StringComparison.OrdinalIgnoreCase));
            rows.Fill<SessionItem>(items);
        }

        // Reads every thread file in one session folder and shows it as the loaded capture.
        public static void Load(string directory)
        {
            CaptureSession session = FrameCaptureReader.LoadSession(directory);
            if (session.threads.Count == 0)
            {
                Log.Warn($"no frame files in {directory}");
                return;
            }

            loaded = session.directory;
            foreach (CapturedThread thread in session.threads)
                Log.Info($"{session.name}/{thread.thread} — {thread.frames.Count} frames, {thread.spans.Count} spans, " +
                         $"{thread.counters.Count} counters, {thread.dropped} dropped{(thread.truncated ? ", truncated" : "")}");

            List();
            Comparison.Load(session);
        }
    }
}
