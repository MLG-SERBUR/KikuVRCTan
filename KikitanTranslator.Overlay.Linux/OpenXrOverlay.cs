// FORK (linux): VR overlay as an OpenXR overlay session
// (XR_EXTX_overlay, implemented by WiVRn/Monado; no SteamVR/OpenVR on
// this stack). One quad layer per anchor: HMD in VIEW space, hands in
// grip-pose action spaces, same presets/offsets/sizing/duration/fade
// as OpenVROverlay on Windows. Opacity and fade are kept by
// premultiplying pixels on upload (translucent quad layers are not
// otherwise supported on OpenXR). Graphics binding is Vulkan
// (XR_KHR_vulkan_enable2); frames upload via staging buffer copy into
// the swapchain image, released in COLOR_ATTACHMENT_OPTIMAL.
// No runtime/headset: creation retries periodically, desktop overlay
// keeps working — the SteamVR-watch equivalent.

using System.Runtime.InteropServices;
using Silk.NET.Core;
using Silk.NET.Core.Native;
using Silk.NET.OpenXR;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using XrInstance = Silk.NET.OpenXR.Instance;
using XrStructureType = Silk.NET.OpenXR.StructureType;
using VkStructureType = Silk.NET.Vulkan.StructureType;
using XrExtensionProperties = Silk.NET.OpenXR.ExtensionProperties;
using XrInstanceCreateInfo = Silk.NET.OpenXR.InstanceCreateInfo;
using XrApplicationInfo = Silk.NET.OpenXR.ApplicationInfo;
using XrResult = Silk.NET.OpenXR.Result;
using VkResult = Silk.NET.Vulkan.Result;

namespace KikitanTranslator.Overlay.Linux;

internal sealed class AnchorState
{
    public FeedFrame? Frame;
    public FeedPipeAnchorConfig? Config;
    public (double X, double Y, double Z) Position;
    public DateTime HideAt = DateTime.MaxValue;
    public float BaseAlpha = 0.85f;
    public int Version;
    public bool Enabled;

    public bool VisibleNow =>
        Enabled && Frame != null && Config != null && DateTime.Now < HideAt;

    public float AlphaFactor
    {
        get
        {
            if (Config is not { FadeoutDurationSec: > 0 } || HideAt == DateTime.MaxValue)
                return BaseAlpha;
            var fadeStart = HideAt.AddSeconds(-Config.FadeoutDurationSec);
            var now = DateTime.Now;
            if (now < fadeStart) return BaseAlpha;
            double t = (now - fadeStart).TotalSeconds / Config.FadeoutDurationSec;
            return BaseAlpha * (float)Math.Max(0, 1 - t);
        }
    }
}

internal sealed unsafe class OpenXrOverlay : IDisposable
{
    private XR? _xr;
    private Vk? _vk;
    private XrInstance _instance;
    private ulong _systemId;
    private Session _session;
    private bool _sessionRunning;
    private bool _sessionBegun;
    private bool _submittedOverlay;
    private Space _viewSpace;
    private ActionSet _actionSet;
    private Silk.NET.OpenXR.Action _gripAction;
    private readonly Space[] _handSpaces = new Space[2];
    private DateTime _nextRetry = DateTime.MinValue;
    private bool _loggedUnavailable;

    private Silk.NET.Vulkan.Instance _vkInstance;
    private PhysicalDevice _physicalDevice;
    private Device _device;
    private Queue _queue;
    private uint _queueFamily;
    private CommandPool _commandPool;
    private CommandBuffer _commandBuffer;
    private Fence _fence;
    private long _swapchainFormat;
    private bool _swapchainBgra;

    private sealed class AnchorSwapchain
    {
        public Swapchain Handle;
        public int Width, Height;
        public ulong[] Images = [];
        public int[] UploadedVersion = [];
        public float[] UploadedAlpha = [];
        public VkBuffer Staging;
        public DeviceMemory StagingMemory;
        public ulong StagingSize;
    }

    private readonly AnchorSwapchain?[] _swapchains = new AnchorSwapchain?[3];

    // Extension entry points (XR_KHR_vulkan_enable2), resolved via
    // xrGetInstanceProcAddr after instance creation.
    private delegate* unmanaged[Cdecl]<XrInstance, ulong, GraphicsRequirementsVulkan2KHR*, XrResult> _getRequirements;
    private delegate* unmanaged[Cdecl]<XrInstance, VulkanInstanceCreateInfoKHR*, IntPtr*, int*, XrResult> _createVkInstance;
    private delegate* unmanaged[Cdecl]<XrInstance, VulkanGraphicsDeviceGetInfoKHR*, IntPtr*, XrResult> _getVkDevice;
    private delegate* unmanaged[Cdecl]<XrInstance, VulkanDeviceCreateInfoKHR*, IntPtr*, int*, XrResult> _createVkDevice;

    public bool SessionRunning => _sessionRunning;

    public void Tick(AnchorState[] anchors)
    {
        try
        {
            if (_session.Handle == 0)
            {
                if (DateTime.Now < _nextRetry) return;
                _nextRetry = DateTime.Now.AddSeconds(5);
                if (!TryCreate()) return;
            }
            PollEvents();
            if (_session.Handle == 0 || !_sessionBegun) return;
            RenderFrame(anchors);
        }
        catch (Exception e)
        {
            OverlayLog.Write($"OpenXR overlay tick failed, tearing down: {e.Message}");
            Teardown();
            _nextRetry = DateTime.Now.AddSeconds(5);
        }
    }

