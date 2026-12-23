
using Silk.NET.Vulkan;
using System;
using System.Text;

namespace BveVulkan.Graphics.Core
{
    public sealed unsafe class VulkanSwapchain : IDisposable
    {
        private readonly VulkanContext _context;

        private SwapchainKHR _swapchain;
        private Image[] _images = Array.Empty<Image>();

        private SurfaceCapabilitiesKHR _capabilities;

        private Format _imageFormat;
        private ColorSpaceKHR _colorSpace;
        private PresentModeKHR _presentMode;
        private Extent2D _extent;

        private bool _initialized;
        private bool _disposed;

        public SwapchainKHR Handle => _swapchain;

        public Image[] Images => _images;

        public uint ImageCount => (uint)_images.Length;

        public Format ImageFormat => _imageFormat;

        public ColorSpaceKHR ColorSpace => _colorSpace;

        public PresentModeKHR PresentMode => _presentMode;

        public Extent2D Extent => _extent;

        public bool IsInitialized => _initialized;

        public VulkanSwapchain(VulkanContext context)
        {
            _context = context ??
                throw new ArgumentNullException(nameof(context));
        }

        // =====================================================
        // Initialization
        // =====================================================

        public string Initialize(uint requestedWidth, uint requestedHeight)
        {
            if (_disposed)
                throw new ObjectDisposedException(
                    nameof(VulkanSwapchain)
                );

            if (_initialized)
                throw new InvalidOperationException(
                    "Swapchain is already initialized."
                );

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized."
                );

            if (requestedWidth == 0 || requestedHeight == 0)
                throw new ArgumentOutOfRangeException(
                    nameof(requestedWidth),
                    "Window size must not be zero."
                );

            try
            {
                QuerySurfaceCapabilities();
                QuerySurfaceFormats();
                QueryPresentModes();

                SelectSurfaceFormat();
                SelectPresentMode();

                _extent = SelectExtent(
                    requestedWidth,
                    requestedHeight
                );

                CreateSwapchain();
                RetrieveImages();

                _initialized = true;

                return BuildDiagnostics();
            }
            catch
            {
                DestroySwapchain();
                throw;
            }
        }

        // =====================================================
        // Surface Capabilities
        // =====================================================

        private void QuerySurfaceCapabilities()
        {
            Result result =
                _context.SurfaceApi.GetPhysicalDeviceSurfaceCapabilities(
                    _context.PhysicalDevice,
                    _context.Surface,
                    out _capabilities
                );

            CheckResult(
                result,
                "vkGetPhysicalDeviceSurfaceCapabilitiesKHR"
            );

            if ((_capabilities.SupportedUsageFlags &
                 ImageUsageFlags.ColorAttachmentBit) == 0)
            {
                throw new NotSupportedException(
                    "Surface does not support ColorAttachment usage."
                );
            }
        }

        // =====================================================
        // Surface Formats
        // =====================================================

        private SurfaceFormatKHR[] _availableFormats =
            Array.Empty<SurfaceFormatKHR>();

        private void QuerySurfaceFormats()
        {
            uint count = 0;

            CheckResult(
                _context.SurfaceApi.GetPhysicalDeviceSurfaceFormats(
                    _context.PhysicalDevice,
                    _context.Surface,
                    ref count,
                    null
                ),
                "vkGetPhysicalDeviceSurfaceFormatsKHR(count)"
            );

            if (count == 0)
                throw new NotSupportedException(
                    "No surface formats are available."
                );

            _availableFormats =
                new SurfaceFormatKHR[checked((int)count)];

            fixed (SurfaceFormatKHR* formats = _availableFormats)
            {
                CheckResult(
                    _context.SurfaceApi.GetPhysicalDeviceSurfaceFormats(
                        _context.PhysicalDevice,
                        _context.Surface,
                        ref count,
                        formats
                    ),
                    "vkGetPhysicalDeviceSurfaceFormatsKHR"
                );
            }

            if (count < _availableFormats.Length)
                Array.Resize(
                    ref _availableFormats,
                    checked((int)count)
                );
        }

