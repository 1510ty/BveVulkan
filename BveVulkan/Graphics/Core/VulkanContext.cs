
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using System;
using System.Runtime.InteropServices;
using System.Text;
using Silk.NET.Core;

namespace BveVulkan.Graphics.Core
{
    public sealed unsafe class VulkanContext : IDisposable
    {
        // VK_MAKE_API_VERSION(0, 1, 4, 0)
        private const uint VulkanApiVersion14 =
            (1u << 22) | (4u << 12);

        private Vk _vk;

        private Instance _instance;
        private SurfaceKHR _surface;
        private PhysicalDevice _physicalDevice;
        private Device _device;

        private Queue _graphicsQueue;
        private Queue _presentQueue;

        private KhrSurface _surfaceApi;
        private KhrWin32Surface _win32SurfaceApi;
        private KhrSwapchain _swapchainApi;

        private uint _graphicsQueueFamilyIndex;
        private uint _presentQueueFamilyIndex;

        private uint _loaderApiVersion;
        private uint _deviceApiVersion;

        private string _deviceName;

        private bool _instanceCreated;
        private bool _surfaceCreated;
        private bool _deviceCreated;
        private bool _initialized;
        private bool _disposed;

        public Vk Api => _vk;

        public Instance Instance => _instance;

        public SurfaceKHR Surface => _surface;

        public PhysicalDevice PhysicalDevice => _physicalDevice;

        public Device Device => _device;

        public Queue GraphicsQueue => _graphicsQueue;

        public Queue PresentQueue => _presentQueue;

        public KhrSurface SurfaceApi => _surfaceApi;

        public KhrSwapchain SwapchainApi => _swapchainApi;

        public uint GraphicsQueueFamilyIndex =>
            _graphicsQueueFamilyIndex;

        public uint PresentQueueFamilyIndex =>
            _presentQueueFamilyIndex;

        public uint DeviceApiVersion => _deviceApiVersion;

        public string DeviceName => _deviceName;

        public bool IsInitialized => _initialized;

        // =====================================================
        // Initialization
        // =====================================================