    private bool TryCreate()
    {
        try
        {
            _xr ??= XR.GetApi();
            _vk ??= Vk.GetApi();

            // Extensions first: no EXTX_overlay / vulkan_enable2, no
            // overlay session (e.g. SteamVR runtime active instead).
            var extensions = EnumerateExtensions();
            foreach (var required in new[] { "XR_KHR_vulkan_enable2", "XR_EXTX_overlay" })
            {
                if (!extensions.Contains(required))
                {
                    LogUnavailable($"OpenXR runtime lacks {required}; VR overlay unavailable.");
                    return false;
                }
            }

            var extNames = new[] { "XR_KHR_vulkan_enable2", "XR_EXTX_overlay" };
            var extPtrs = new byte*[extNames.Length];
            for (int i = 0; i < extNames.Length; i++)
                extPtrs[i] = (byte*)Marshal.StringToHGlobalAnsi(extNames[i]);
            try
            {
                fixed (byte** extArray = extPtrs)
                {
                    var appInfo = new XrApplicationInfo
                    {
                        ApplicationVersion = 1,
                        EngineVersion = 1,
                        ApiVersion = (1UL << 48) | (0UL << 32), // OpenXR 1.0
                    };
                    WriteFixed(appInfo.ApplicationName, FixedSize("ApplicationName"), "KikuVRCTan Overlay");
                    WriteFixed(appInfo.EngineName, FixedSize("EngineName"), "KikuVRCTan");
                    var createInfo = new XrInstanceCreateInfo
                    {
                        Type = XrStructureType.InstanceCreateInfo,
                        ApplicationInfo = appInfo,
                        EnabledExtensionCount = (uint)extPtrs.Length,
                        EnabledExtensionNames = extArray,
                    };
                    XrInstance instance;
                    Check(_xr.CreateInstance(&createInfo, &instance), "xrCreateInstance");
                    _instance = instance;
                }
            }
            finally
            {
                foreach (var p in extPtrs) Marshal.FreeHGlobal((IntPtr)p);
            }

            var systemInfo = new SystemGetInfo
            {
                Type = XrStructureType.SystemGetInfo,
                FormFactor = FormFactor.HeadMountedDisplay,
            };
            ulong systemId;
            var result = _xr.GetSystem(_instance, &systemInfo, &systemId);
            _systemId = systemId;
            if (result != XrResult.Success)
            {
                LogUnavailable($"No OpenXR HMD system ({result}); VR overlay unavailable.");
                Teardown();
                return false;
            }

            ResolveExtensionFunctions();
            CreateVulkan();
            CreateSession();
            CreateActionsAndSpaces();
            _loggedUnavailable = false;
            OverlayLog.Write("OpenXR overlay session created (WiVRn/Monado).");
            return true;
        }
        catch (Exception e)
        {
            LogUnavailable($"OpenXR overlay unavailable: {e.Message}");
            Teardown();
            return false;
        }
    }

    private void LogUnavailable(string message)
    {
        if (_loggedUnavailable) return;
        _loggedUnavailable = true;
        OverlayLog.Write(message);
    }

    private HashSet<string> EnumerateExtensions()
    {
        var names = new HashSet<string>();
        uint count = 0;
        byte* noLayer = null;
        _xr!.EnumerateInstanceExtensionProperties(noLayer, 0, &count, null);
        if (count == 0) return names;
        var props = new XrExtensionProperties[count];
        for (int i = 0; i < count; i++)
            props[i].Type = XrStructureType.ExtensionProperties;
        fixed (XrExtensionProperties* p = props)
            _xr.EnumerateInstanceExtensionProperties(noLayer, count, &count, p);
        foreach (var prop in props)
            names.Add(ReadFixed(prop.ExtensionName, 128));
        return names;
    }

    private void ResolveExtensionFunctions()
    {
        _getRequirements = (delegate* unmanaged[Cdecl]<XrInstance, ulong, GraphicsRequirementsVulkan2KHR*, XrResult>)
            GetProc("xrGetVulkanGraphicsRequirements2KHR");
        _createVkInstance = (delegate* unmanaged[Cdecl]<XrInstance, VulkanInstanceCreateInfoKHR*, IntPtr*, int*, XrResult>)
            GetProc("xrCreateVulkanInstanceKHR");
        _getVkDevice = (delegate* unmanaged[Cdecl]<XrInstance, VulkanGraphicsDeviceGetInfoKHR*, IntPtr*, XrResult>)
            GetProc("xrGetVulkanGraphicsDevice2KHR");
        _createVkDevice = (delegate* unmanaged[Cdecl]<XrInstance, VulkanDeviceCreateInfoKHR*, IntPtr*, int*, XrResult>)
            GetProc("xrCreateVulkanDeviceKHR");
    }

    private IntPtr GetProc(string name)
    {
        var namePtr = Marshal.StringToHGlobalAnsi(name);
        try
        {
            PfnVoidFunction fn;
            Check(_xr!.GetInstanceProcAddr(_instance, (byte*)namePtr, &fn), $"xrGetInstanceProcAddr({name})");
            return (IntPtr)fn.Handle;
        }
        finally { Marshal.FreeHGlobal(namePtr); }
    }

