using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Registry.Assets;
using ArctisAurora.Core.Rendering.Helpers;
using ArctisAurora.Core.Rendering.Modules;
using ArctisAurora.Core.Testing;
using ArctisAurora.EngineWork.Rendering.Helpers;
using ArctisAurora.EngineWork.Rendering.Modules;
using Silk.NET.Core;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static ArctisAurora.EngineWork.Rendering.Helpers.AVulkanHelper;
using Buffer = Silk.NET.Vulkan.Buffer;
using Image = Silk.NET.Vulkan.Image;
using Semaphore = Silk.NET.Vulkan.Semaphore;

namespace ArctisAurora.EngineWork.Rendering
{
    // What the renderer publishes to every shader once a frame, in the global set.
    [StructLayout(LayoutKind.Sequential)]
    public struct GpuEngineStats
    {
        // wall time of each system's last completed tick, milliseconds
        public float mainTickMs;
        public float physicsTickMs;
        public float renderTickMs;
        // seconds since boot, whole and wrapped
        public float totalTime;
        public float wrappedTime;
        public uint frameIndex;
    }

    internal unsafe class Renderer
    {
        private static readonly LogChannel Log = LogChannel.For("Renderer");
        private static readonly LogChannel Validation = LogChannel.For("Vulkan");

        internal static Renderer renderer = null!;
        internal static QueueAllocator queueAllocator = null!;
        // driver
        internal static Vk vk = Vk.GetApi();
        internal static Instance instance;
        internal static PhysicalDevice gpu;
        internal static string[] deviceNames = Array.Empty<string>();    // every device that can run the renderer
        internal static Device logicalDevice;

        // commands
        internal static Queue presentQueue;                     // present surface queue
        internal static Queue compositeQueue;                   // graphics queue
        internal static CommandPool compositeCommandPool;
        internal static object graphicsQueueLock = null!;       // transferCommandLock when transfer shares the queue

        internal static readonly object transferCommandLock = new object();
        internal static Queue transferQueue;                    // for buffer transfers
        internal CommandBuffer[] transferCommandBuffers = null!;
        internal static CommandPool transferCommandPool;

        // images and buffers released by the transfer family, awaiting their graphics acquire
        private static readonly object acquireLock = new object();
        private static List<Image> pendingAcquires = new List<Image>();
        private static List<Image> recordingAcquires = new List<Image>();
        private static List<Buffer> pendingBufferAcquires = new List<Buffer>();
        private static List<Buffer> recordingBufferAcquires = new List<Buffer>();
        internal const AccessFlags bufferReadAccess = AccessFlags.VertexAttributeReadBit | AccessFlags.IndexReadBit | AccessFlags.UniformReadBit | AccessFlags.ShaderReadBit;
        internal const PipelineStageFlags bufferReadStages = PipelineStageFlags.VertexInputBit | PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit;

        // Frame sync, the swapchain and the modules all live on RenderWindow — one set per OS window.
        // The timeline semaphore value is (frameCounter - MAX_FRAMES_IN_FLIGHT) * 2 + 2; modules
        // signal at +1, the compositor at +2.

        // features
        private readonly string[] extensions = new string[]
        {
            "VK_KHR_swapchain"
        };

        private readonly string[] validationLayers = new string[]
        {
            "VK_LAYER_KHRONOS_validation"
        };

        private PhysicalDeviceFeatures _features;
        internal ref PhysicalDeviceFeatures features => ref _features;

        internal PhysicalDeviceVulkan12Features _features12;
        internal ref PhysicalDeviceVulkan12Features features12 => ref _features12;

        // Not aggregated from the modules like the other two. Dynamic rendering replaces VkRenderPass and
        // VkFramebuffer for every module at once, so it is a renderer-wide requirement, not a module opt-in.
        internal PhysicalDeviceVulkan13Features _features13;
        internal ref PhysicalDeviceVulkan13Features features13 => ref _features13;


        // rendering
        internal const int MAX_FRAMES_IN_FLIGHT = 2;

        // Global frame data — one buffer per swapchain image, mapped for the life of the process and
        // bound at set 0. Everything a module owns starts at set 1. The count is a ceiling, not any
        // one window's image count: these outlive every window and are never rebuilt.
        internal const int MAX_SWAPCHAIN_IMAGES = 8;
        private const double timeWrapSeconds = 1024.0;
        internal static DescriptorSetLayout globalSetLayout;
        internal static DescriptorSet[] globalSets = null!;
        private static DescriptorPool globalDescriptorPool;
        private static Buffer[] engineStatsBuffers = null!;
        private static DeviceMemory[] engineStatsMemory = null!;
        private static nint[] engineStatsPtrs = null!;

        // What kind of renderer is running, for the code that only asks the question globally.
        internal static ERendererTypes PrimaryRendererType => Engine.primary.modules[0].rendererType;

        // debug
        private static VulkanValidationSetting validationSetting = null!;
        private ExtDebugUtils _debugUtils = null!;
        private DebugUtilsMessengerEXT _debugMessenger;

        
        internal Renderer()
        {
            renderer = this;
        }

        // Setup prerequisites: the feature set the logical device has to be created with, collected
        // from the modules the windows built for themselves.
        internal void PreInitialize()
        {
            features12.TimelineSemaphore = true;
            features13.DynamicRendering = true;

            RenderingModule[] modules = Engine.primary.modules;
            for (int i = 0; i < modules.Length; i++)
            {
                CopyStructTrues(ref features, modules[i].features);
                CopyStructTrues(ref features12, modules[i].features12);
            }
        }

        // initializes the window and driver
        [A_XSDActionDependency("Renderer.Initialize", "Bootstrap")]
        internal static bool Initialize()
        {
            RenderWindow window = Engine.primary;

            // driver
            renderer.CreateVulkanInstance();
            renderer.SetupDebugMessenger();
            window.os.CreateSurface();
            renderer.ChoosePhysicalDevice();

            queueAllocator = new QueueAllocator(vk, ref gpu);
            renderer.CreateLogicalDevice();

            compositeQueue = queueAllocator.AllocateQueue(vk, logicalDevice, QueueFlags.GraphicsBit);
            presentQueue = queueAllocator.AllocatePresentQueue(vk, logicalDevice);
            transferQueue = queueAllocator.AllocateQueue(vk, logicalDevice, QueueFlags.TransferBit);
            graphicsQueueLock = queueAllocator.TransferSharesQueue ? transferCommandLock : new object();

            renderer.CreateSwapchain(window);
            for (int i = 0; i < window.modules.Length; i++)
                window.modules[i].BindWindow(window);

            renderer.CreateCommandPool((uint)queueAllocator.GetFamilyIndex(QueueFlags.GraphicsBit), out compositeCommandPool, CommandPoolCreateFlags.ResetCommandBufferBit);
            renderer.CreateCommandPool((uint)queueAllocator.GetFamilyIndex(QueueFlags.TransferBit), out transferCommandPool, CommandPoolCreateFlags.TransientBit);

            return true;
        }

        // initializes the rendering modules
        [A_XSDActionDependency("Renderer.PrepareDescriptors", "Bootstrap")]
        internal static bool PrepareDescriptors()
        {
            renderer.CreateGlobalResources();
            renderer.CreateDescriptorSetLayouts();
            //CreateDescriptorPool();
            //AllocateDescriptorSets();
            //UpdateGlobalDescriptorSet();
            return true;
        }

