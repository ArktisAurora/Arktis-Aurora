using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;

namespace Carbon.Editor
{
    // One test run folder in the list.
    public readonly struct TestRunItem : IListItem
    {
        public readonly string directory;
        public readonly string name;
        public readonly string counts;
        public readonly bool isLoaded;
        public readonly bool hasFailed;

        public bool isLoadedAndFailed => isLoaded && hasFailed;

        public object Key => directory;

        public TestRunItem(TestRunInfo run, bool isLoaded)
        {
            directory = run.directory;
            name = $"{run.name}  {run.host} {run.build}";
            counts = $"{run.passed} passed, {run.failed} failed";
            if (run.skipped > 0) counts += $", {run.skipped} skipped";
            if (run.newCount > 0) counts += $", {run.newCount} new";
            this.isLoaded = isLoaded;
            hasFailed = run.failed > 0;
        }
    }

    // One line of a test run's results.
    public readonly struct TestLineItem : IListItem
    {
        private enum Kind
        {
            Heading,
            Passed,
            Skipped,
            Failed,
            Detail,
            Capture,
            Shot
        }

        private readonly Kind kind;

        public readonly string text;
        public readonly string capture;

        // a shot's pictures, each a caption and a file
        public readonly string goldenCaption;
        public readonly string golden;
        public readonly string actualCaption;
        public readonly string actual;
        public readonly string diffCaption;
        public readonly string diff;

        public bool isHeading => kind == Kind.Heading;
        public bool isPassed => kind == Kind.Passed;
        public bool isSkipped => kind == Kind.Skipped;
        public bool isFailed => kind == Kind.Failed;
        public bool isCapture => kind == Kind.Capture;
        public bool isShot => kind == Kind.Shot;

        public object Key { get; }

        private TestLineItem(string run, int line, Kind kind, string text, string capture = "")
        {
            Key = $"{run}#{line}";
            this.kind = kind;
            this.text = text;
            this.capture = capture;
            goldenCaption = golden = actualCaption = actual = diffCaption = diff = string.Empty;
        }

        private TestLineItem(string run, int line, TestShot shot) : this(run, line, Kind.Shot, string.Empty)
        {
            golden = Picture($"{shot.name} — golden", shot.result == "New" ? null : shot.golden, out goldenCaption);
            actual = Picture("actual", shot.actual, out actualCaption);
            if (shot.diff != null) diff = Picture("diff", shot.diff, out diffCaption);
        }

        public static TestLineItem Heading(string run, int line, TestRunInfo info) => new TestLineItem(run, line, Kind.Heading,
            $"{info.name} — {info.host} {info.build} — {info.passed} passed, {info.failed} failed, {info.skipped} skipped, {info.newCount} new");

        public static TestLineItem Test(string run, int line, TestResult test)
        {
            Kind kind = test.result == "Pass" ? Kind.Passed : test.result == "Skipped" || test.result == "New" ? Kind.Skipped : Kind.Failed;
            string mark = test.result == "Pass" ? "PASS" : test.result == "Skipped" ? "SKIP" : test.result == "New" ? "NEW" : "FAIL";
            string label = test.suite.Length == 0 ? test.name : $"{test.suite}/{test.name}";
            return new TestLineItem(run, line, kind, $"{mark}  {label}  ({test.ticks} ticks)");
        }

        public static TestLineItem Detail(string run, int line, string text) => new TestLineItem(run, line, Kind.Detail, text);

        public static TestLineItem Capture(string run, int line, string directory) => new TestLineItem(run, line, Kind.Capture, string.Empty, directory);

        public static TestLineItem Shot(string run, int line, TestShot shot) => new TestLineItem(run, line, shot);

        // A picture's file, or nothing and a caption that says why.
        private static string Picture(string name, string? path, out string caption)
        {
            bool isThere = path != null && File.Exists(path);
            caption = isThere ? name : path == null ? $"{name}: none" : $"{name}: missing {Path.GetFileName(path)}";
            return isThere ? path! : string.Empty;
        }
    }

    // Test run folders under the configured root, newest first, and the results of the one loaded.
    public static class TestRuns
    {
        private static readonly LogChannel Log = LogChannel.For("Carbon");

        private static ContainerControl rows = null!;
        private static ContainerControl lines = null!;
        private static string loaded = string.Empty;

        public static void Attach(ContainerControl rows, ContainerControl lines)
        {
            TestRuns.rows = rows;
            TestRuns.lines = lines;
            List();
        }

        // Re-reads the test root and shows what is in it.
        public static void List()
        {
            string root = SettingsRegistry.Get<CarbonSettings>().testRoot.Resolved;
            List<TestRunInfo> runs = TestResultsReader.Enumerate(root);
            if (runs.Count == 0) Log.Info($"no test runs under {root}");

            TestRunItem[] items = new TestRunItem[runs.Count];
            for (int i = 0; i < items.Length; i++)
                items[i] = new TestRunItem(runs[i], string.Equals(runs[i].directory, loaded, StringComparison.OrdinalIgnoreCase));
            rows.Fill<TestRunItem>(items);
        }

        // Reads one run folder and shows it as the loaded run.
        public static void Load(string directory)
        {
            TestRun? run = TestResultsReader.Load(directory);
            if (run == null)
            {
                Log.Warn($"no readable {TestResultsReader.fileName} in {directory}");
                return;
            }

            loaded = run.info.directory;
            List();
            Show(run);
        }

        // A line per test, and under one that did not pass, what went wrong.
        private static void Show(TestRun run)
        {
            TestLineItem[] items = new TestLineItem[LineCount(run)];
            string directory = run.info.directory;
            items[0] = TestLineItem.Heading(directory, 0, run.info);
            int at = 1;

            foreach (TestResult test in run.tests)
            {
                items[at] = TestLineItem.Test(directory, at, test);
                at++;

                if (HasReason(test))
                {
                    items[at] = TestLineItem.Detail(directory, at, test.reason);
                    at++;
                }

                foreach (TestFailure failure in test.failures)
                {
                    string where = failure.file.Length == 0 ? string.Empty : $"  {failure.file}:{failure.line}";
                    items[at] = TestLineItem.Detail(directory, at, failure.message + where);
                    at++;
                }

                if (HasCapture(test))
                {
                    items[at] = TestLineItem.Capture(directory, at, test.capture!);
                    at++;
                }

                foreach (TestShot shot in test.shots)
                {
                    if (!IsShown(shot)) continue;

                    items[at] = TestLineItem.Shot(directory, at, shot);
                    at++;
                }
            }
            lines.Fill<TestLineItem>(items);
        }

        private static int LineCount(TestRun run)
        {
            int count = 1;
            foreach (TestResult test in run.tests)
            {
                count += 1 + test.failures.Count;
                if (HasReason(test)) count++;
                if (HasCapture(test)) count++;
                foreach (TestShot shot in test.shots)
                    if (IsShown(shot)) count++;
            }
            return count;
        }

        private static bool HasReason(TestResult test) => test.result == "Skipped" && test.reason.Length > 0;

        private static bool HasCapture(TestResult test) => test.result == "Fail" && test.capture != null;

        private static bool IsShown(TestShot shot) => shot.result == "Fail" || shot.result == "New";
    }
}