        private void SelectSurfaceFormat()
        {
            // Prefer 8-bit sRGB for the initial renderer.
            foreach (SurfaceFormatKHR format in _availableFormats)
            {
                if (format.Format == Format.B8G8R8A8Srgb &&
                    format.ColorSpace ==
                    ColorSpaceKHR.SpaceSrgbNonlinearKhr)
                {
                    _imageFormat = format.Format;
                    _colorSpace = format.ColorSpace;
                    return;
                }
            }

            // Fall back to the first supported format.
            _imageFormat = _availableFormats[0].Format;
            _colorSpace = _availableFormats[0].ColorSpace;
        }

        // =====================================================
        // Present Modes
        // =====================================================

        private PresentModeKHR[] _availablePresentModes =
            Array.Empty<PresentModeKHR>();

        private void QueryPresentModes()
        {
            uint count = 0;

            CheckResult(
                _context.SurfaceApi.GetPhysicalDeviceSurfacePresentModes(
                    _context.PhysicalDevice,
                    _context.Surface,
                    ref count,
                    null
                ),
                "vkGetPhysicalDeviceSurfacePresentModesKHR(count)"
            );

            if (count == 0)
                throw new NotSupportedException(
                    "No present modes are available."
                );

            _availablePresentModes =
                new PresentModeKHR[checked((int)count)];

            fixed (PresentModeKHR* modes = _availablePresentModes)
            {
                CheckResult(
                    _context.SurfaceApi.GetPhysicalDeviceSurfacePresentModes(
                        _context.PhysicalDevice,
                        _context.Surface,
                        ref count,
                        modes
                    ),
                    "vkGetPhysicalDeviceSurfacePresentModesKHR"
                );
            }

            if (count < _availablePresentModes.Length)
                Array.Resize(
                    ref _availablePresentModes,
                    checked((int)count)
                );
        }

        private void SelectPresentMode()
        {
            // FIFO is guaranteed by Vulkan and provides VSync pacing.
            foreach (PresentModeKHR mode in _availablePresentModes)
            {
                if (mode == PresentModeKHR.FifoKhr)
                {
                    _presentMode = mode;
                    return;
                }
            }

            throw new NotSupportedException(
                "VK_PRESENT_MODE_FIFO_KHR is unavailable."
            );
        }

        // =====================================================
        // Extent
        // =====================================================

        private Extent2D SelectExtent(
            uint requestedWidth,
            uint requestedHeight)
        {
            // Some Win32 surfaces provide a fixed current extent.
            if (_capabilities.CurrentExtent.Width != uint.MaxValue)
            {
                if (_capabilities.CurrentExtent.Width == 0 ||
                    _capabilities.CurrentExtent.Height == 0)
                {
                    throw new InvalidOperationException(
                        "Surface extent is zero."
                    );
                }

                return _capabilities.CurrentExtent;
            }

            // Otherwise clamp the requested client size.
            return new Extent2D
            {
                Width = Clamp(
                    requestedWidth,
                    _capabilities.MinImageExtent.Width,
                    _capabilities.MaxImageExtent.Width
                ),

                Height = Clamp(
                    requestedHeight,
                    _capabilities.MinImageExtent.Height,
                    _capabilities.MaxImageExtent.Height
                )
            };
        }

        private static uint Clamp(
            uint value,
            uint minimum,
            uint maximum)
        {
            if (value < minimum)
                return minimum;

            if (value > maximum)
                return maximum;

            return value;
        }

        // =====================================================
        // Composite Alpha
        // =====================================================

        private CompositeAlphaFlagsKHR SelectCompositeAlpha()
        {
            CompositeAlphaFlagsKHR supported =
                _capabilities.SupportedCompositeAlpha;

            CompositeAlphaFlagsKHR[] preferences =
            {
                CompositeAlphaFlagsKHR.OpaqueBitKhr,
                CompositeAlphaFlagsKHR.PreMultipliedBitKhr,
                CompositeAlphaFlagsKHR.PostMultipliedBitKhr,
                CompositeAlphaFlagsKHR.InheritBitKhr
            };

            foreach (CompositeAlphaFlagsKHR candidate in preferences)
            {
                if ((supported & candidate) != 0)
                    return candidate;
            }

            throw new NotSupportedException(
                "No supported composite alpha mode."
            );
        }

        // =====================================================
        // Swapchain Creation
        // =====================================================