        public string Initialize(IntPtr hwnd)
        {
            if (_disposed)
                throw new ObjectDisposedException(
                    nameof(VulkanContext)
                );

            if (_initialized)
                throw new InvalidOperationException(
                    "VulkanContext is already initialized."
                );

            if (hwnd == IntPtr.Zero)
                throw new ArgumentException(
                    "Invalid HWND.",
                    nameof(hwnd)
                );

            try
            {
                // Load Vulkan API.
                _vk = Vk.GetApi();

                // Check Vulkan 1.4 loader support.
                CheckLoaderVersion();

                // Create instance.
                CreateInstance();

                // Create Win32 surface.
                CreateSurface(hwnd);

                // Select physical device and queue families.
                SelectPhysicalDevice();

                // Create logical device and queues.
                CreateLogicalDevice();

                _initialized = true;

                return BuildDiagnostics();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // =====================================================
        // Version
        // =====================================================

        
        private void CheckLoaderVersion()
        {
            uint loaderVersion = 0;

            Result result = _vk.EnumerateInstanceVersion(
                &loaderVersion
            );

            CheckResult(
                result,
                "vkEnumerateInstanceVersion"
            );

            _loaderApiVersion = loaderVersion;

            if (_loaderApiVersion < VulkanApiVersion14)
            {
                throw new NotSupportedException(
                    "Vulkan 1.4 Loader is required. " +
                    "Detected: " +
                    FormatVersion(_loaderApiVersion)
                );
            }
        }

        // =====================================================
        // Instance
        // =====================================================

        private void CreateInstance()
        {
            IntPtr appName = IntPtr.Zero;
            IntPtr engineName = IntPtr.Zero;
            IntPtr surfaceExtension = IntPtr.Zero;
            IntPtr win32Extension = IntPtr.Zero;

            try
            {
                appName = AllocateUtf8("BveVulkan");
                engineName = AllocateUtf8("BveVulkan Engine");

                surfaceExtension = AllocateUtf8(
                    KhrSurface.ExtensionName
                );

                win32Extension = AllocateUtf8(
                    KhrWin32Surface.ExtensionName
                );

                byte** extensions = stackalloc byte*[2];

                extensions[0] = (byte*)surfaceExtension;
                extensions[1] = (byte*)win32Extension;

                ApplicationInfo applicationInfo = new()
                {
                    SType = StructureType.ApplicationInfo,

                    PApplicationName = (byte*)appName,
                    ApplicationVersion = 1,

                    PEngineName = (byte*)engineName,
                    EngineVersion = 1,

                    ApiVersion = VulkanApiVersion14
                };

                InstanceCreateInfo createInfo = new()
                {
                    SType = StructureType.InstanceCreateInfo,

                    PApplicationInfo = &applicationInfo,

                    EnabledExtensionCount = 2,
                    PpEnabledExtensionNames = extensions
                };

                Result result = _vk.CreateInstance(
                    in createInfo,
                    null,
                    out _instance
                );

                CheckResult(
                    result,
                    "vkCreateInstance"
                );

                _instanceCreated = true;
            }
            finally
            {
                FreeUtf8(appName);
                FreeUtf8(engineName);
                FreeUtf8(surfaceExtension);
                FreeUtf8(win32Extension);
            }
        }

        // =====================================================
        // Win32 Surface
        // =====================================================

        private void CreateSurface(IntPtr hwnd)
        {
            if (!_vk.TryGetInstanceExtension<KhrSurface>(
                    _instance,
                    out _surfaceApi))
            {
                throw new NotSupportedException(
                    "VK_KHR_surface is unavailable."
                );
            }

            if (!_vk.TryGetInstanceExtension<KhrWin32Surface>(
                    _instance,
                    out _win32SurfaceApi))
            {
                throw new NotSupportedException(
                    "VK_KHR_win32_surface is unavailable."
                );
            }

            IntPtr hinstance = GetModuleHandle(null);

            if (hinstance == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    "GetModuleHandle failed."
                );
            }

            Win32SurfaceCreateInfoKHR createInfo = new()
            {
                SType =
                    StructureType.Win32SurfaceCreateInfoKhr,

                Hinstance = hinstance,
                Hwnd = hwnd
            };

            Result result =
                _win32SurfaceApi.CreateWin32Surface(
                    _instance,
                    in createInfo,
                    null,
                    out _surface
                );

            CheckResult(
                result,
                "vkCreateWin32SurfaceKHR"
            );

            _surfaceCreated = true;
        }

        // =====================================================
        // Physical Device
        // =====================================================

        private void SelectPhysicalDevice()
        {
            uint deviceCount = 0;

            CheckResult(
                _vk.EnumeratePhysicalDevices(
                    _instance,
                    ref deviceCount,
                    null
                ),
                "vkEnumeratePhysicalDevices"
            );

            if (deviceCount == 0)
            {
                throw new NotSupportedException(
                    "No Vulkan physical devices found."
                );
            }

            PhysicalDevice[] devices =
                new PhysicalDevice[checked((int)deviceCount)];

            fixed (PhysicalDevice* devicesPtr = devices)
            {
                CheckResult(
                    _vk.EnumeratePhysicalDevices(
                        _instance,
                        ref deviceCount,
                        devicesPtr
                    ),
                    "vkEnumeratePhysicalDevices"
                );
            }

            StringBuilder rejected = new StringBuilder();

            foreach (PhysicalDevice candidate in devices)
            {
                _vk.GetPhysicalDeviceProperties(
                    candidate,
                    out PhysicalDeviceProperties properties
                );

                string name = ReadDeviceName(properties);

                uint apiVersion = properties.ApiVersion;

                // Require Vulkan 1.4 on the physical device.
                if (apiVersion < VulkanApiVersion14)
                {
                    rejected.AppendLine(
                        $"{name}: Vulkan " +
                        $"{FormatVersion(apiVersion)}"
                    );

                    continue;
                }

                if (!FindQueueFamilies(
                        candidate,
                        out uint graphicsFamily,
                        out uint presentFamily))
                {
                    rejected.AppendLine(
                        $"{name}: No compatible queue families."
                    );

                    continue;
                }

                _physicalDevice = candidate;
                _deviceName = name;
                _deviceApiVersion = apiVersion;

                _graphicsQueueFamilyIndex = graphicsFamily;
                _presentQueueFamilyIndex = presentFamily;

                return;
            }

            throw new NotSupportedException(
                "No suitable Vulkan 1.4 GPU found.\n" +
                rejected
            );
        }

        // =====================================================
        // Queue Family Selection
        // =====================================================

        private bool FindQueueFamilies(
            PhysicalDevice physicalDevice,
            out uint graphicsFamily,
            out uint presentFamily)
        {
            graphicsFamily = uint.MaxValue;
            presentFamily = uint.MaxValue;

            uint familyCount = 0;

            _vk.GetPhysicalDeviceQueueFamilyProperties(
                physicalDevice,
                ref familyCount,
                null
            );

            if (familyCount == 0)
                return false;

            QueueFamilyProperties[] families =
                new QueueFamilyProperties[
                    checked((int)familyCount)
                ];

            fixed (QueueFamilyProperties* familiesPtr = families)
            {
                _vk.GetPhysicalDeviceQueueFamilyProperties(
                    physicalDevice,
                    ref familyCount,
                    familiesPtr
                );

                for (uint i = 0; i < familyCount; i++)
                {
                    QueueFamilyProperties family = familiesPtr[i];

                    bool hasGraphics =
                        family.QueueCount > 0 &&
                        (family.QueueFlags &
                         QueueFlags.GraphicsBit) ==
                        QueueFlags.GraphicsBit;

                    Result result =
                        _surfaceApi.GetPhysicalDeviceSurfaceSupport(
                            physicalDevice,
                            i,
                            _surface,
                            out Bool32 presentSupported
                        );

                    CheckResult(
                        result,
                        "vkGetPhysicalDeviceSurfaceSupportKHR"
                    );

                    bool hasPresent =
                        family.QueueCount > 0 &&
                        (bool)presentSupported;

                    if (hasGraphics &&
                        graphicsFamily == uint.MaxValue)
                    {
                        graphicsFamily = i;
                    }

                    if (hasPresent &&
                        presentFamily == uint.MaxValue)
                    {
                        presentFamily = i;
                    }

                    // Prefer a single family supporting both.
                    if (hasGraphics && hasPresent)
                    {
                        graphicsFamily = i;
                        presentFamily = i;
                        return true;
                    }
                }
            }

            return
                graphicsFamily != uint.MaxValue &&
                presentFamily != uint.MaxValue;
        }

        // =====================================================
        // Logical Device
        // =====================================================

        private void CreateLogicalDevice()
        {
            float queuePriority = 1.0f;

            DeviceQueueCreateInfo* queueInfos =
                stackalloc DeviceQueueCreateInfo[2];

            uint queueInfoCount;

            queueInfos[0] = new DeviceQueueCreateInfo
            {
                SType = StructureType.DeviceQueueCreateInfo,

                QueueFamilyIndex = _graphicsQueueFamilyIndex,
                QueueCount = 1,

                PQueuePriorities = &queuePriority
            };

            if (_graphicsQueueFamilyIndex !=
                _presentQueueFamilyIndex)
            {
                queueInfos[1] = new DeviceQueueCreateInfo
                {
                    SType = StructureType.DeviceQueueCreateInfo,

                    QueueFamilyIndex = _presentQueueFamilyIndex,
                    QueueCount = 1,

                    PQueuePriorities = &queuePriority
                };

                queueInfoCount = 2;
            }
            else
            {
                queueInfoCount = 1;
            }

            IntPtr swapchainExtension = AllocateUtf8(
                KhrSwapchain.ExtensionName
            );

            try
            {
                byte** deviceExtensions = stackalloc byte*[1];

                deviceExtensions[0] =
                    (byte*)swapchainExtension;

                DeviceCreateInfo createInfo = new()
                {
                    SType = StructureType.DeviceCreateInfo,

                    QueueCreateInfoCount = queueInfoCount,
                    PQueueCreateInfos = queueInfos,

                    EnabledExtensionCount = 1,
                    PpEnabledExtensionNames = deviceExtensions,

                    // No optional features are required yet.
                    PEnabledFeatures = null
                };

                Result result = _vk.CreateDevice(
                    _physicalDevice,
                    in createInfo,
                    null,
                    out _device
                );

                CheckResult(
                    result,
                    "vkCreateDevice"
                );

                _deviceCreated = true;
            }
            finally
            {
                FreeUtf8(swapchainExtension);
            }

            _vk.GetDeviceQueue(
                _device,
                _graphicsQueueFamilyIndex,
                0,
                out _graphicsQueue
            );

            _vk.GetDeviceQueue(
                _device,
                _presentQueueFamilyIndex,
                0,
                out _presentQueue
            );

            if (!_vk.TryGetDeviceExtension<KhrSwapchain>(
                    _instance,
                    _device,
                    out _swapchainApi))
            {
                throw new NotSupportedException(
                    "VK_KHR_swapchain could not be loaded."
                );
            }
        }

        // =====================================================
        // Diagnostics
        // =====================================================

        private string BuildDiagnostics()
        {
            StringBuilder sb = new StringBuilder();

            sb.AppendLine("===== BveVulkan VulkanContext =====");
            sb.AppendLine();

            sb.AppendLine(
                $"Requested API: {FormatVersion(VulkanApiVersion14)}"
            );

            sb.AppendLine(
                $"Loader API: {FormatVersion(_loaderApiVersion)}"
            );

            sb.AppendLine(
                $"Device API: {FormatVersion(_deviceApiVersion)}"
            );

            sb.AppendLine();

            sb.AppendLine($"GPU: {_deviceName}");

            sb.AppendLine(
                $"Graphics Queue Family: {_graphicsQueueFamilyIndex}"
            );

            sb.AppendLine(
                $"Present Queue Family: {_presentQueueFamilyIndex}"
            );

            sb.AppendLine();

            sb.AppendLine("VK_KHR_surface: Loaded");
            sb.AppendLine("VK_KHR_win32_surface: Loaded");
            sb.AppendLine("VK_KHR_swapchain: Loaded");

            sb.AppendLine();
            sb.AppendLine("Logical Device: Created");
            sb.AppendLine("Graphics Queue: Retrieved");
            sb.AppendLine("Present Queue: Retrieved");

            return sb.ToString();
        }

        private static string ReadDeviceName(
            PhysicalDeviceProperties properties)
        {
            PhysicalDeviceProperties* ptr = &properties;

            byte* name = ptr->DeviceName;

            int length = 0;

            while (length < 256 && name[length] != 0)
                length++;

            return Encoding.UTF8.GetString(name, length);
        }

        private static string FormatVersion(uint version)
        {
            uint major = version >> 22;
            uint minor = (version >> 12) & 0x3FF;
            uint patch = version & 0xFFF;

            return $"{major}.{minor}.{patch}";
        }

        private static void CheckResult(
            Result result,
            string operation)
        {
            if (result != Result.Success)
            {
                throw new InvalidOperationException(
                    $"{operation} failed: {result}"
                );
            }
        }

        // =====================================================
        // UTF-8 unmanaged strings
        // =====================================================

        private static IntPtr AllocateUtf8(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value + "\0");

            IntPtr pointer = Marshal.AllocHGlobal(bytes.Length);

            Marshal.Copy(
                bytes,
                0,
                pointer,
                bytes.Length
            );

            return pointer;
        }

