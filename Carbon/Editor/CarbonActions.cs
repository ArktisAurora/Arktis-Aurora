using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI;
using ArctisAurora.EngineWork;
using Carbon.Editor.CustomControls;

namespace Carbon.Editor
{
    public static class CarbonActions
    {
        // control names in UI.ui.axml
        private const string captureSideName = "CaptureSide";
        private const string captureViewName = "CaptureView";
        private const string testSideName = "TestSide";
        private const string testViewName = "TestView";

        [A_XSDActionDependency("Carbon.LoadCapture", "UI", "Picks a capture folder and reads every thread file in it")]
        public static void LoadCapture()
        {
            FolderPicker.Pick(Engine.primary, SettingsRegistry.Get<CarbonSettings>().captureRoot.Resolved, picked =>
            {
                if (picked != null) Sessions.Load(picked);
            });
        }

        [A_XSDActionDependency("Carbon.LoadSession", "UI", "Reads every thread file of the capture session that was clicked")]
        public static void LoadSession()
        {
            if (ItemList.TryItem(UIEngine.pressTarget, out SessionItem session)) Engine.Post(() => Sessions.Load(session.directory));
        }

        [A_XSDActionDependency("Carbon.LoadTestRun", "UI", "Shows the results of the test run that was clicked")]
        public static void LoadTestRun()
        {
            if (ItemList.TryItem(UIEngine.pressTarget, out TestRunItem run)) Engine.Post(() => TestRuns.Load(run.directory));
        }

        [A_XSDActionDependency("Carbon.OpenTestCapture", "UI", "Loads the capture of the failed test that was clicked and shows it")]
        public static void OpenTestCapture()
        {
            if (!ItemList.TryItem(UIEngine.pressTarget, out TestLineItem line)) return;

            Engine.Post(() =>
            {
                Switch(true);
                Sessions.Load(line.capture);
            });
        }

        [A_XSDActionDependency("Carbon.PinBaseline", "UI", "Compares every capture loaded after this against the one loaded now")]
        public static void PinBaseline()
        {
            Comparison.Pin();
        }

        [A_XSDActionDependency("Carbon.ClearBaseline", "UI", "Stops comparing against the pinned baseline")]
        public static void ClearBaseline()
        {
            Comparison.Clear();
        }

        [A_XSDActionDependency("Carbon.SlideLeft", "UI", "Moves the lower frame strip one frame left")]
        public static void SlideLeft()
        {
            Comparison.Slide(-1);
        }

        [A_XSDActionDependency("Carbon.SlideRight", "UI", "Moves the lower frame strip one frame right")]
        public static void SlideRight()
        {
            Comparison.Slide(1);
        }

        [A_XSDActionDependency("Carbon.SwapStrips", "UI", "Swaps which capture sits in the upper and the lower frame strip")]
        public static void SwapStrips()
        {
            Comparison.Swap();
        }

        [A_XSDActionDependency("Carbon.ShowCaptures", "UI", "Shows the capture list and charts in place of the test runs")]
        public static void ShowCaptures()
        {
            Switch(true);
        }

        [A_XSDActionDependency("Carbon.ShowTests", "UI", "Shows the test runs in place of the capture list and charts")]
        public static void ShowTests()
        {
            Switch(false);
        }

        // Shows one view's two halves and hides the other's.
        internal static void Switch(bool captures)
        {
            WindowRoot root = Engine.primary.ui.uiRoot;
            Control captureSide = root.FindByName(captureSideName), captureView = root.FindByName(captureViewName);
            Control testSide = root.FindByName(testSideName), testView = root.FindByName(testViewName);

            if (captures)
            {
                testSide.Hide();
                testView.Hide();
                captureSide.Show();
                captureView.Show();
            }
            else
            {
                captureSide.Hide();
                captureView.Hide();
                testSide.Show();
                testView.Show();
            }
        }
    }
}