        // The set every module binds at 0, and the buffers behind it. Built once and never touched
        // again, so a module's recorded command buffer can bind its image's set and keep it.
        private void CreateGlobalResources()
        {
            ulong size = (ulong)Unsafe.SizeOf<GpuEngineStats>();
            engineStatsBuffers = new Buffer[MAX_SWAPCHAIN_IMAGES];
            engineStatsMemory = new DeviceMemory[MAX_SWAPCHAIN_IMAGES];
            engineStatsPtrs = new nint[MAX_SWAPCHAIN_IMAGES];

            for (int i = 0; i < MAX_SWAPCHAIN_IMAGES; i++)
            {
                AVulkanBufferHandler.CreateMappedBuffer(size, ref engineStatsBuffers[i], ref engineStatsMemory[i],
                    out engineStatsPtrs[i], BufferUsageFlags.UniformBufferBit);
            }

            DescriptorSetLayoutBinding binding = new DescriptorSetLayoutBinding()
            {
                Binding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.UniformBuffer,
                StageFlags = ShaderStageFlags.All
            };
            DescriptorSetLayoutCreateInfo layoutInfo = new DescriptorSetLayoutCreateInfo()
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 1,
                PBindings = &binding
            };
            if (vk.CreateDescriptorSetLayout(logicalDevice, ref layoutInfo, null, out globalSetLayout) != Result.Success)
                throw new Exception("Failed to create the global descriptor set layout");

            DescriptorPoolSize poolSize = new DescriptorPoolSize()
            {
                Type = DescriptorType.UniformBuffer,
                DescriptorCount = MAX_SWAPCHAIN_IMAGES
            };
            DescriptorPoolCreateInfo poolInfo = new DescriptorPoolCreateInfo()
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                PoolSizeCount = 1,
                PPoolSizes = &poolSize,
                MaxSets = MAX_SWAPCHAIN_IMAGES
            };
            if (vk.CreateDescriptorPool(logicalDevice, ref poolInfo, null, out globalDescriptorPool) != Result.Success)
                throw new Exception("Failed to create the global descriptor pool");

            DescriptorSetLayout[] layouts = new DescriptorSetLayout[MAX_SWAPCHAIN_IMAGES];
            Array.Fill(layouts, globalSetLayout);
            globalSets = new DescriptorSet[MAX_SWAPCHAIN_IMAGES];

            fixed (DescriptorSetLayout* layoutsPtr = layouts)
            fixed (DescriptorSet* setsPtr = globalSets)
            {
                DescriptorSetAllocateInfo allocInfo = new DescriptorSetAllocateInfo()
                {
                    SType = StructureType.DescriptorSetAllocateInfo,
                    DescriptorPool = globalDescriptorPool,
                    DescriptorSetCount = MAX_SWAPCHAIN_IMAGES,
                    PSetLayouts = layoutsPtr
                };
                Result r = vk.AllocateDescriptorSets(logicalDevice, ref allocInfo, setsPtr);
                if (r != Result.Success)
                    throw new Exception("Failed to allocate the global descriptor sets with error " + r);
            }

