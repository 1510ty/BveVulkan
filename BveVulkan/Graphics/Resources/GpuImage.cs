
using System;

using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;

namespace BveVulkan.Graphics.Resources
{
    public sealed unsafe class GpuImage : IDisposable
    {
        private readonly VulkanContext _context;

        private ulong _allocationSize;
        private MemoryPropertyFlags _memoryProperties;

        private bool _initialized;
        private bool _uploaded;
        private bool _disposed;

        public Image Handle { get; private set; }
        public ImageView View { get; private set; }
        public DeviceMemory Memory { get; private set; }

        public uint Width { get; private set; }
        public uint Height { get; private set; }

        public ulong AllocationSize => _allocationSize;

        public MemoryPropertyFlags MemoryProperties =>
            _memoryProperties;

        public bool IsInitialized => _initialized;
        public bool IsUploaded => _uploaded;

        public GpuImage(VulkanContext context)
        {
            _context = context
                ?? throw new ArgumentNullException(nameof(context));
        }

        public void Initialize(uint width, uint height)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GpuImage));

            if (_initialized)
                throw new InvalidOperationException(
                    "GpuImage is already initialized.");

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized.");

            if (width == 0 || height == 0)
                throw new ArgumentOutOfRangeException(
                    nameof(width),
                    "Image dimensions must be greater than zero.");

            try
            {
                Width = width;
                Height = height;

                CreateImage();

                MemoryRequirements requirements =
                    _context.Api.GetImageMemoryRequirements(
                        _context.Device,
                        Handle);

                uint memoryTypeIndex = FindMemoryType(
                    requirements.MemoryTypeBits,
                    MemoryPropertyFlags.DeviceLocalBit,
                    0,
                    out _memoryProperties);

                AllocateAndBindMemory(
                    requirements,
                    memoryTypeIndex);

                CreateImageView();

                _allocationSize = requirements.Size;

                _initialized = true;
            }
            catch
            {
                DestroyResources();
                throw;
            }
        }

        private void CreateImage()
        {
            ImageCreateInfo createInfo = new()
            {
                SType = StructureType.ImageCreateInfo,

                ImageType =  (ImageType)1,

                Format = Format.R8G8B8A8Srgb,

                Extent = new Extent3D
                {
                    Width = Width,
                    Height = Height,
                    Depth = 1
                },

                MipLevels = 1,
                ArrayLayers = 1,

                Samples = SampleCountFlags.Count1Bit,

                Tiling = ImageTiling.Optimal,

                Usage =
                    ImageUsageFlags.TransferDstBit |
                    ImageUsageFlags.SampledBit,

                SharingMode = SharingMode.Exclusive,

                InitialLayout = ImageLayout.Undefined
            };

            Result result = _context.Api.CreateImage(
                _context.Device,
                in createInfo,
                null,
                out Image image);

            EnsureSuccess(result, "CreateImage");

            Handle = image;
        }

        private uint FindMemoryType(
            uint memoryTypeBits,
            MemoryPropertyFlags required,
            MemoryPropertyFlags preferred,
            out MemoryPropertyFlags selectedProperties)
        {
            PhysicalDeviceMemoryProperties properties =
                _context.Api.GetPhysicalDeviceMemoryProperties(
                    _context.PhysicalDevice);

            for (int pass = 0; pass < 2; pass++)
            {
                for (uint i = 0; i < properties.MemoryTypeCount; i++)
                {
                    if ((memoryTypeBits & (1u << (int)i)) == 0)
                        continue;

                    MemoryPropertyFlags flags =
                        properties.MemoryTypes[(int)i].PropertyFlags;

                    if ((flags & required) != required)
                        continue;

                    if (pass == 0 &&
                        (flags & preferred) != preferred)
                    {
                        continue;
                    }

                    selectedProperties = flags;
                    return i;
                }
            }

            throw new InvalidOperationException(
                "No compatible Vulkan image memory type was found. " +
                $"Required: {required}, Preferred: {preferred}, " +
                $"MemoryTypeBits: 0x{memoryTypeBits:X8}");
        }

        private void AllocateAndBindMemory(
            MemoryRequirements requirements,
            uint memoryTypeIndex)
        {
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

            EnsureSuccess(allocateResult, "AllocateImageMemory");

            Memory = memory;

            Result bindResult = _context.Api.BindImageMemory(
                _context.Device,
                Handle,
                Memory,
                0);

            EnsureSuccess(bindResult, "BindImageMemory");
        }

        private void CreateImageView()
        {
            ImageViewCreateInfo createInfo = new()
            {
                SType = StructureType.ImageViewCreateInfo,

                Image = Handle,

                ViewType = (ImageViewType)1, // VK_IMAGE_VIEW_TYPE_2D

                Format = Format.R8G8B8A8Srgb,

                Components = new ComponentMapping
                {
                    R = ComponentSwizzle.Identity,
                    G = ComponentSwizzle.Identity,
                    B = ComponentSwizzle.Identity,
                    A = ComponentSwizzle.Identity
                },

                SubresourceRange = new ImageSubresourceRange
                {
                    AspectMask = ImageAspectFlags.ColorBit,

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

            EnsureSuccess(result, "CreateImageView");

            View = view;
        }

        public void Upload(byte[] rgba8)
        {
            EnsureInitialized();

            if (_uploaded)
                throw new InvalidOperationException(
                    "GpuImage has already been uploaded.");

            if (rgba8 == null)
                throw new ArgumentNullException(nameof(rgba8));

            ulong expectedSize = checked(
                (ulong)Width * Height * 4UL);

            if ((ulong)rgba8.Length != expectedSize)
            {
                throw new ArgumentException(
                    $"RGBA8 data size mismatch. " +
                    $"Expected: {expectedSize}, Actual: {rgba8.Length}",
                    nameof(rgba8));
            }

            GpuBuffer stagingBuffer = new GpuBuffer(_context);

            try
            {
                stagingBuffer.Initialize(
                    expectedSize,
                    BufferUsageFlags.TransferSrcBit,
                    MemoryPropertyFlags.HostVisibleBit,
                    MemoryPropertyFlags.HostCoherentBit);

                stagingBuffer.Write(rgba8);

                ExecuteUpload(stagingBuffer);

                _uploaded = true;
            }
            finally
            {
                stagingBuffer.Dispose();
            }
        }

        private void ExecuteUpload(GpuBuffer stagingBuffer)
        {
            Vk vk = _context.Api;

            CommandPool commandPool = default;
            CommandBuffer commandBuffer = default;
            Fence uploadFence = default;

            bool submitted = false;
            bool completed = false;

            try
            {
                CommandPoolCreateInfo poolInfo = new()
                {
                    SType = StructureType.CommandPoolCreateInfo,

                    Flags = CommandPoolCreateFlags.TransientBit,

                    QueueFamilyIndex =
                        _context.GraphicsQueueFamilyIndex
                };

                Result poolResult = vk.CreateCommandPool(
                    _context.Device,
                    in poolInfo,
                    null,
                    out commandPool);

                EnsureSuccess(poolResult, "CreateTextureCommandPool");

                CommandBufferAllocateInfo allocateInfo = new()
                {
                    SType = StructureType.CommandBufferAllocateInfo,

                    CommandPool = commandPool,

                    Level = CommandBufferLevel.Primary,

                    CommandBufferCount = 1
                };

                Result allocateResult = vk.AllocateCommandBuffers(
                    _context.Device,
                    in allocateInfo,
                    &commandBuffer);

                EnsureSuccess(
                    allocateResult,
                    "AllocateTextureCommandBuffer");

                CommandBufferBeginInfo beginInfo = new()
                {
                    SType = StructureType.CommandBufferBeginInfo,

                    Flags = CommandBufferUsageFlags.OneTimeSubmitBit
                };

                Result beginResult = vk.BeginCommandBuffer(
                    commandBuffer,
                    in beginInfo);

                EnsureSuccess(beginResult, "BeginTextureCommandBuffer");

                // Undefined -> TransferDstOptimal.

                ImageMemoryBarrier toTransfer = new()
                {
                    SType = StructureType.ImageMemoryBarrier,

                    SrcAccessMask = 0,
                    DstAccessMask = AccessFlags.TransferWriteBit,

                    OldLayout = ImageLayout.Undefined,
                    NewLayout = ImageLayout.TransferDstOptimal,

                    SrcQueueFamilyIndex = uint.MaxValue,
                    DstQueueFamilyIndex = uint.MaxValue,

                    Image = Handle,

                    SubresourceRange = new ImageSubresourceRange
                    {
                        AspectMask = ImageAspectFlags.ColorBit,

                        BaseMipLevel = 0,
                        LevelCount = 1,

                        BaseArrayLayer = 0,
                        LayerCount = 1
                    }
                };

                vk.CmdPipelineBarrier(
                    commandBuffer,
                    PipelineStageFlags.TopOfPipeBit,
                    PipelineStageFlags.TransferBit,
                    0,
                    0,
                    null,
                    0,
                    null,
                    1,
                    &toTransfer);

                // Copy staging buffer into the GPU image.

                BufferImageCopy copyRegion = new()
                {
                    BufferOffset = 0,

                    BufferRowLength = 0,
                    BufferImageHeight = 0,

                    ImageSubresource = new ImageSubresourceLayers
                    {
                        AspectMask = ImageAspectFlags.ColorBit,

                        MipLevel = 0,

                        BaseArrayLayer = 0,
                        LayerCount = 1
                    },

                    ImageOffset = new Offset3D
                    {
                        X = 0,
                        Y = 0,
                        Z = 0
                    },

                    ImageExtent = new Extent3D
                    {
                        Width = Width,
                        Height = Height,
                        Depth = 1
                    }
                };

                vk.CmdCopyBufferToImage(
                    commandBuffer,
                    stagingBuffer.Handle,
                    Handle,
                    ImageLayout.TransferDstOptimal,
                    1,
                    &copyRegion);

                // TransferDstOptimal -> ShaderReadOnlyOptimal.

                ImageMemoryBarrier toShaderRead = new()
                {
                    SType = StructureType.ImageMemoryBarrier,

                    SrcAccessMask = AccessFlags.TransferWriteBit,
                    DstAccessMask = AccessFlags.ShaderReadBit,

                    OldLayout = ImageLayout.TransferDstOptimal,
                    NewLayout = ImageLayout.ShaderReadOnlyOptimal,

                    SrcQueueFamilyIndex = uint.MaxValue,
                    DstQueueFamilyIndex = uint.MaxValue,

                    Image = Handle,

                    SubresourceRange = new ImageSubresourceRange
                    {
                        AspectMask = ImageAspectFlags.ColorBit,

                        BaseMipLevel = 0,
                        LevelCount = 1,

                        BaseArrayLayer = 0,
                        LayerCount = 1
                    }
                };

                vk.CmdPipelineBarrier(
                    commandBuffer,
                    PipelineStageFlags.TransferBit,
                    PipelineStageFlags.FragmentShaderBit,
                    0,
                    0,
                    null,
                    0,
                    null,
                    1,
                    &toShaderRead);

                Result endResult = vk.EndCommandBuffer(
                    commandBuffer);

                EnsureSuccess(endResult, "EndTextureCommandBuffer");

                FenceCreateInfo fenceInfo = new()
                {
                    SType = StructureType.FenceCreateInfo
                };

                Result fenceResult = vk.CreateFence(
                    _context.Device,
                    in fenceInfo,
                    null,
                    out uploadFence);

                EnsureSuccess(fenceResult, "CreateTextureUploadFence");

                SubmitInfo submitInfo = new()
                {
                    SType = StructureType.SubmitInfo,

                    CommandBufferCount = 1,

                    PCommandBuffers = &commandBuffer
                };

                Result submitResult = vk.QueueSubmit(
                    _context.GraphicsQueue,
                    1,
                    in submitInfo,
                    uploadFence);

                EnsureSuccess(submitResult, "SubmitTextureUpload");

                submitted = true;

                Result waitResult = vk.WaitForFences(
                    _context.Device,
                    1,
                    in uploadFence,
                    true,
                    ulong.MaxValue);

                EnsureSuccess(waitResult, "WaitForTextureUpload");

                completed = true;
            }
            finally
            {
                if (submitted && !completed)
                {
                    try
                    {
                        vk.DeviceWaitIdle(_context.Device);
                    }
                    catch
                    {
                    }
                }

                if (uploadFence.Handle != 0)
                {
                    vk.DestroyFence(
                        _context.Device,
                        uploadFence,
                        null);
                }

                if (commandPool.Handle != 0)
                {
                    vk.DestroyCommandPool(
                        _context.Device,
                        commandPool,
                        null);
                }
            }
        }

        private void EnsureInitialized()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GpuImage));

            if (!_initialized)
                throw new InvalidOperationException(
                    "GpuImage is not initialized.");
        }

        private static void EnsureSuccess(
            Result result,
            string operation)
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
                // ImageView must be destroyed before Image.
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

            Width = 0;
            Height = 0;

            _allocationSize = 0;
            _memoryProperties = 0;

            _initialized = false;
            _uploaded = false;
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