    private static IntPtr VulkanProcAddr =>
        NativeLibrary.GetExport(NativeLibrary.Load("libvulkan.so.1"), "vkGetInstanceProcAddr");

    private void CreateVulkan()
    {
        var requirements = new GraphicsRequirementsVulkan2KHR
        {
            // Vulkan2 aliases the original Vulkan tags in OpenXR. Silk.NET
            // 2.23 assigns different values to the aliases, which WiVRn rejects.
            Type = XrStructureType.GraphicsRequirementsVulkanKhr,
        };
        Check(_getRequirements(_instance, _systemId, &requirements),
            "xrGetVulkanGraphicsRequirements2KHR");

        var appName = Marshal.StringToHGlobalAnsi("KikuVRCTan Overlay");
        try
        {
            var vkAppInfo = new Silk.NET.Vulkan.ApplicationInfo
            {
                SType = VkStructureType.ApplicationInfo,
                PApplicationName = (byte*)appName,
                ApplicationVersion = 1,
                ApiVersion = Vk.Version11,
            };
            var vkCreateInfo = new Silk.NET.Vulkan.InstanceCreateInfo
            {
                SType = VkStructureType.InstanceCreateInfo,
                PApplicationInfo = &vkAppInfo,
            };
            var createInfo = new VulkanInstanceCreateInfoKHR
            {
                Type = XrStructureType.VulkanInstanceCreateInfoKhr,
                SystemId = _systemId,
                PfnGetInstanceProcAddr = new PfnVoidFunction((delegate* unmanaged[Cdecl]<void>)VulkanProcAddr),
                VulkanCreateInfo = &vkCreateInfo,
            };
            IntPtr vkInstance;
            int vkResult;
            Check(_createVkInstance(_instance, &createInfo, &vkInstance, &vkResult),
                "xrCreateVulkanInstanceKHR");
            if (vkResult != 0)
                throw new InvalidOperationException($"vkCreateInstance failed: {(VkResult)vkResult}");
            _vkInstance = new Silk.NET.Vulkan.Instance(vkInstance);
        }
        finally { Marshal.FreeHGlobal(appName); }

        // Preferred physical device from the runtime; fall back to the
        // first enumerated device with a graphics queue.
        IntPtr physical = IntPtr.Zero;
        var getInfo = new VulkanGraphicsDeviceGetInfoKHR
        {
            Type = XrStructureType.VulkanGraphicsDeviceGetInfoKhr,
            SystemId = _systemId,
            VulkanInstance = new VkHandle(_vkInstance.Handle),
        };
        if (_getVkDevice(_instance, &getInfo, &physical) != XrResult.Success)
            physical = IntPtr.Zero;

        var devices = EnumeratePhysicalDevices();
        if (physical != IntPtr.Zero)
        {
            var preferred = physical;
            devices = devices.OrderByDescending(d => d.Handle == preferred).ToList();
        }
        foreach (var device in devices)
        {
            var family = FindGraphicsQueueFamily(device);
            if (family == null) continue;
            _physicalDevice = device;
            _queueFamily = family.Value;
            break;
        }
        if (_physicalDevice.Handle == IntPtr.Zero)
            throw new InvalidOperationException("No Vulkan physical device with a graphics queue.");

        float priority = 1f;
        var queueInfo = new DeviceQueueCreateInfo
        {
            SType = VkStructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = _queueFamily,
            QueueCount = 1,
            PQueuePriorities = &priority,
        };
        var deviceCreateInfo = new DeviceCreateInfo
        {
            SType = VkStructureType.DeviceCreateInfo,
            QueueCreateInfoCount = 1,
            PQueueCreateInfos = &queueInfo,
        };
        var xrDeviceInfo = new VulkanDeviceCreateInfoKHR
        {
            Type = XrStructureType.VulkanDeviceCreateInfoKhr,
            SystemId = _systemId,
            PfnGetInstanceProcAddr = new PfnVoidFunction((delegate* unmanaged[Cdecl]<void>)VulkanProcAddr),
            VulkanPhysicalDevice = new VkHandle(_physicalDevice.Handle),
            VulkanCreateInfo = &deviceCreateInfo,
        };
        IntPtr vkDevice;
        int deviceResult;
        Check(_createVkDevice(_instance, &xrDeviceInfo, &vkDevice, &deviceResult),
            "xrCreateVulkanDeviceKHR");
        if (deviceResult != 0)
            throw new InvalidOperationException($"vkCreateDevice failed: {(VkResult)deviceResult}");
        _device = new Device(vkDevice);
        _vk!.GetDeviceQueue(_device, _queueFamily, 0, out _queue);

        var poolInfo = new CommandPoolCreateInfo
        {
            SType = VkStructureType.CommandPoolCreateInfo,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
            QueueFamilyIndex = _queueFamily,
        };
        CheckVk(_vk.CreateCommandPool(_device, &poolInfo, null, out _commandPool), "vkCreateCommandPool");
        var allocInfo = new CommandBufferAllocateInfo
        {
            SType = VkStructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        CheckVk(_vk.AllocateCommandBuffers(_device, &allocInfo, out _commandBuffer),
            "vkAllocateCommandBuffers");
        var fenceInfo = new FenceCreateInfo
        {
            SType = VkStructureType.FenceCreateInfo,
        };
        CheckVk(_vk.CreateFence(_device, &fenceInfo, null, out _fence), "vkCreateFence");
    }

    private List<PhysicalDevice> EnumeratePhysicalDevices()
    {
        uint count = 0;
        _vk!.EnumeratePhysicalDevices(_vkInstance, &count, null);
        var devices = new PhysicalDevice[count];
        fixed (PhysicalDevice* p = devices)
            _vk.EnumeratePhysicalDevices(_vkInstance, &count, p);
        return devices.ToList();
    }

    private uint? FindGraphicsQueueFamily(PhysicalDevice device)
    {
        uint count = 0;
        _vk!.GetPhysicalDeviceQueueFamilyProperties(device, &count, null);
        var families = new QueueFamilyProperties[count];
        fixed (QueueFamilyProperties* p = families)
            _vk.GetPhysicalDeviceQueueFamilyProperties(device, &count, p);
        for (uint i = 0; i < count; i++)
            if ((families[i].QueueFlags & QueueFlags.GraphicsBit) != 0)
                return i;
        return null;
    }

    private void CreateSession()
    {
        var binding = new GraphicsBindingVulkan2KHR
        {
            Type = XrStructureType.GraphicsBindingVulkanKhr,
            Instance = new VkHandle(_vkInstance.Handle),
            PhysicalDevice = new VkHandle(_physicalDevice.Handle),
            Device = new VkHandle(_device.Handle),
            QueueFamilyIndex = _queueFamily,
            QueueIndex = 0,
        };
        var overlayInfo = new SessionCreateInfoOverlayEXTX
        {
            Type = XrStructureType.SessionCreateInfoOverlayExtx,
            Next = &binding,
            // Monado composites sessions in ascending order. WayVR uses 5
            // for its entire session, including the opaque lobby skybox.
            SessionLayersPlacement = 10,
        };
        var sessionInfo = new SessionCreateInfo
        {
            Type = XrStructureType.SessionCreateInfo,
            Next = &overlayInfo,
            SystemId = _systemId,
        };
        Session session;
        Check(_xr!.CreateSession(_instance, &sessionInfo, &session), "xrCreateSession");
        _session = session;

        // Swapchain format: prefer sRGB RGBA, then UNORM, then BGRA.
        uint count = 0;
        _xr.EnumerateSwapchainFormats(_session, 0, &count, null);
        var formats = new long[count];
        fixed (long* p = formats)
            _xr.EnumerateSwapchainFormats(_session, count, &count, p);
        foreach (var (format, bgra) in new[] { (43L, false), (37L, false), (50L, true), (44L, true) })
        {
            if (!formats.Contains(format)) continue;
            _swapchainFormat = format;
            _swapchainBgra = bgra;
            break;
        }
        if (_swapchainFormat == 0)
            throw new InvalidOperationException(
                $"No RGBA/BGRA swapchain format offered ({string.Join(",", formats)}).");
    }

    private void CreateActionsAndSpaces()
    {
        var viewInfo = new ReferenceSpaceCreateInfo
        {
            Type = XrStructureType.ReferenceSpaceCreateInfo,
            ReferenceSpaceType = ReferenceSpaceType.View,
            PoseInReferenceSpace = IdentityPose(),
        };
        Space viewSpace;
        Check(_xr!.CreateReferenceSpace(_session, &viewInfo, &viewSpace),
            "xrCreateReferenceSpace(VIEW)");
        _viewSpace = viewSpace;

        var setInfo = new ActionSetCreateInfo
        {
            Type = XrStructureType.ActionSetCreateInfo,
            Priority = 0,
        };
        WriteFixed(setInfo.ActionSetName, FixedSize("ActionSetName"), "overlay");
        WriteFixed(setInfo.LocalizedActionSetName, FixedSize("LocalizedActionSetName"), "Overlay");
        ActionSet actionSet;
        Check(_xr.CreateActionSet(_instance, &setInfo, &actionSet), "xrCreateActionSet");
        _actionSet = actionSet;

        var subactionPaths = new[]
        {
            PathOf("/user/hand/left"),
            PathOf("/user/hand/right"),
        };
        fixed (ulong* paths = subactionPaths)
        {
            var actionInfo = new ActionCreateInfo
            {
                Type = XrStructureType.ActionCreateInfo,
                ActionType = ActionType.PoseInput,
                CountSubactionPaths = 2,
                SubactionPaths = paths,
            };
            WriteFixed(actionInfo.ActionName, FixedSize("ActionName"), "grip_pose");
            WriteFixed(actionInfo.LocalizedActionName, FixedSize("LocalizedActionName"), "Grip Pose");
            Silk.NET.OpenXR.Action gripAction;
            Check(_xr.CreateAction(_actionSet, &actionInfo, &gripAction), "xrCreateAction");
            _gripAction = gripAction;
        }

        // Grip pose bindings; simple_controller is the baseline every
        // runtime maps, the others cover Quest/Index controllers.
        foreach (var profile in new[]
        {
            "/interaction_profiles/khr/simple_controller",
            "/interaction_profiles/oculus/touch_controller",
            "/interaction_profiles/valve/index_controller",
        })
        {
            var bindings = new[]
            {
                new ActionSuggestedBinding
                {
                    Action = _gripAction,
                    Binding = PathOf("/user/hand/left/input/grip/pose"),
                },
                new ActionSuggestedBinding
                {
                    Action = _gripAction,
                    Binding = PathOf("/user/hand/right/input/grip/pose"),
                },
            };
            fixed (ActionSuggestedBinding* b = bindings)
            {
                var suggest = new InteractionProfileSuggestedBinding
                {
                    Type = XrStructureType.InteractionProfileSuggestedBinding,
                    InteractionProfile = PathOf(profile),
                    CountSuggestedBindings = 2,
                    SuggestedBindings = b,
                };
                // Unsupported profile on this runtime is fine.
                _xr.SuggestInteractionProfileBinding(_instance, &suggest);
            }
        }

        var attachSet = _actionSet;
        var attach = new SessionActionSetsAttachInfo
        {
            Type = XrStructureType.SessionActionSetsAttachInfo,
            CountActionSets = 1,
            ActionSets = &attachSet,
        };
        Check(_xr.AttachSessionActionSets(_session, &attach), "xrAttachSessionActionSets");

        for (int hand = 0; hand < 2; hand++)
        {
            var spaceInfo = new ActionSpaceCreateInfo
            {
                Type = XrStructureType.ActionSpaceCreateInfo,
                Action = _gripAction,
                SubactionPath = subactionPaths[hand],
                PoseInActionSpace = IdentityPose(),
            };
            Space handSpace;
            Check(_xr.CreateActionSpace(_session, &spaceInfo, &handSpace),
                "xrCreateActionSpace(grip)");
            _handSpaces[hand] = handSpace;
        }
    }

    private ulong PathOf(string path)
    {
        var ptr = Marshal.StringToHGlobalAnsi(path);
        try
        {
            ulong result;
            Check(_xr!.StringToPath(_instance, (byte*)ptr, &result), $"xrStringToPath({path})");
            return result;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private void PollEvents()
    {
        while (true)
        {
            var buffer = new EventDataBuffer { Type = XrStructureType.EventDataBuffer };
            var result = _xr!.PollEvent(_instance, &buffer);
            if (result == XrResult.EventUnavailable) return;
            if (result != XrResult.Success)
            {
                Teardown();
                return;
            }
            if (buffer.Type != XrStructureType.EventDataSessionStateChanged) continue;
            var changed = *(EventDataSessionStateChanged*)&buffer;
            switch (changed.State)
            {
                case SessionState.Ready:
                    var begin = new SessionBeginInfo
                    {
                        Type = XrStructureType.SessionBeginInfo,
                        PrimaryViewConfigurationType = ViewConfigurationType.PrimaryStereo,
                    };
                    Check(_xr.BeginSession(_session, &begin), "xrBeginSession");
                    _sessionBegun = true;
                    _sessionRunning = true;
                    break;
                case SessionState.Stopping:
                    _xr.EndSession(_session);
                    _sessionBegun = false;
                    _sessionRunning = false;
                    break;
                case SessionState.Exiting:
                case SessionState.LossPending:
                    OverlayLog.Write("OpenXR session lost; VR overlay will retry.");
                    Teardown();
                    return;
            }
        }
    }

    private void RenderFrame(AnchorState[] anchors)
    {
        var waitInfo = new FrameWaitInfo { Type = XrStructureType.FrameWaitInfo };
        var frameState = new FrameState { Type = XrStructureType.FrameState };
        Check(_xr!.WaitFrame(_session, &waitInfo, &frameState), "xrWaitFrame");
        var beginInfo = new FrameBeginInfo { Type = XrStructureType.FrameBeginInfo };
        Check(_xr.BeginFrame(_session, &beginInfo), "xrBeginFrame");

        var layers = new List<CompositionLayerQuad>();
        if (frameState.ShouldRender != 0)
        {
            SyncActions();
            for (int anchor = 0; anchor < 3; anchor++)
            {
                var state = anchors[anchor];
                if (!state.VisibleNow) continue;
                try
                {
                    var layer = BuildLayer(anchor, state);
                    if (layer != null) layers.Add(layer.Value);
                }
                catch (Exception e)
                {
                    OverlayLog.Write($"VR anchor {anchor} failed: {e.Message}");
                }
            }
        }

        var layerPtrs = new CompositionLayerBaseHeader*[layers.Count];
        var pinned = layers.ToArray();
        fixed (CompositionLayerQuad* quadPtr = pinned)
        {
            for (int i = 0; i < pinned.Length; i++)
                layerPtrs[i] = (CompositionLayerBaseHeader*)&quadPtr[i];
            fixed (CompositionLayerBaseHeader** ptrArray = layerPtrs)
            {
                var endInfo = new FrameEndInfo
                {
                    Type = XrStructureType.FrameEndInfo,
                    DisplayTime = frameState.PredictedDisplayTime,
                    EnvironmentBlendMode = EnvironmentBlendMode.AlphaBlend,
                    LayerCount = (uint)pinned.Length,
                    Layers = pinned.Length > 0 ? ptrArray : null,
                };
                Check(_xr.EndFrame(_session, &endInfo), "xrEndFrame");
                if (!_submittedOverlay && pinned.Length > 0)
                {
                    _submittedOverlay = true;
                    OverlayLog.Write($"First OpenXR overlay frame submitted; layers: {pinned.Length}.");
                }
            }
        }
    }

    private void SyncActions()
    {
        var active = new ActiveActionSet { ActionSet = _actionSet };
        var sync = new ActionsSyncInfo
        {
            Type = XrStructureType.ActionsSyncInfo,
            CountActiveActionSets = 1,
            ActiveActionSets = &active,
        };
        _xr!.SyncAction(_session, &sync);
    }

    private CompositionLayerQuad? BuildLayer(int anchor, AnchorState state)
    {
        var frame = state.Frame!;
        var config = state.Config!;
        var swapchain = EnsureSwapchain(anchor, frame.Width, frame.Height);

        var acquireInfo = new SwapchainImageAcquireInfo
        {
            Type = XrStructureType.SwapchainImageAcquireInfo,
        };
        uint index;
        Check(_xr!.AcquireSwapchainImage(swapchain.Handle, &acquireInfo, &index),
            "xrAcquireSwapchainImage");
        var waitInfo = new SwapchainImageWaitInfo
        {
            Type = XrStructureType.SwapchainImageWaitInfo,
            Timeout = long.MaxValue,
        };
        Check(_xr.WaitSwapchainImage(swapchain.Handle, &waitInfo), "xrWaitSwapchainImage");

        float alpha = state.AlphaFactor;
        if (swapchain.UploadedVersion[index] != state.Version
            || Math.Abs(swapchain.UploadedAlpha[index] - alpha) > 0.005f)
        {
            Upload(swapchain, frame, alpha, swapchain.Images[index]);
            swapchain.UploadedVersion[index] = state.Version;
            swapchain.UploadedAlpha[index] = alpha;
        }

        var releaseInfo = new SwapchainImageReleaseInfo
        {
            Type = XrStructureType.SwapchainImageReleaseInfo,
        };
        Check(_xr.ReleaseSwapchainImage(swapchain.Handle, &releaseInfo),
            "xrReleaseSwapchainImage");

        // Physical size: shrink with content like Windows.
        float frac = config.MaxWidthPx > 0
            ? Math.Clamp((float)frame.Width / config.MaxWidthPx, 0f, 1f)
            : 1f;
        float widthM = Math.Clamp(config.WidthCm / 100f * frac, 0.2f, 3f);
        float heightM = widthM * frame.Height / frame.Width;

        return new CompositionLayerQuad
        {
            Type = XrStructureType.CompositionLayerQuad,
            LayerFlags = CompositionLayerFlags.BlendTextureSourceAlphaBit,
            Space = anchor == 0 ? _viewSpace : _handSpaces[anchor - 1],
            EyeVisibility = EyeVisibility.Both,
            SubImage = new SwapchainSubImage
            {
                Swapchain = swapchain.Handle,
                ImageRect = new Rect2Di
                {
                    Offset = new Offset2Di(),
                    Extent = new Extent2Di { Width = frame.Width, Height = frame.Height },
                },
            },
            Pose = PoseFor(anchor, state),
            Size = new Extent2Df { Width = widthM, Height = heightM },
        };
    }

    // FORK: same presets as OpenVROverlay. HMD: 1.5m ahead, 0.55m
    // down in VIEW space (+y up, -z forward). Hands: VRCT wrist tilt
    // (translation ∓0.093,-0.031,0.31; Euler -65,±165,±115, R=Rz*Ry*Rx)
    // in grip space — OpenXR grip axes differ from OpenVR's, so the
    // exact tilt needs target-machine confirmation.
    private static Posef PoseFor(int anchor, AnchorState state)
    {
        float x = 0f, y = -0.55f, z = -1.5f;
        float rotX = 0f, rotY = 0f, rotZ = 0f;
        if (anchor == 1 || anchor == 2)
        {
            float side = anchor == 1 ? 1f : -1f;
            x = -0.093f * side;
            y = -0.031f;
            z = 0.31f;
            rotX = -65f;
            rotY = 165f * side;
            rotZ = 115f * side;
        }
        x += (float)state.Position.X;
        y += (float)state.Position.Y;
        z += (float)state.Position.Z;
        return new Posef
        {
            Orientation = EulerToQuaternion(rotX, rotY, rotZ),
            Position = new Vector3f { X = x, Y = y, Z = z },
        };
    }

    // R = Rz*Ry*Rx as a quaternion: q = qz * qy * qx.
    private static Quaternionf EulerToQuaternion(float degX, float degY, float degZ)
    {
        static Quaternionf Axis(float deg, float x, float y, float z)
        {
            double half = deg * Math.PI / 360;
            float s = (float)Math.Sin(half);
            return new Quaternionf { X = x * s, Y = y * s, Z = z * s, W = (float)Math.Cos(half) };
        }
        static Quaternionf Mul(Quaternionf a, Quaternionf b) => new()
        {
            X = a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            Y = a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            Z = a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
            W = a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z,
        };
        return Mul(Axis(degZ, 0, 0, 1), Mul(Axis(degY, 0, 1, 0), Axis(degX, 1, 0, 0)));
    }

    private AnchorSwapchain EnsureSwapchain(int anchor, int width, int height)
    {
        var existing = _swapchains[anchor];
        if (existing != null && existing.Width == width && existing.Height == height)
            return existing;
        if (existing != null) DestroySwapchain(existing);

        var createInfo = new SwapchainCreateInfo
        {
            Type = XrStructureType.SwapchainCreateInfo,
            UsageFlags = SwapchainUsageFlags.ColorAttachmentBit
                | SwapchainUsageFlags.TransferDstBit
                | SwapchainUsageFlags.SampledBit,
            Format = _swapchainFormat,
            SampleCount = 1,
            Width = (uint)width,
            Height = (uint)height,
            FaceCount = 1,
            ArraySize = 1,
            MipCount = 1,
        };
        Swapchain handle;
        Check(_xr!.CreateSwapchain(_session, &createInfo, &handle), "xrCreateSwapchain");

        uint count = 0;
        _xr.EnumerateSwapchainImages(handle, 0, &count, null);
        var images = new SwapchainImageVulkan2KHR[count];
        for (int i = 0; i < count; i++)
            images[i].Type = XrStructureType.SwapchainImageVulkanKhr;
        fixed (SwapchainImageVulkan2KHR* p = images)
            Check(_xr.EnumerateSwapchainImages(handle, count, &count,
                (SwapchainImageBaseHeader*)p), "xrEnumerateSwapchainImages");

        var swapchain = new AnchorSwapchain
        {
            Handle = handle,
            Width = width,
            Height = height,
            Images = images.Select(i => i.Image).ToArray(),
            UploadedVersion = new int[count],
            UploadedAlpha = new float[count],
        };
        _swapchains[anchor] = swapchain;
        return swapchain;
    }

    private void DestroySwapchain(AnchorSwapchain swapchain)
    {
        if (swapchain.Staging.Handle != 0)
        {
            _vk!.DestroyBuffer(_device, swapchain.Staging, null);
            _vk.FreeMemory(_device, swapchain.StagingMemory, null);
        }
        _xr!.DestroySwapchain(swapchain.Handle);
    }

    // FORK: premultiply straight RGBA by opacity*fade into the staging
    // buffer (BGRA swap when the swapchain format needs it), copy to
    // the swapchain image, leave it COLOR_ATTACHMENT_OPTIMAL.
    private void Upload(AnchorSwapchain swapchain, FeedFrame frame, float alpha, ulong image)
    {
        ulong size = (ulong)frame.Pixels.Length;
        if (swapchain.StagingSize < size)
        {
            if (swapchain.Staging.Handle != 0)
            {
                _vk!.DestroyBuffer(_device, swapchain.Staging, null);
                _vk.FreeMemory(_device, swapchain.StagingMemory, null);
            }
            var bufferInfo = new BufferCreateInfo
            {
                SType = VkStructureType.BufferCreateInfo,
                Size = size,
                Usage = BufferUsageFlags.TransferSrcBit,
                SharingMode = SharingMode.Exclusive,
            };
            CheckVk(_vk!.CreateBuffer(_device, &bufferInfo, null, out swapchain.Staging),
                "vkCreateBuffer(staging)");
            _vk.GetBufferMemoryRequirements(_device, swapchain.Staging, out var requirements);
            var allocInfo = new MemoryAllocateInfo
            {
                SType = VkStructureType.MemoryAllocateInfo,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = FindMemoryType(requirements.MemoryTypeBits,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit),
            };
            CheckVk(_vk.AllocateMemory(_device, &allocInfo, null, out swapchain.StagingMemory),
                "vkAllocateMemory(staging)");
            CheckVk(_vk.BindBufferMemory(_device, swapchain.Staging, swapchain.StagingMemory, 0),
                "vkBindBufferMemory(staging)");
            swapchain.StagingSize = size;
        }

        void* mapped;
        CheckVk(_vk!.MapMemory(_device, swapchain.StagingMemory, 0, size, 0, &mapped),
            "vkMapMemory(staging)");
        var dst = new Span<byte>(mapped, frame.Pixels.Length);
        var src = frame.Pixels;
        for (int i = 0; i < src.Length; i += 4)
        {
            float a = src[i + 3] / 255f * alpha;
            byte r = (byte)(src[i] * a);
            byte g = (byte)(src[i + 1] * a);
            byte b = (byte)(src[i + 2] * a);
            dst[i] = _swapchainBgra ? b : r;
            dst[i + 1] = g;
            dst[i + 2] = _swapchainBgra ? r : b;
            dst[i + 3] = (byte)(a * 255);
        }
        _vk.UnmapMemory(_device, swapchain.StagingMemory);

        var beginInfo = new CommandBufferBeginInfo
        {
            SType = VkStructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
        };
        CheckVk(_vk.BeginCommandBuffer(_commandBuffer, &beginInfo), "vkBeginCommandBuffer");
        Barrier(image, ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
            AccessFlags.None, AccessFlags.TransferWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit);
        var copy = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers
            {
                AspectMask = ImageAspectFlags.ColorBit,
                LayerCount = 1,
            },
            ImageExtent = new Extent3D
            {
                Width = (uint)frame.Width,
                Height = (uint)frame.Height,
                Depth = 1,
            },
        };
        _vk.CmdCopyBufferToImage(_commandBuffer, swapchain.Staging,
            new Image(image), ImageLayout.TransferDstOptimal, 1, &copy);
        Barrier(image, ImageLayout.TransferDstOptimal, ImageLayout.ColorAttachmentOptimal,
            AccessFlags.TransferWriteBit, AccessFlags.ColorAttachmentReadBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit);
        CheckVk(_vk.EndCommandBuffer(_commandBuffer), "vkEndCommandBuffer");

        var commandBuffer = _commandBuffer;
        var submit = new SubmitInfo
        {
            SType = VkStructureType.SubmitInfo,
            CommandBufferCount = 1,
            PCommandBuffers = &commandBuffer,
        };
        CheckVk(_vk.QueueSubmit(_queue, 1, &submit, _fence), "vkQueueSubmit");
        var fence = _fence;
        CheckVk(_vk.WaitForFences(_device, 1, &fence, true, ulong.MaxValue), "vkWaitForFences");
        CheckVk(_vk.ResetFences(_device, 1, &fence), "vkResetFences");
    }

    private void Barrier(ulong image, ImageLayout oldLayout, ImageLayout newLayout,
        AccessFlags srcAccess, AccessFlags dstAccess,
        PipelineStageFlags srcStage, PipelineStageFlags dstStage)
    {
        var barrier = new ImageMemoryBarrier
        {
            SType = VkStructureType.ImageMemoryBarrier,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = new Image(image),
            SubresourceRange = new ImageSubresourceRange
            {
                AspectMask = ImageAspectFlags.ColorBit,
                LevelCount = 1,
                LayerCount = 1,
            },
        };
        _vk!.CmdPipelineBarrier(_commandBuffer, srcStage, dstStage, 0,
            0, null, 0, null, 1, &barrier);
    }

    private uint FindMemoryType(uint typeBits, MemoryPropertyFlags properties)
    {
        _vk!.GetPhysicalDeviceMemoryProperties(_physicalDevice, out var props);
        for (uint i = 0; i < props.MemoryTypeCount; i++)
        {
            if ((typeBits & (1u << (int)i)) != 0
                && (props.MemoryTypes[(int)i].PropertyFlags & properties) == properties)
                return i;
        }
        throw new InvalidOperationException("No host-visible Vulkan memory type.");
    }

    private void Teardown()
    {
        try
        {
            for (int i = 0; i < 3; i++)
            {
                if (_swapchains[i] != null) DestroySwapchain(_swapchains[i]!);
                _swapchains[i] = null;
            }
            if (_viewSpace.Handle != 0) _xr?.DestroySpace(_viewSpace);
            foreach (var space in _handSpaces)
                if (space.Handle != 0) _xr?.DestroySpace(space);
            if (_gripAction.Handle != 0) _xr?.DestroyAction(_gripAction);
            if (_actionSet.Handle != 0) _xr?.DestroyActionSet(_actionSet);
            if (_session.Handle != 0) _xr?.DestroySession(_session);
            if (_fence.Handle != 0) _vk?.DestroyFence(_device, _fence, null);
            if (_commandPool.Handle != 0) _vk?.DestroyCommandPool(_device, _commandPool, null);
            if (_device.Handle != IntPtr.Zero) _vk?.DestroyDevice(_device, null);
            if (_vkInstance.Handle != IntPtr.Zero) _vk?.DestroyInstance(_vkInstance, null);
            if (_instance.Handle != 0) _xr?.DestroyInstance(_instance);
        }
        catch { /* best-effort; session usually already dead */ }
        _instance = default;
        _session = default;
        _viewSpace = default;
        _handSpaces[0] = _handSpaces[1] = default;
        _gripAction = default;
        _actionSet = default;
        _device = default;
        _vkInstance = default;
        _physicalDevice = default;
        _commandPool = default;
        _fence = default;
        _sessionBegun = false;
        _sessionRunning = false;
        _submittedOverlay = false;
        _swapchainFormat = 0;
    }

    public void Dispose() => Teardown();

    private static Posef IdentityPose() => new()
    {
        Orientation = new Quaternionf { W = 1 },
        Position = new Vector3f(),
    };

    private static void Check(XrResult result, string what)
    {
        if (result != XrResult.Success)
            throw new InvalidOperationException($"{what} failed: {result}");
    }

    private static void CheckVk(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"{what} failed: {result}");
    }

    // XR fixed-buffer sizes (XR_MAX_*_SIZE).
    private static int FixedSize(string field) => field switch
    {
        "ActionSetName" or "ActionName" => 64,
        _ => 128,
    };

    private static void WriteFixed(void* ptr, int size, string value)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(value);
        var span = new Span<byte>(ptr, size);
        span.Clear();
        bytes.AsSpan(0, Math.Min(bytes.Length, size - 1)).CopyTo(span);
    }

    private static string ReadFixed(void* ptr, int size)
    {
        var span = new ReadOnlySpan<byte>(ptr, size);
        int end = span.IndexOf((byte)0);
        return System.Text.Encoding.ASCII.GetString(end < 0 ? span : span[..end]);
    }
}