        private static void FreeUtf8(IntPtr pointer)
        {
            if (pointer != IntPtr.Zero)
                Marshal.FreeHGlobal(pointer);
        }

        // =====================================================
        // Win32
        // =====================================================

        [DllImport(
            "kernel32.dll",
            CharSet = CharSet.Unicode,
            SetLastError = true
        )]
        private static extern IntPtr GetModuleHandle(
            string moduleName
        );

        // =====================================================
        // Disposal
        // =====================================================

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _initialized = false;

            if (_deviceCreated && _vk != null)
            {
                try
                {
                    _vk.DeviceWaitIdle(_device);
                }
                catch
                {
                }

                _vk.DestroyDevice(_device, null);

                _device = default;
                _deviceCreated = false;
            }

            if (_surfaceCreated &&
                _surfaceApi != null &&
                _instanceCreated)
            {
                _surfaceApi.DestroySurface(
                    _instance,
                    _surface,
                    null
                );

                _surface = default;
                _surfaceCreated = false;
            }

            if (_instanceCreated && _vk != null)
            {
                _vk.DestroyInstance(_instance, null);

                _instance = default;
                _instanceCreated = false;
            }

            _surfaceApi = null;
            _win32SurfaceApi = null;
            _swapchainApi = null;

            _vk?.Dispose();
            _vk = null;
        }
    }
}
