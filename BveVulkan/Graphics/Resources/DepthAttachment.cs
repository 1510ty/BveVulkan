
using System;

using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;

namespace BveVulkan.Graphics.Resources
{
    public sealed unsafe class DepthAttachment : IDisposable
    {
        private readonly VulkanContext _context;

        private bool _initialized;
        private bool _disposed;

        public Image Handle { get; private set; }
        public DeviceMemory Memory { get; private set; }
        public ImageView View { get; private set; }

        public Format ImageFormat { get; private set; }
        public Extent2D Extent { get; private set; }

        public bool IsInitialized => _initialized;

        public DepthAttachment(VulkanContext context)
        {
            _context = context
                ?? throw new ArgumentNullException(nameof(context));
        }

        public void Initialize(Format format, Extent2D extent)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DepthAttachment));

            if (_initialized)
                throw new InvalidOperationException(
                    "DepthAttachment is already initialized.");

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized.");

            if (extent.Width == 0 || extent.Height == 0)
                throw new ArgumentOutOfRangeException(nameof(extent));

            try
            {
                CreateImage(format, extent);
                AllocateAndBindMemory();

                ImageFormat = format;
                Extent = extent;

                CreateImageView();

                _initialized = true;
            }
            catch
            {
                DestroyResources();
                throw;
            }
        }

        private void CreateImage(Format format, Extent2D extent)
        {
            ImageCreateInfo createInfo = new()
            {
                SType = StructureType.ImageCreateInfo,

                ImageType = ImageType.Type2D,
                Format = format,

                Extent = new Extent3D
                {
                    Width = extent.Width,
                    Height = extent.Height,
                    Depth = 1
                },

                MipLevels = 1,
                ArrayLayers = 1,

                Samples = SampleCountFlags.Count1Bit,
                Tiling = ImageTiling.Optimal,

                Usage = ImageUsageFlags.DepthStencilAttachmentBit,

                SharingMode = SharingMode.Exclusive,
                InitialLayout = ImageLayout.Undefined
            };

            Result result = _context.Api.CreateImage(
                _context.Device,
                in createInfo,
                null,
                out Image image);

            EnsureSuccess(result, "CreateDepthImage");

            Handle = image;
        }

        private void AllocateAndBindMemory()
        {
            MemoryRequirements requirements =
                _context.Api.GetImageMemoryRequirements(
                    _context.Device,
                    Handle);

            uint memoryTypeIndex =
                FindDeviceLocalMemoryType(
                    requirements.MemoryTypeBits);

            MemoryAllocateInfo allocateInfo = new()
            {
                SType = StructureType.MemoryAllocateInfo,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = memoryTypeIndex
            };

            Result allocateResult = _context.Api.AllocateMemory(
                _context.Device,
                in allocateInfo,
                null,
                out DeviceMemory memory);

            EnsureSuccess(allocateResult, "AllocateDepthMemory");

            Memory = memory;

            Result bindResult = _context.Api.BindImageMemory(
                _context.Device,
                Handle,
                Memory,
                0);

            EnsureSuccess(bindResult, "BindDepthImageMemory");
        }

        private uint FindDeviceLocalMemoryType(uint memoryTypeBits)
        {
            PhysicalDeviceMemoryProperties properties =
                _context.Api.GetPhysicalDeviceMemoryProperties(
                    _context.PhysicalDevice);

            for (uint i = 0; i < properties.MemoryTypeCount; i++)
            {
                if ((memoryTypeBits & (1u << (int)i)) == 0)
                    continue;

                MemoryPropertyFlags flags =
                    properties.MemoryTypes[(int)i].PropertyFlags;

                if ((flags & MemoryPropertyFlags.DeviceLocalBit) != 0)
                    return i;
            }

            throw new InvalidOperationException(
                "No compatible device-local memory type for depth image.");
        }

        private void CreateImageView()
        {
            ImageViewCreateInfo createInfo = new()
            {
                SType = StructureType.ImageViewCreateInfo,

                Image = Handle,
                ViewType = ImageViewType.Type2D,
                Format = ImageFormat,

                Components = new ComponentMapping
                {
                    R = ComponentSwizzle.Identity,
                    G = ComponentSwizzle.Identity,
                    B = ComponentSwizzle.Identity,
                    A = ComponentSwizzle.Identity
                },

                SubresourceRange = new ImageSubresourceRange
                {
                    AspectMask = ImageAspectFlags.DepthBit,

                    BaseMipLevel = 0,
                    LevelCount = 1,

                    BaseArrayLayer = 0,
                    LayerCount = 1
                }
            };

            Result result = _context.Api.CreateImageView(
                _context.Device,
                in createInfo,
                null,
                out ImageView view);

            EnsureSuccess(result, "CreateDepthImageView");

            View = view;
        }

        private static void EnsureSuccess(Result result, string operation)
        {
            if (result != Result.Success)
            {
                throw new InvalidOperationException(
                    $"{operation} failed: {result}");
            }
        }

        private void DestroyResources()
        {
            if (_context.IsInitialized)
            {
                if (View.Handle != 0)
                {
                    _context.Api.DestroyImageView(
                        _context.Device,
                        View,
                        null);
                }

                if (Handle.Handle != 0)
                {
                    _context.Api.DestroyImage(
                        _context.Device,
                        Handle,
                        null);
                }

                if (Memory.Handle != 0)
                {
                    _context.Api.FreeMemory(
                        _context.Device,
                        Memory,
                        null);
                }
            }

            View = default;
            Handle = default;
            Memory = default;

            ImageFormat = Format.Undefined;
            Extent = default;

            _initialized = false;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            DestroyResources();
            _disposed = true;
        }
    }
}