        private void CreateSwapchain()
        {
            uint imageCount = _capabilities.MinImageCount + 1;

            if (_capabilities.MaxImageCount > 0 &&
                imageCount > _capabilities.MaxImageCount)
            {
                imageCount = _capabilities.MaxImageCount;
            }

            uint graphicsFamily =
                _context.GraphicsQueueFamilyIndex;

            uint presentFamily =
                _context.PresentQueueFamilyIndex;

            uint* queueFamilyIndices = stackalloc uint[2];
            uint queueFamilyCount = 0;

            SharingMode sharingMode;

            if (graphicsFamily != presentFamily)
            {

                queueFamilyIndices[0] = graphicsFamily;
                queueFamilyIndices[1] = presentFamily;

                queueFamilyCount = 2;
                sharingMode = SharingMode.Concurrent;
            }
            else
            {
                sharingMode = SharingMode.Exclusive;
            }

            SwapchainCreateInfoKHR createInfo = new()
            {
                SType = StructureType.SwapchainCreateInfoKhr,

                Surface = _context.Surface,

                MinImageCount = imageCount,

                ImageFormat = _imageFormat,
                ImageColorSpace = _colorSpace,

                ImageExtent = _extent,

                ImageArrayLayers = 1,

                ImageUsage = ImageUsageFlags.ColorAttachmentBit,

                ImageSharingMode = sharingMode,

                QueueFamilyIndexCount = queueFamilyCount,
                PQueueFamilyIndices = queueFamilyIndices,

                PreTransform = _capabilities.CurrentTransform,

                CompositeAlpha = SelectCompositeAlpha(),

                PresentMode = _presentMode,

                Clipped = true,

                OldSwapchain = default
            };

            Result result =
                _context.SwapchainApi.CreateSwapchain(
                    _context.Device,
                    in createInfo,
                    null,
                    out _swapchain
                );

            CheckResult(
                result,
                "vkCreateSwapchainKHR"
            );
        }

        // =====================================================
        // Swapchain Images
        // =====================================================

        private void RetrieveImages()
        {
            uint count = 0;

            CheckResult(
                _context.SwapchainApi.GetSwapchainImages(
                    _context.Device,
                    _swapchain,
                    ref count,
                    null
                ),
                "vkGetSwapchainImagesKHR(count)"
            );

            if (count == 0)
                throw new InvalidOperationException(
                    "Swapchain returned zero images."
                );

            _images = new Image[checked((int)count)];

            fixed (Image* images = _images)
            {
                CheckResult(
                    _context.SwapchainApi.GetSwapchainImages(
                        _context.Device,
                        _swapchain,
                        ref count,
                        images
                    ),
                    "vkGetSwapchainImagesKHR"
                );
            }

            if (count < _images.Length)
                Array.Resize(ref _images, checked((int)count));
        }

        // =====================================================
        // Diagnostics
        // =====================================================

        private string BuildDiagnostics()
        {
            StringBuilder sb = new StringBuilder();

            sb.AppendLine();
            sb.AppendLine("===== Vulkan Swapchain =====");

            sb.AppendLine($"Image Count: {_images.Length}");

            sb.AppendLine(
                $"Extent: {_extent.Width} x {_extent.Height}"
            );

            sb.AppendLine($"Image Format: {_imageFormat}");
            sb.AppendLine($"Color Space: {_colorSpace}");
            sb.AppendLine($"Present Mode: {_presentMode}");

            sb.AppendLine(
                $"Min Image Count: {_capabilities.MinImageCount}"
            );

            sb.AppendLine(
                $"Max Image Count: {_capabilities.MaxImageCount}"
            );

            sb.AppendLine(
                $"Sharing Mode: " +
                (_context.GraphicsQueueFamilyIndex ==
                 _context.PresentQueueFamilyIndex
                    ? "Exclusive"
                    : "Concurrent")
            );

            sb.AppendLine("Swapchain: Created");
            sb.AppendLine("Swapchain Images: Retrieved");

            return sb.ToString();
        }

        // =====================================================
        // Helpers
        // =====================================================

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
        // Disposal
        // =====================================================

        private void DestroySwapchain()
        {
            if (_swapchain.Handle != 0 &&
                _context.IsInitialized)
            {
                _context.SwapchainApi.DestroySwapchain(
                    _context.Device,
                    _swapchain,
                    null
                );
            }

            _swapchain = default;
            _images = Array.Empty<Image>();
            _initialized = false;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            DestroySwapchain();

            _availableFormats = Array.Empty<SurfaceFormatKHR>();
            _availablePresentModes = Array.Empty<PresentModeKHR>();
        }
    }
}