            for (int i = 0; i < MAX_SWAPCHAIN_IMAGES; i++)
            {
                DescriptorBufferInfo bufferInfo = new DescriptorBufferInfo()
                {
                    Buffer = engineStatsBuffers[i],
                    Offset = 0,
                    Range = size
                };
                WriteDescriptorSet write = new WriteDescriptorSet()
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = globalSets[i],
                    DstBinding = 0,
                    DstArrayElement = 0,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.UniformBuffer,
                    PBufferInfo = &bufferInfo
                };
                vk.UpdateDescriptorSets(logicalDevice, 1, &write, 0, null);
            }
        }

        // The frame's engine-wide data, written per swapchain image before the frame is submitted.
        internal static void UpdateGlobalBuffers(RenderWindow window, uint imageIndex)
        {
            double total = Volatile.Read(ref Engine.totalTime);
            GpuEngineStats stats = new GpuEngineStats()
            {
                mainTickMs = (float)Engine.mainSystem.LastTickMs,
                physicsTickMs = (float)Engine.physicsSystem.LastTickMs,
                renderTickMs = (float)Engine.renderSystem.LastTickMs,
                totalTime = (float)total,
                wrappedTime = (float)(total % timeWrapSeconds),
                frameIndex = (uint)window.frameCounter
            };
            Unsafe.Write((void*)engineStatsPtrs[imageIndex], stats);
        }

        [A_XSDActionDependency("Renderer.SetupObjects", "Bootstrap")]
        internal static bool SetupObjects()
        {
            RenderingModule[] modules = Engine.primary.modules;
            for (int i = 0; i < modules.Length; i++)
            {
                modules[i].PrepareObjects();
            }
            return true;
        }

        [A_XSDActionDependency("Renderer.SetupPipelines", "Bootstrap")]
        internal static bool SetupPipelines()
        {
            RenderWindow window = Engine.primary;
            for (int i = 0; i < window.modules.Length; i++)
            {
                window.modules[i].CreateOutputImages();
                window.modules[i].CreatePipeline();
            }
            window.compositor = new CompositorModule();
            window.compositor.BindWindow(window);
            window.compositor.Init(window.modules, window.swapchainImageViews);

            return true;
        }

        // Dead — no caller; the live path is Draw() -> UpdateModule -> WriteCommandBuffers.
        internal void CreateCommandBuffers()
        {
            RenderWindow window = Engine.primary;
            for (int modulesIndex = 0; modulesIndex < window.modules.Length; modulesIndex++)
            {
                window.modules[modulesIndex].WriteCommandBuffers(window.currentFrame);
            }
        }

        [A_XSDActionDependency("Renderer.CreateSyncObjects", "Bootstrap")]
        internal static bool CreateSyncObjects()
        {
            CreateSyncObjects(Engine.primary);
            return true;
        }

        internal static void CreateSyncObjects(RenderWindow window)
        {
            window.imageAvailableSemaphores = new Semaphore[MAX_FRAMES_IN_FLIGHT];
            window.renderFinishedSemaphores = new Semaphore[window.imageCount];
            window.modulesFinishedSemaphores = new Semaphore[window.imageCount];
            window.frameCounter = MAX_FRAMES_IN_FLIGHT;
            window.timelineSemaphore = new Semaphore();

            SemaphoreCreateInfo _semaphoreCreateInfo = new SemaphoreCreateInfo()
            {
                SType = StructureType.SemaphoreCreateInfo
            };

            for (int i = 0; i < MAX_FRAMES_IN_FLIGHT; i++)
            {
                if (vk.CreateSemaphore(logicalDevice, ref _semaphoreCreateInfo, null, out window.imageAvailableSemaphores[i]) != Result.Success)
                {
                    throw new Exception("Failed to create 'Image Available Semaphore' at index " + i);
                }
            }

            for (int i = 0; i < window.imageCount; i++)
            {
                if (vk.CreateSemaphore(logicalDevice, ref _semaphoreCreateInfo, null, out window.renderFinishedSemaphores[i]) != Result.Success)
                {
                    throw new Exception("Failed to create 'Render Finished Semaphore' at index " + i);
                }
            }

            for (int i = 0; i < window.imageCount; i++)
            {
                if (vk.CreateSemaphore(logicalDevice, ref _semaphoreCreateInfo, null, out window.modulesFinishedSemaphores[i]) != Result.Success)
                    throw new Exception("Failed to create 'Modules Finished Semaphore' at index " + i);
            }

            SemaphoreTypeCreateInfo timelineCI = new SemaphoreTypeCreateInfo()
            {
                SType = StructureType.SemaphoreTypeCreateInfo,
                SemaphoreType = SemaphoreType.Timeline,
                InitialValue = MAX_FRAMES_IN_FLIGHT * 2
            };
            SemaphoreCreateInfo semCI = new SemaphoreCreateInfo()
            {
                SType = StructureType.SemaphoreCreateInfo,
                PNext = &timelineCI
            };

            if (vk.CreateSemaphore(logicalDevice, ref semCI, null, out window.timelineSemaphore) != Result.Success)
                throw new Exception("Failed to create frame timeline semaphore");

            window.acquireCommandBuffers = new CommandBuffer[MAX_FRAMES_IN_FLIGHT];
            CommandBufferAllocateInfo acquireAlloc = new CommandBufferAllocateInfo()
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = compositeCommandPool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = MAX_FRAMES_IN_FLIGHT
            };
            fixed (CommandBuffer* acquirePtr = window.acquireCommandBuffers)
            {
                if (vk.AllocateCommandBuffers(logicalDevice, ref acquireAlloc, acquirePtr) != Result.Success)
                    throw new Exception("Failed to allocate acquire command buffers");
            }
        }

        private void CreateVulkanInstance()
        {
            IntPtr appName = SilkMarshal.StringToPtr("AuroraRenderer");
            IntPtr engineName = SilkMarshal.StringToPtr("ArctisAurora");

            ApplicationInfo appInfo = new ApplicationInfo
            {
                SType = StructureType.ApplicationInfo,
                PApplicationName = (byte*)appName,
                ApplicationVersion = AVulkanHelper.Version(1, 0, 0),
                PEngineName = (byte*)engineName,
                EngineVersion = AVulkanHelper.Version(1, 0, 0),
                ApiVersion = Vk.Version13
            };

            validationSetting = SettingsRegistry.Get<GraphicsSettings>().validation;

            uint glfwExtensionCount;
            byte** glfwExtensions = AGlfwWindow._glfw.GetRequiredInstanceExtensions(out glfwExtensionCount);
            var localExtensions = SilkMarshal.PtrToStringArray((nint)glfwExtensions, (int)glfwExtensionCount);
            if (validationSetting.enabled)
            {
                localExtensions = localExtensions
                    .Append(ExtDebugUtils.ExtensionName)
                    .Append("VK_EXT_validation_features").ToArray();
            }
            // Create Vulkan instance info
            IntPtr enabledExtensionNames = SilkMarshal.StringArrayToPtr(localExtensions);
            InstanceCreateInfo createInfo = new InstanceCreateInfo
            {
                SType = StructureType.InstanceCreateInfo,
                PApplicationInfo = &appInfo,
                EnabledExtensionCount = (uint)localExtensions.Length,
                PpEnabledExtensionNames = (byte**)enabledExtensionNames
            };

            IntPtr enabledLayerNames = SilkMarshal.StringArrayToPtr(validationLayers);
            if (validationSetting.enabled)
            {
                createInfo.EnabledLayerCount = (uint)validationLayers.Length;
                createInfo.PpEnabledLayerNames = (byte**)enabledLayerNames;

                ValidationFeatureEnableEXT* enabledFeatures = stackalloc ValidationFeatureEnableEXT[4];
                uint featureCount = 0;
                if (validationSetting.synchronization)
                    enabledFeatures[featureCount++] = ValidationFeatureEnableEXT.SynchronizationValidationExt;
                if (validationSetting.bestPractices)
                    enabledFeatures[featureCount++] = ValidationFeatureEnableEXT.BestPracticesExt;
                if (validationSetting.gpuAssisted)
                {
                    enabledFeatures[featureCount++] = ValidationFeatureEnableEXT.GpuAssistedExt;
                    enabledFeatures[featureCount++] = ValidationFeatureEnableEXT.GpuAssistedReserveBindingSlotExt;
                }
                ValidationFeaturesEXT validationFeatures = new ValidationFeaturesEXT
                {
                    SType = StructureType.ValidationFeaturesExt,
                    EnabledValidationFeatureCount = featureCount,
                    PEnabledValidationFeatures = enabledFeatures
                };

                DebugUtilsMessengerCreateInfoEXT debugCreateInfo = new();
                debugCreateInfo.MessageSeverity =
                    DebugUtilsMessageSeverityFlagsEXT.VerboseBitExt
                    | DebugUtilsMessageSeverityFlagsEXT.WarningBitExt
                    | DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt;
                debugCreateInfo.MessageType =
                    DebugUtilsMessageTypeFlagsEXT.GeneralBitExt
                    | DebugUtilsMessageTypeFlagsEXT.ValidationBitExt
                    | DebugUtilsMessageTypeFlagsEXT.PerformanceBitExt;

                PopulateDebugMessengerCreateInfo(ref debugCreateInfo);
                debugCreateInfo.PNext = featureCount > 0 ? &validationFeatures : null;
                createInfo.PNext = &debugCreateInfo;
            }
            else
            {
                createInfo.EnabledLayerCount = 0;
                createInfo.PNext = null;
            }

            // Create Vulkan instance
            fixed (Instance* instancePtr = &instance)
            {
                Result created = vk.CreateInstance(&createInfo, null, instancePtr);
                if (created != Result.Success)
                {
                    Log.Error($"failed to create the Vulkan instance — {created}");
                }
            }

            // Clean up unmanaged memory
            SilkMarshal.Free(appName);
            SilkMarshal.Free(engineName);
            SilkMarshal.Free(enabledExtensionNames);
            SilkMarshal.Free(enabledLayerNames);
        }

        private uint DebugCallback(DebugUtilsMessageSeverityFlagsEXT messageSeverity, DebugUtilsMessageTypeFlagsEXT messageTypes, DebugUtilsMessengerCallbackDataEXT* pCallbackData, void* pUserData)
        {
            LogLevel level =
                messageSeverity >= DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt ? LogLevel.Error :
                messageSeverity >= DebugUtilsMessageSeverityFlagsEXT.WarningBitExt ? LogLevel.Warn :
                messageSeverity >= DebugUtilsMessageSeverityFlagsEXT.InfoBitExt ? LogLevel.Debug : LogLevel.Hot;

            if (level < validationSetting.minLevel)
                return Vk.False;

            string msg = Marshal.PtrToStringAnsi((nint)pCallbackData->PMessage);
            string stack = level >= LogLevel.Warn ? "\r\n" + new System.Diagnostics.StackTrace(true) : "";

            LogSpool.WriteText(Validation, level, "", 0, $"{messageTypes} — {msg}{stack}");
            return Vk.False;
        }

        private void SetupDebugMessenger()
        {
            if (!validationSetting.enabled) return;

            if (!vk.TryGetInstanceExtension(instance, out _debugUtils)) return;

            DebugUtilsMessengerCreateInfoEXT createInfo = new DebugUtilsMessengerCreateInfoEXT();
            PopulateDebugMessengerCreateInfo(ref createInfo);
            if (_debugUtils!.CreateDebugUtilsMessenger(instance, in createInfo, null, out _debugMessenger) != Result.Success)
            {
                throw new Exception("Failed to create debug messenger");
            }
        }

        /*internal static void SetDebugName(ulong objectHandle, ObjectType objectType, string name)
        {
            if (!vk.TryGetInstanceExtension<ExtDebugUtils>(instance, out var debugUtils))
                return;

            fixed (byte* namePtr = System.Text.Encoding.UTF8.GetBytes(name + '\0'))
            {
                DebugUtilsObjectNameInfoEXT nameInfo = new()
                {
                    SType = StructureType.DebugUtilsObjectNameInfoExt,
                    ObjectType = objectType,
                    ObjectHandle = objectHandle,
                    PObjectName = namePtr
                };
                debugUtils.SetDebugUtilsObjectName(logicalDevice, &nameInfo);
            }
        }*/

        private void PopulateDebugMessengerCreateInfo(ref DebugUtilsMessengerCreateInfoEXT createInfo)
        {
            createInfo.SType = StructureType.DebugUtilsMessengerCreateInfoExt;
            createInfo.MessageSeverity = DebugUtilsMessageSeverityFlagsEXT.VerboseBitExt |
                                         DebugUtilsMessageSeverityFlagsEXT.InfoBitExt |
                                         DebugUtilsMessageSeverityFlagsEXT.WarningBitExt |
                                         DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt;
            createInfo.MessageType = DebugUtilsMessageTypeFlagsEXT.GeneralBitExt |
                                     DebugUtilsMessageTypeFlagsEXT.PerformanceBitExt |
                                     DebugUtilsMessageTypeFlagsEXT.ValidationBitExt;
            createInfo.PfnUserCallback = (DebugUtilsMessengerCallbackFunctionEXT)DebugCallback;
        }

        private void ChoosePhysicalDevice()
        {
            uint deviceCount = 0;
            vk.GetPhysicalDevices(instance);
            vk.EnumeratePhysicalDevices(instance, &deviceCount, null);
            if (deviceCount == 0)
            {
                throw new Exception("Failed to find Vulcan compatible device");
            }
            PhysicalDevice[] devices = new PhysicalDevice[deviceCount];
            devices = (PhysicalDevice[])vk.GetPhysicalDevices(instance);

            string preferred = SettingsRegistry.Get<GraphicsSettings>().device.name;
            bool hasPreferred = !string.IsNullOrWhiteSpace(preferred);
            bool matched = false;
            int chosen = -1;
            string reasons = "";
            string[] usable = new string[devices.Length];
            int usableCount = 0;
            for (int i = 0; i < devices.Length; i++)
            {
                string name = DeviceName(devices[i]);
                string? missing = Unsupported(devices[i]);
                if (missing != null)
                {
                    reasons += $" {name} lacks {missing}.";
                    Log.Info($"skipping {name} — no {missing}.");
                    continue;
                }
                usable[usableCount++] = name;
                if (chosen < 0) chosen = i;
                if (matched || !hasPreferred || !name.Contains(preferred, StringComparison.OrdinalIgnoreCase)) continue;
                chosen = i;
                matched = true;
            }
            deviceNames = usable.AsSpan(0, usableCount).ToArray();
            if (chosen < 0)
                throw new Exception($"No GPU can run the renderer (Vulkan 1.3 with dynamic rendering — NVIDIA Maxwell, AMD Polaris, Intel Skylake or newer):{reasons}");

            gpu = devices[chosen];
            if (hasPreferred && !matched)
                Log.Warn($"no usable device matching '{preferred}' — using {DeviceName(gpu)}.");
        }

        private string DeviceName(PhysicalDevice device)
        {
            PhysicalDeviceProperties properties;
            vk.GetPhysicalDeviceProperties(device, &properties);
            return SilkMarshal.PtrToString((nint)properties.DeviceName);
        }

        // What a device lacks to run the renderer, or null.
        private string? Unsupported(PhysicalDevice device)
        {
            PhysicalDeviceProperties properties;
            vk.GetPhysicalDeviceProperties(device, &properties);
            if (properties.ApiVersion < (uint)Vk.Version13)
                return "Vulkan 1.3";

            uint extensionCount = 0;
            vk.EnumerateDeviceExtensionProperties(device, (byte*)null, &extensionCount, null);
            ExtensionProperties[] availableExtensions = new ExtensionProperties[extensionCount];
            fixed (ExtensionProperties* availableExtensionsPtr = availableExtensions)
            {
                vk.EnumerateDeviceExtensionProperties(device, (byte*)null, &extensionCount, availableExtensionsPtr);
            }
            foreach (string requiredExtension in extensions)
            {
                if (!availableExtensions.Any(ext => Marshal.PtrToStringAnsi((nint)ext.ExtensionName).TrimEnd('\0') == requiredExtension))
                    return requiredExtension;
            }

            PhysicalDeviceVulkan13Features supported13 = new PhysicalDeviceVulkan13Features()
            {
                SType = StructureType.PhysicalDeviceVulkan13Features
            };
            PhysicalDeviceVulkan12Features supported12 = new PhysicalDeviceVulkan12Features()
            {
                SType = StructureType.PhysicalDeviceVulkan12Features,
                PNext = &supported13
            };
            PhysicalDeviceFeatures2 supported = new PhysicalDeviceFeatures2()
            {
                SType = StructureType.PhysicalDeviceFeatures2,
                PNext = &supported12
            };
            vk.GetPhysicalDeviceFeatures2(device, &supported);

            PhysicalDeviceFeatures core = supported.Features;
            core.SamplerAnisotropy = true;
            return MissingFeature(features, core) ?? MissingFeature(features12, supported12) ?? MissingFeature(features13, supported13);
        }

        // Turns off what the chosen device lacks but the renderer can do without.
        private void FitToDevice()
        {
            string name = DeviceName(gpu);

            PhysicalDeviceFeatures supported;
            vk.GetPhysicalDeviceFeatures(gpu, &supported);
            if (features.SamplerAnisotropy == true && supported.SamplerAnisotropy == false)
            {
                features.SamplerAnisotropy = false;
                Log.Info($"no sampler anisotropy on {name} — samplers filter without it.");
            }

            PhysicalDeviceProperties properties;
            vk.GetPhysicalDeviceProperties(gpu, &properties);
            PhysicalDeviceLimits limits = properties.Limits;
            uint samplers = Math.Min(
                Math.Min(limits.MaxPerStageDescriptorSamplers, limits.MaxPerStageDescriptorSampledImages),
                Math.Min(limits.MaxDescriptorSetSamplers, limits.MaxDescriptorSetSampledImages));
            if (samplers < TextureAsset.MaxTextures)
            {
                TextureAsset.MaxTextures = samplers;
                Log.Info($"texture table clamped to {samplers} on {name}.");
            }
        }

        private void CreateLogicalDevice()
        {
            FitToDevice();

            PhysicalDeviceVulkan13Features f13 = features13;
            f13.SType = StructureType.PhysicalDeviceVulkan13Features;
            PhysicalDeviceVulkan12Features f12 = features12;
            f12.SType = StructureType.PhysicalDeviceVulkan12Features;
            f12.PNext = &f13;
            PhysicalDeviceFeatures2 physicalDeviceFeatures2 = new PhysicalDeviceFeatures2()
            {
                SType = StructureType.PhysicalDeviceFeatures2,
                Features = features,
                PNext = &f12
            };

            uint extensionCount = 0;
            vk.EnumerateDeviceExtensionProperties(gpu, (byte*)null, &extensionCount, null);
            ExtensionProperties[] availableExtensions = new ExtensionProperties[extensionCount];
            fixed (ExtensionProperties* availableExtensionsPtr = availableExtensions)
            {
                vk.EnumerateDeviceExtensionProperties(gpu, (byte*)null, &extensionCount, availableExtensionsPtr);
            }

            // Check for required extensions
            foreach (string requiredExtension in extensions)
            {
                bool found = availableExtensions.Any(ext => Marshal.PtrToStringAnsi((nint)ext.ExtensionName).TrimEnd('\0') == requiredExtension);
                if (!found)
                {
                    throw new Exception($"Required extension '{requiredExtension}' is not supported by the physical device.");
                }
            }

            nint[] enabledExtensions = extensions.Select(ext => Marshal.StringToHGlobalAnsi(ext)).ToArray();
            nint ppEnabledExtensions = Marshal.AllocHGlobal(nint.Size * enabledExtensions.Length);
            Marshal.Copy(enabledExtensions, 0, ppEnabledExtensions, enabledExtensions.Length);

            uint[] families = new[]
            {
                (uint)queueAllocator.GetFamilyIndex(QueueFlags.GraphicsBit),
                (uint)queueAllocator.GetFamilyIndex(QueueFlags.TransferBit),
                (uint)queueAllocator.presentFamilyIndex
            }.Distinct().ToArray();
            int maxQueues = (int)families.Max(queueAllocator.QueueCountFor);
            float* queuePriorities = stackalloc float[maxQueues];
            new Span<float>(queuePriorities, maxQueues).Fill(1.0f);
            DeviceQueueCreateInfo* queues = stackalloc DeviceQueueCreateInfo[families.Length];
            for (int i = 0; i < families.Length; i++)
            {
                queues[i] = new DeviceQueueCreateInfo
                {
                    SType = StructureType.DeviceQueueCreateInfo,
                    QueueFamilyIndex = families[i],
                    QueueCount = queueAllocator.QueueCountFor(families[i]),
                    PQueuePriorities = queuePriorities
                };
            }


            DeviceCreateInfo createInfo = new DeviceCreateInfo
            {
                SType = StructureType.DeviceCreateInfo,
                QueueCreateInfoCount = (uint)families.Length,
                PQueueCreateInfos = queues,

                EnabledExtensionCount = (uint)enabledExtensions.Length,
                PpEnabledExtensionNames = (byte**)ppEnabledExtensions,

                PEnabledFeatures = null,

                PNext = &physicalDeviceFeatures2
            };
            Result r = vk.CreateDevice(gpu, ref createInfo, null, out logicalDevice);
            if (r != Result.Success)
            {
                throw new Exception("Failed to create logical device");
            }


            // cleanup unmanaged memory
            foreach(var ptr in enabledExtensions)
            {
                Marshal.FreeHGlobal(ptr);
            }
            Marshal.FreeHGlobal(ppEnabledExtensions);
        }

        // The surface reports the extent the images will actually get, and mid-drag it is already a frame
        // behind or ahead of the window size GLFW hands us. Everything sized to the swapchain reads the
        // result back off the window's swapchainExtent rather than the live window.
        private Extent2D ChooseSwapchainExtent(ref SurfaceCapabilitiesKHR capabilities, RenderWindow window)
        {
            if (capabilities.CurrentExtent.Width != uint.MaxValue)
                return capabilities.CurrentExtent;

            Extent2D _window = window.os.windowSize;
            return new Extent2D(
                Math.Clamp(_window.Width, capabilities.MinImageExtent.Width, capabilities.MaxImageExtent.Width),
                Math.Clamp(_window.Height, capabilities.MinImageExtent.Height, capabilities.MaxImageExtent.Height));
        }

        // True when a rebuild now would produce the extent the swapchain already has.
        private bool SwapchainMatchesSurface(RenderWindow window)
        {
            window.os.driverSurface.GetPhysicalDeviceSurfaceCapabilities(gpu, window.os.surface, out SurfaceCapabilitiesKHR _capabilities);
            Extent2D _extent = ChooseSwapchainExtent(ref _capabilities, window);
            return _extent.Width == window.swapchainExtent.Width && _extent.Height == window.swapchainExtent.Height;
        }

        internal void CreateSwapchain(RenderWindow window)
        {
            Profiling.Zone.Start("Swapchain.QuerySupport");
            Profiling.Zone.Start("Swapchain.QueryCapabilities");
            window.os.driverSurface.GetPhysicalDeviceSurfaceCapabilities(gpu, window.os.surface, out SurfaceCapabilitiesKHR _capabilities);
            Profiling.Zone.End("Swapchain.QueryCapabilities");
            window.surfaceFormats ??= GetSurfaceFormats(ref gpu, ref window.os.driverSurface, ref window.os.surface);
            window.presentModes ??= GetPresentModes(ref gpu, ref window.os.driverSurface, ref window.os.surface);
            Profiling.Zone.End("Swapchain.QuerySupport");
            window.surfaceFormat = GetSwapchainSurfaceFormat(window.surfaceFormats);
            PresentModeKHR _presentMode = GetPresentMode(window.presentModes);

            var _queueFamilyIndices = stackalloc[] { (uint)queueAllocator.GetFamilyIndex(QueueFlags.GraphicsBit), (uint)queueAllocator.presentFamilyIndex };
            uint _imageCount = _capabilities.MinImageCount + 1;
            window.swapchainExtent = ChooseSwapchainExtent(ref _capabilities, window);
            SwapchainCreateInfoKHR _swapchainCreateInfo = new SwapchainCreateInfoKHR()
            {
                SType = StructureType.SwapchainCreateInfoKhr,
                Surface = window.os.surface,

                MinImageCount = _imageCount,
                ImageFormat = window.surfaceFormat.Format,
                ImageColorSpace = window.surfaceFormat.ColorSpace,
                ImageExtent = window.swapchainExtent,
                ImageArrayLayers = 1,
                ImageUsage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferDstBit
                    | (TestRunner.active ? ImageUsageFlags.TransferSrcBit : 0),
                ImageSharingMode = SharingMode.Exclusive,
                PresentMode = _presentMode,
                Clipped = true,
                OldSwapchain = window.swapchain,
                CompositeAlpha = CompositeAlphaFlagsKHR.OpaqueBitKhr,
                PreTransform = _capabilities.CurrentTransform,
                QueueFamilyIndexCount = 2,
                PQueueFamilyIndices = _queueFamilyIndices,
            };

            Profiling.Zone.Start("Swapchain.GetExtension");
            if (!vk.TryGetDeviceExtension(instance, logicalDevice, out window.swapchainKHR))
            {
                throw new Exception("VK_KHR_swapchain extension not found on the device");
            }
            Profiling.Zone.End("Swapchain.GetExtension");

            Profiling.Zone.Start("Swapchain.CreateKHR");
            Result r = window.swapchainKHR!.CreateSwapchain(logicalDevice, ref _swapchainCreateInfo, null, out window.swapchain);
            Profiling.Zone.End("Swapchain.CreateKHR");
            if (r != Result.Success)
            {
                throw new Exception("Failed to create swapchain " + r);
            }
            // The driver decides how many images it hands back, so this is read rather than assumed —
            // every per-image array in the window and its modules is sized off it.
            uint _swapchainImageCount = 0;
            Profiling.Zone.Start("Swapchain.GetImages");
            window.swapchainKHR.GetSwapchainImages(logicalDevice, window.swapchain, &_swapchainImageCount, null);
            window.swapchainImages = new Image[_swapchainImageCount];
            fixed (Image* _imagePtr = window.swapchainImages)
            {
                window.swapchainKHR.GetSwapchainImages(logicalDevice, window.swapchain, &_swapchainImageCount, _imagePtr);
            }
            Profiling.Zone.End("Swapchain.GetImages");
            window.imageCount = _swapchainImageCount;

            window.swapchainImageViews = new ImageView[_swapchainImageCount];
            Profiling.Zone.Start("Swapchain.ImageViews");
            for (int i = 0; i < window.swapchainImages.Length; i++)
            {
                AVulkanBufferHandler.CreateImageView(vk, ref logicalDevice, ref window.swapchainImages[i], ref window.swapchainImageViews[i], window.surfaceFormat.Format, ImageAspectFlags.ColorBit);
            }
            Profiling.Zone.End("Swapchain.ImageViews");
        }

        // Raises the flag the render thread already watches, rather than tearing the swapchain down
        // from whichever thread applied the setting.
        [A_XSDActionDependency("Renderer.RequestSwapchainRebuild", "Settings")]
        internal static void RequestSwapchainRebuild()
        {
            Log.Info($"swapchain rebuild requested by a setting across {Engine.windows.Count} window(s)");

            foreach (RenderWindow window in Engine.windows.Values)
                window.rebuildRequested = true;
        }

        // Rebuilds the swapchain and every window-sized resource after a resize. Pipelines use
        // dynamic viewport/scissor (see modules), so they are NOT recreated here.
        //
        // The window size is whatever the main thread's resize callback last published — GLFW
        // documents its window queries as main-thread only, and this runs on the render thread.
        internal void RecreateSwapchain(RenderWindow window)
        {
            Profiling.Zone.Start("Swapchain.Recreate");

            // wait until the GPU is idle before tearing down resources still in use
            Profiling.Zone.Start("Swapchain.WaitIdle");
            vk.DeviceWaitIdle(logicalDevice);
            Profiling.Zone.End("Swapchain.WaitIdle");

            // bail if minimized
            if (window.os.windowSize.Width == 0 || window.os.windowSize.Height == 0)
            {
                Profiling.Zone.End("Swapchain.Recreate");
                return;
            }

            // tear down size-dependent resources (the module output images)
            Profiling.Zone.Start("Swapchain.DestroyOutputs");
            for (int i = 0; i < window.modules.Length; i++)
                window.modules[i].DestroySizeDependentResources();
            window.compositor.DestroySizeDependentResources();
            Profiling.Zone.End("Swapchain.DestroyOutputs");

            // recreate the swapchain at the new size
            SwapchainKHR oldSwapchain = window.swapchain;
            ImageView[] oldImageViews = window.swapchainImageViews;
            uint previousImageCount = window.imageCount;
            Profiling.Zone.Start("Swapchain.Create");
            CreateSwapchain(window);
            Profiling.Zone.End("Swapchain.Create");

            // tear down the swapchain image views and the swapchain itself
            Profiling.Zone.Start("Swapchain.Destroy");
            Profiling.Zone.Start("Swapchain.DestroyViews");
            for (int i = 0; i < oldImageViews.Length; i++)
                vk.DestroyImageView(logicalDevice, oldImageViews[i], null);
            Profiling.Zone.End("Swapchain.DestroyViews");
            Profiling.Zone.Start("Swapchain.DestroyKHR");
            window.swapchainKHR.DestroySwapchain(logicalDevice, oldSwapchain, null);
            Profiling.Zone.End("Swapchain.DestroyKHR");
            Profiling.Zone.End("Swapchain.Destroy");

            // A present-mode change can hand back a different number of images, and every per-image
            // array in the window and its modules was sized to the old count.
            if (window.imageCount != previousImageCount)
            {
                Profiling.Zone.Start("Swapchain.ResizePerImage");
                ResizePerImageResources(window);
                Profiling.Zone.End("Swapchain.ResizePerImage");
            }

            // recreate per-module output images at the new size
            Profiling.Zone.Start("Swapchain.CreateOutputs");
            for (int i = 0; i < window.modules.Length; i++)
                window.modules[i].CreateOutputImages();
            Profiling.Zone.End("Swapchain.CreateOutputs");

            // the compositor's descriptors sample the freshly created module output views — rewrite them
            Profiling.Zone.Start("Swapchain.Descriptors");
            for (int f = 0; f < (int)window.imageCount; f++)
                window.compositor.UpdateDescriptorSets(f, 0);
            Profiling.Zone.End("Swapchain.Descriptors");

            // force command buffers to be re-recorded at the new size on every image
            for (int i = 0; i < window.modules.Length; i++)
                for (int d = 0; d < window.modules[i].isDirty.Length; d++)
                    window.modules[i].isDirty[d] = true;
            for (int d = 0; d < window.compositor.isDirty.Length; d++)
                window.compositor.isDirty[d] = true;

            Profiling.Zone.End("Swapchain.Recreate");
        }

        // Re-sizes everything indexed by swapchain image after the image count itself changed.
        private void ResizePerImageResources(RenderWindow window)
        {
            DestroySyncObjects(window);
            CreateSyncObjects(window);

            for (int i = 0; i < window.modules.Length; i++)
                window.modules[i].RebindImageCount(window);
            window.compositor.RebindImageCount(window);
        }

        internal static void DestroySyncObjects(RenderWindow window)
        {
            for (int i = 0; i < window.imageAvailableSemaphores.Length; i++)
                vk.DestroySemaphore(logicalDevice, window.imageAvailableSemaphores[i], null);
            for (int i = 0; i < window.renderFinishedSemaphores.Length; i++)
                vk.DestroySemaphore(logicalDevice, window.renderFinishedSemaphores[i], null);
            for (int i = 0; i < window.modulesFinishedSemaphores.Length; i++)
                vk.DestroySemaphore(logicalDevice, window.modulesFinishedSemaphores[i], null);
            vk.DestroySemaphore(logicalDevice, window.timelineSemaphore, null);
            fixed (CommandBuffer* acquirePtr = window.acquireCommandBuffers)
                vk.FreeCommandBuffers(logicalDevice, compositeCommandPool, (uint)window.acquireCommandBuffers.Length, acquirePtr);
        }

        public void CreateCommandPool(uint qfIndex, out CommandPool pool, CommandPoolCreateFlags flags)
        {
            CommandPoolCreateInfo _createInfo = new CommandPoolCreateInfo()
            {
                SType = StructureType.CommandPoolCreateInfo,
                QueueFamilyIndex = qfIndex,
                Flags = flags
            };
            if (vk.CreateCommandPool(logicalDevice, ref _createInfo, null, out pool) != Result.Success)
            {
                throw new Exception("Failed to create command pool");
            }
        }

        private void AllocateDescriptorSets()
        {
            RenderWindow window = Engine.primary;
            for(int i = 0; i < window.modules.Length; i++)
            {
                window.modules[i].AllocateDescriptorSets(window.currentFrame);
            }
        }

        internal void UpdateGlobalDescriptorSet()
        {
            RenderWindow window = Engine.primary;
            for(int i=0; i < window.modules.Length; i++)
            {
                window.modules[i].UpdateDescriptorSets(window.currentFrame, 0);
            }
        }

        internal void UpdateModules()
        {
            foreach (RenderWindow window in Engine.windows.Values)
            {
                if (!window.gpuReady || window.closeRequested) continue;

                RenderingModule[] modules = window.modules;
                for (int i = 0; i < modules.Length; i++)
                {
                    if (modules[i].RendererStage != ERendererStage.UI) continue;

                    for (int d = 0; d < modules[i].isDirty.Length; d++)
                        modules[i].isDirty[d] = true;
                }
            }
        }

        private void CreateDescriptorSetLayouts()
        {
            RenderingModule[] modules = Engine.primary.modules;
            for(int i=0; i< modules.Length; i++)
            {
                modules[i].CreateDescriptorSetLayout();
            }
        }

        // Queues an image the transfer family released for its graphics acquire.
        internal static void QueueAcquire(Image image)
        {
            lock (acquireLock)
                pendingAcquires.Add(image);
        }

        // Queues a buffer the transfer family released for its graphics acquire.
        internal static void QueueAcquire(Buffer buffer)
        {
            lock (acquireLock)
                pendingBufferAcquires.Add(buffer);
        }

        // Records the queued acquires into this frame slot's prologue buffer.
        private void RecordAcquires(RenderWindow window, out bool recorded)
        {
            lock (acquireLock)
            {
                (pendingAcquires, recordingAcquires) = (recordingAcquires, pendingAcquires);
                (pendingBufferAcquires, recordingBufferAcquires) = (recordingBufferAcquires, pendingBufferAcquires);
            }

            recorded = recordingAcquires.Count > 0 || recordingBufferAcquires.Count > 0;
            if (!recorded) return;

            uint transferFamily = (uint)queueAllocator.GetFamilyIndex(QueueFlags.TransferBit);
            uint graphicsFamily = (uint)queueAllocator.GetFamilyIndex(QueueFlags.GraphicsBit);
            BufferMemoryBarrier* bufferBarriers = stackalloc BufferMemoryBarrier[recordingBufferAcquires.Count];
            for (int i = 0; i < recordingBufferAcquires.Count; i++)
            {
                bufferBarriers[i] = new BufferMemoryBarrier()
                {
                    SType = StructureType.BufferMemoryBarrier,
                    SrcQueueFamilyIndex = transferFamily,
                    DstQueueFamilyIndex = graphicsFamily,
                    SrcAccessMask = 0,
                    DstAccessMask = bufferReadAccess,
                    Buffer = recordingBufferAcquires[i],
                    Offset = 0,
                    Size = Vk.WholeSize
                };
            }

            ImageMemoryBarrier* barriers = stackalloc ImageMemoryBarrier[recordingAcquires.Count];
            for (int i = 0; i < recordingAcquires.Count; i++)
            {
                barriers[i] = new ImageMemoryBarrier()
                {
                    SType = StructureType.ImageMemoryBarrier,
                    OldLayout = ImageLayout.TransferDstOptimal,
                    NewLayout = ImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = transferFamily,
                    DstQueueFamilyIndex = graphicsFamily,
                    SrcAccessMask = 0,
                    DstAccessMask = AccessFlags.ShaderReadBit,
                    Image = recordingAcquires[i],
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, Vk.RemainingMipLevels, 0, 1)
                };
            }

            CommandBuffer cb = window.acquireCommandBuffers[window.currentFrame];
            CommandBufferBeginInfo beginInfo = new CommandBufferBeginInfo()
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit
            };
            vk.BeginCommandBuffer(cb, ref beginInfo);
            vk.CmdPipelineBarrier(cb, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.FragmentShaderBit | bufferReadStages, 0, 0, null, (uint)recordingBufferAcquires.Count, bufferBarriers, (uint)recordingAcquires.Count, barriers);
            vk.EndCommandBuffer(cb);

            recordingAcquires.Clear();
            recordingBufferAcquires.Clear();
        }

        internal void Draw(RenderWindow window)
        {
            // skip rendering while minimized (0-area framebuffer) — also avoids recreating at 0x0
            if (window.hidden || window.os.windowSize.Width == 0 || window.os.windowSize.Height == 0)
                return;

            if (window.os.frameBufferResized)
            {
                window.os.frameBufferResized = false;
                if (!SwapchainMatchesSurface(window)) RecreateSwapchain(window);
            }

            ulong waitValue = (window.frameCounter - MAX_FRAMES_IN_FLIGHT) * 2 + 2;
            Profiling.Zone.Start("Draw.Wait");
            fixed(Semaphore* timelineSemaphorePtr = &window.timelineSemaphore)
            {
                SemaphoreWaitInfo waitInfo = new SemaphoreWaitInfo()
                {
                    SType = StructureType.SemaphoreWaitInfo,
                    SemaphoreCount = 1,
                    PSemaphores = timelineSemaphorePtr,
                    PValues = &waitValue
                };
                vk.WaitSemaphores(logicalDevice, ref waitInfo, ulong.MaxValue);
            }
            Profiling.Zone.End("Draw.Wait");
            // get next image
            uint imageIndex = 0;
            Profiling.Zone.Start("Draw.Acquire");
            Result r = window.swapchainKHR.AcquireNextImage(logicalDevice, window.swapchain, ulong.MaxValue, window.imageAvailableSemaphores[window.currentFrame], default, ref imageIndex);
            Profiling.Zone.End("Draw.Acquire");

            // update renderer if needed before draw
            if (r == Result.ErrorOutOfDateKhr)
            {
                Extent2D previous = window.swapchainExtent;
                RecreateSwapchain(window);
                Log.Info($"rebuilt swapchain — acquire returned out-of-date, {previous.Width}x{previous.Height} → {window.swapchainExtent.Width}x{window.swapchainExtent.Height}");
                return;
            }
            else if (r != Result.Success && r != Result.SuboptimalKhr)
            {
                throw new Exception("Failed to acquire swapchain image");
            }

            // the renderer's own buffers first, then each module's
            Profiling.Zone.Start("Draw.Update");
            UpdateGlobalBuffers(window, imageIndex);

            // update modules if needed
            for (int i = 0; i < window.modules.Length; i++)
            {
                window.modules[i].UpdateFrameData((int)imageIndex);
                if (window.modules[i].isDirty[imageIndex] || window.modules[i].HasPendingWork((int)imageIndex))
                {
                    Log.Every(1000).Hot($"module {i} re-recording image {imageIndex} — dirty {window.modules[i].isDirty[imageIndex]}, pending {window.modules[i].HasPendingWork((int)imageIndex)}");
                    window.modules[i].UpdateModule((int)imageIndex);
                }
            }
            if (window.compositor.isDirty[imageIndex])
            {
                Log.Every(1000).Hot($"compositor re-recording image {imageIndex}");
                window.compositor.UpdateModule((int)imageIndex);
            }
            Profiling.Zone.End("Draw.Update");

            // submit command buffer
            Profiling.Zone.Start("Draw.Submit");
            SubmitInfo _submitInfo = new SubmitInfo()
            {
                SType = StructureType.SubmitInfo
            };

            RecordAcquires(window, out bool acquires);
            int prologue = acquires ? 1 : 0;
            CommandBuffer* moduleCBs = stackalloc CommandBuffer[window.modules.Length + prologue];
            if (acquires)
                moduleCBs[0] = window.acquireCommandBuffers[window.currentFrame];
            for (int i = 0; i < window.modules.Length; i++)
                moduleCBs[prologue + i] = window.modules[i].commandBuffers[imageIndex];

            var semaphoreSignalModulesFinished = stackalloc[] { window.timelineSemaphore };
            ulong signalValueModulesFinished = waitValue + 3;

            TimelineSemaphoreSubmitInfo tssInfoModules = new TimelineSemaphoreSubmitInfo()
            {
                SType = StructureType.TimelineSemaphoreSubmitInfo,
                SignalSemaphoreValueCount = 1,
                PSignalSemaphoreValues = &signalValueModulesFinished,
            };

            SubmitInfo modulesSubmit = new SubmitInfo()
            {
                SType = StructureType.SubmitInfo,
                CommandBufferCount = (uint)(window.modules.Length + prologue),
                PCommandBuffers = moduleCBs,
                SignalSemaphoreCount = 1,
                PSignalSemaphores = semaphoreSignalModulesFinished,
                PNext = &tssInfoModules
            };

            // compositor batch
            bool readback = ScreenReadback.Record(window, imageIndex, out CommandBuffer readbackCB);
            var compositorCBs = stackalloc[] { window.compositor.commandBuffers[imageIndex], readbackCB };
            var waitSemaphoresCompositor = stackalloc[] { window.timelineSemaphore, window.imageAvailableSemaphores[window.currentFrame] };
            var waitStagesCompositor = stackalloc[] { PipelineStageFlags.FragmentShaderBit, PipelineStageFlags.ColorAttachmentOutputBit };
            var signalSemaphoreRenderFinished = stackalloc[] { window.renderFinishedSemaphores[imageIndex], window.timelineSemaphore };

            ulong* waitValsCompositor = stackalloc ulong[2];
            waitValsCompositor[0] = signalValueModulesFinished;     // timeline
            waitValsCompositor[1] = 0;                              // binary — ignored
            ulong* signalValsCompositor = stackalloc ulong[2];
            signalValsCompositor[0] = 0;                    // binary — ignored
            signalValsCompositor[1] = waitValue + 4;        // timeline
            TimelineSemaphoreSubmitInfo tssInfoCompositor = new TimelineSemaphoreSubmitInfo()
            {
                SType = StructureType.TimelineSemaphoreSubmitInfo,
                WaitSemaphoreValueCount = 2,
                PWaitSemaphoreValues = waitValsCompositor,
                SignalSemaphoreValueCount = 2,
                PSignalSemaphoreValues = signalValsCompositor,
            };

            SubmitInfo compositorSubmit = new SubmitInfo()
            {
                SType = StructureType.SubmitInfo,
                WaitSemaphoreCount = 2,
                PWaitSemaphores = waitSemaphoresCompositor,
                PWaitDstStageMask = waitStagesCompositor,
                CommandBufferCount = readback ? 2u : 1u,
                PCommandBuffers = compositorCBs,
                SignalSemaphoreCount = 2,
                PSignalSemaphores = signalSemaphoreRenderFinished,
                PNext = &tssInfoCompositor
            };

            var submits = stackalloc[] { modulesSubmit, compositorSubmit };
            //vk.ResetFences(logicalDevice, 1, ref inFlightFences[currentFrame]);
            Result submitted;
            lock (graphicsQueueLock)
                submitted = vk.QueueSubmit(compositeQueue, 2, submits, default /*inFlightFences[currentFrame]*/);
            if (submitted != Result.Success)
                throw new Exception("Failed to submit frame");
            Profiling.Zone.End("Draw.Submit");


            // present
            var _swapChains = stackalloc[] { window.swapchain };
            var waitSemaphorePresent = stackalloc[] { window.renderFinishedSemaphores[imageIndex] };
            PresentInfoKHR _presentInfo = new PresentInfoKHR()
            {
                SType = StructureType.PresentInfoKhr,
                WaitSemaphoreCount = 1,
                PWaitSemaphores = waitSemaphorePresent,
                SwapchainCount = 1,
                PSwapchains = _swapChains,
                PImageIndices = &imageIndex
            };
            Profiling.Zone.Start("Draw.Present");
            lock (graphicsQueueLock)
                r = window.swapchainKHR.QueuePresent(presentQueue, ref _presentInfo);
            Profiling.Zone.End("Draw.Present");
            if (readback) ScreenReadback.Complete(window, waitValue + 4);
            bool resized = window.os.frameBufferResized;
            bool requested = window.rebuildRequested;
            if (r == Result.ErrorOutOfDateKhr || r == Result.SuboptimalKhr || resized || requested)
            {
                Extent2D previous = window.swapchainExtent;
                window.os.frameBufferResized = false;
                window.rebuildRequested = false;
                if (r == Result.Success && !requested && SwapchainMatchesSurface(window))
                {
                    Log.Debug($"skipped swapchain rebuild — resize, already {previous.Width}x{previous.Height}");
                }
                else
                {
                    RecreateSwapchain(window);
                }
            }
            else if (r != Result.Success)
            {
                throw new Exception("Failed to present swap chain image");
            }

            window.currentFrame = (window.currentFrame + 1) % MAX_FRAMES_IN_FLIGHT;
            window.frameCounter++;
        }

        // EXTRAS ------------------------------
        internal void CopyStructTrues<T>(ref T destination, T source) where T : struct
        {
            foreach (FieldInfo field in typeof(T).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.FieldType == typeof(Bool32))
                {
                    var value = (Bool32)field.GetValue(source);
                    if(value == true)
                    {
                        field.SetValueDirect(__makeref(destination), value);
                    }
                }
            }
        }

        // First feature requested but not supported, by field name.
        private static string? MissingFeature<T>(T requested, T supported) where T : struct
        {
            foreach (FieldInfo field in typeof(T).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.FieldType != typeof(Bool32)) continue;
                if ((Bool32)field.GetValue(requested)! == true && (Bool32)field.GetValue(supported)! == false)
                    return field.Name;
            }
            return null;
        }
    }
}