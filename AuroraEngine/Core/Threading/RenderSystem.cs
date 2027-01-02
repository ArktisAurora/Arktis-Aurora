using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Registry;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;

namespace ArctisAurora.Core.Threading
{
    // Draws. Not paced — present and vsync already throttle it, and sleeping on top of that would
    // just drop frames, so TargetPeriodMs stays zero.
    [A_XSDType("Render", "Systems")]
    public sealed class RenderSystem : ThreadedSystem
    {
        // main's epoch last drawn
        private int _drawn;

        // main's epoch that carries the last window resize, main thread only
        internal int resizeEpoch;

        // Whether the last window resize has been drawn.
        internal bool HasDrawnResize => Volatile.Read(ref _drawn) >= resizeEpoch;

        // Startup gate only: park until main has completed one tick, so the first Draw() never runs
        // against a frame that has never been ticked. Main's epoch is published with release
        // semantics, so seeing it move guarantees everything that tick wrote is visible here.
        protected override void OnStart()
        {
            while (Running && Engine.mainSystem.Epoch == 0)
                Thread.Sleep(10);
        }

        // Every Vulkan object a window owns is created and destroyed here, because this is the thread
        // that uses them. Main only ever makes and unmakes the OS window and flags this side.
        protected override void Tick()
        {
            int epoch;
            while ((epoch = Engine.mainSystem.Epoch) == _drawn && Running)
            {
                WorkScheduler.WaitForFrame();
                Profiling.Frame.Settle();
            }
            bool presented = true;

            Profiling.Zone.Start("RenderTick");

            foreach (RenderWindow window in Engine.windows.Values)
            {
                if (window.closeRequested)
                {
                    if (window.gpuDestroyed) continue;

                    // closed before it was ever built — there is nothing to free, but main still
                    // needs the go-ahead to destroy the OS window
                    if (window.gpuReady)
                    {
                        Renderer.vk.DeviceWaitIdle(Renderer.logicalDevice);
                        window.DestroyGpuResources();
                    }
                    window.gpuDestroyed = true;
                    continue;
                }

                if (!window.gpuReady)
                {
                    window.CreateGpuResources();
                    window.gpuReady = true;
                    presented = false;
                    continue;
                }

                ulong before = window.frameCounter;
                Profiling.Zone.Start("Draw");
                Engine.renderer.Draw(window);
                Profiling.Zone.End("Draw");
                if (window.frameCounter == before && window.os.windowSize.Width != 0 && window.os.windowSize.Height != 0)
                    presented = false;
            }

            if (presented) Volatile.Write(ref _drawn, epoch);
            Profiling.Zone.End("RenderTick");
        }
    }
}
