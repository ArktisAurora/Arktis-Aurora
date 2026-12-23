using ArctisAurora.Core.Rendering.Modules;
using ArctisAurora.EngineWork.Rendering.Modules;
using Silk.NET.Core;
using Silk.NET.GLFW;
using System.Diagnostics;
using System.Numerics;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using Image = Silk.NET.Vulkan.Image;
using Semaphore = Silk.NET.Vulkan.Semaphore;

namespace ArctisAurora.EngineWork.Rendering
{
    // One OS window and everything sized to it: its swapchain, its frame sync, its rendering modules
    // and its compositor. Renderer keeps only what the device owns; the UI tree lives on the module.
    public unsafe class RenderWindow
    {
        // os window
        internal AGlfwWindow os;

        // swapchain
        internal SwapchainKHR swapchain;
        internal KhrSwapchain swapchainKHR = null!;
        internal Extent2D swapchainExtent;
        internal SurfaceFormatKHR surfaceFormat;
        internal SurfaceFormatKHR[]? surfaceFormats;
        internal PresentModeKHR[]? presentModes;
        internal volatile bool rebuildRequested;
        internal Image[] swapchainImages = null!;
        internal ImageView[] swapchainImageViews = null!;
        internal uint imageCount;

        // frame sync
        internal Semaphore[] imageAvailableSemaphores = null!;
        internal Semaphore[] renderFinishedSemaphores = null!;
        internal Semaphore[] modulesFinishedSemaphores = null!;
        internal Semaphore timelineSemaphore;
        internal CommandBuffer[] acquireCommandBuffers = null!;
        internal ulong frameCounter;
        internal int currentFrame;

        // test readback — main asks, the render thread fills
        internal volatile bool readbackRequested;
        internal int readbackEpoch;
        internal volatile byte[]? readbackPixels;
        internal uint readbackWidth;
        internal uint readbackHeight;
        internal Format readbackFormat;

        // rendering
        internal RenderingModule[] modules;
        internal CompositorModule compositor = null!;

        // the module holding this window's UI tree
        public UIEngineModule ui;

        // UI document this window's tree was built from. Null on a window that holds no session —
        // menus, the drag preview — which is what tells a session capture what to record.
        public string uiDocument;

        // A preview of a control being dragged: it holds no tree of its own, draws a second view of
        // a control that lives in another window, and is skipped by everything that walks trees.
        public bool isGhost;

        // kept above every other window
        public bool pinned;

        // the session partition this window is recorded in; null for SessionLayout.scope
        public string? sessionScope;

        // stays open when its last tab leaves, as the primary does
        public bool anchor;

        // host-owned close of this window, in place of the default one
        public Action<RenderWindow>? onClose;

        // folders the window's browser lists, recorded with its session
        public List<string> roots = new List<string>();

        // hidden by the host and skipped by Draw until shown again
        public volatile bool hidden;

        // when the OS last gave it focus, a Stopwatch timestamp; 0 for never
        public long lastFocus;

        // lifecycle handshake — main creates and destroys the OS window, the render thread owns every
        // Vulkan object, so each side flags the other rather than reaching across
        internal volatile bool gpuReady;
        public volatile bool closeRequested;
        internal volatile bool gpuDestroyed;

        // input — the pointer is one device, but its position is reported per window, and a drag that
        // leaves a window keeps reporting to the window that owns it
        public bool isInWindow;
        public Vector2 mousePos;
        public Vector2 scrollDelta;
        internal Vector2 scrollDeltaWrite;

        public RenderWindow(uint width, uint height)
        {
            os = new AGlfwWindow(width, height, this);
            ui = new UIEngineModule();
            modules = new RenderingModule[]
            {
                ui,
            };

            // A module knows its window from birth. BindWindow only runs when the render thread
            // builds the GPU side, and a tree can be assigned to a window before that happens.
            for (int i = 0; i < modules.Length; i++)
                modules[i].window = this;
        }

        // Brings the window forward. Restored first when iconified — focusing a minimized window
        // leaves it minimized, so a host raising one has no way to see it.
        public void Focus()
        {
            if (AGlfwWindow._glfw.GetWindowAttrib(os.handle, WindowAttributeGetter.Iconified))
                AGlfwWindow._glfw.RestoreWindow(os.handle);

            os.Focus();
        }

        // Everything this window needs from the device, in one call. The primary window cannot use it
        // — its GPU setup is interleaved with asset loading across five Bootstrap.bootstrap.axml steps — but a
        // secondary window is created after all of that already exists.
        internal void CreateGpuResources()
        {
            os.CreateSurface();

            uint presentFamily = (uint)Renderer.queueAllocator.presentFamilyIndex;
            os.driverSurface.GetPhysicalDeviceSurfaceSupport(Renderer.gpu, presentFamily, os.surface, out Bool32 supported);
            if (!supported)
                throw new Exception($"Queue family {presentFamily} cannot present to this window's surface");

            Renderer.renderer.CreateSwapchain(this);

            for (int i = 0; i < modules.Length; i++)
            {
                modules[i].BindWindow(this);
                modules[i].CreateDescriptorSetLayout();
                modules[i].PrepareObjects();
                modules[i].CreateOutputImages();
                modules[i].CreatePipeline();
            }

            compositor = new CompositorModule();
            compositor.BindWindow(this);
            compositor.Init(modules, swapchainImageViews);

            Renderer.CreateSyncObjects(this);
        }

        // The inverse. Render thread only, and only after DeviceWaitIdle — everything here is either
        // in flight or referenced by something in flight.
        internal void DestroyGpuResources()
        {
            compositor.DestroyGpuResources();
            for (int i = 0; i < modules.Length; i++)
                modules[i].DestroyGpuResources();

            Renderer.DestroySyncObjects(this);

            for (int i = 0; i < swapchainImageViews.Length; i++)
                Renderer.vk.DestroyImageView(Renderer.logicalDevice, swapchainImageViews[i], null);
            swapchainKHR.DestroySwapchain(Renderer.logicalDevice, swapchain, null);

            os.driverSurface.DestroySurface(Renderer.instance, os.surface, null);
        }

        internal void MouseCrossedBorder(WindowHandle* handle, bool entered) => isInWindow = entered;

        internal void FocusChanged(WindowHandle* handle, bool focused)
        {
            if (focused) lastFocus = Stopwatch.GetTimestamp();
        }
    }
}
