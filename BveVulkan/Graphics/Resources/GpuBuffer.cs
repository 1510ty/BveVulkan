
using System;

using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace BveVulkan.Graphics.Resources
{
    public sealed unsafe class GpuBuffer : IDisposable
    {
        private readonly VulkanContext _context;

        private ulong _allocationSize;
        private MemoryPropertyFlags _memoryProperties;

        private bool _initialized;
        private bool _disposed;

        public Buffer Handle { get; private set; }
        public DeviceMemory Memory { get; private set; }

        public ulong Size { get; private set; }
        public ulong AllocationSize => _allocationSize;

        public MemoryPropertyFlags MemoryProperties =>
            _memoryProperties;

        public bool IsInitialized => _initialized;

        public GpuBuffer(VulkanContext context)
        {
            _context = context
                ?? throw new ArgumentNullException(nameof(context));
        }

        public void Initialize(
            ulong size,
            BufferUsageFlags usage,
            MemoryPropertyFlags requiredMemoryProperties,
            MemoryPropertyFlags preferredMemoryProperties = 0)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GpuBuffer));

            if (_initialized)
                throw new InvalidOperationException(
                    "GpuBuffer is already initialized.");

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized.");

            if (size == 0)
                throw new ArgumentOutOfRangeException(nameof(size));

            if (usage == 0)
                throw new ArgumentOutOfRangeException(nameof(usage));

            if (size > long.MaxValue)
                throw new ArgumentOutOfRangeException(
                    nameof(size),
                    "Buffer size exceeds the supported CPU copy range.");

            try
            {
                CreateBuffer(size, usage);

                MemoryRequirements requirements =
                    _context.Api.GetBufferMemoryRequirements(
                        _context.Device,
                        Handle);

                uint memoryTypeIndex = FindMemoryType(
                    requirements.MemoryTypeBits,
                    requiredMemoryProperties,
                    preferredMemoryProperties,
                    out _memoryProperties);

                AllocateAndBindMemory(
                    requirements,
                    memoryTypeIndex);

                Size = size;
                _allocationSize = requirements.Size;

                _initialized = true;
            }
            catch
            {
                DestroyResources();
                throw;
            }
        }

        private void CreateBuffer(
            ulong size,
            BufferUsageFlags usage)
        {
            BufferCreateInfo createInfo = new()
            {
                SType = StructureType.BufferCreateInfo,
                Size = size,
                Usage = usage,
                SharingMode = SharingMode.Exclusive
            };

            Result result = _context.Api.CreateBuffer(
                _context.Device,
                in createInfo,
                null,
                out Buffer buffer);

            EnsureSuccess(result, "CreateBuffer");

            Handle = buffer;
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

            // First pass: required + preferred properties.
            // Second pass: required properties only.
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
                "No compatible Vulkan memory type was found. " +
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

            EnsureSuccess(allocateResult, "AllocateMemory");

            Memory = memory;

            Result bindResult = _context.Api.BindBufferMemory(
                _context.Device,
                Handle,
                Memory,
                0);

            EnsureSuccess(bindResult, "BindBufferMemory");
        }

        public void Write(byte[] data, ulong destinationOffset = 0)
        {
            EnsureInitialized();

            if (data == null)
                throw new ArgumentNullException(nameof(data));

            if ((_memoryProperties &
                 MemoryPropertyFlags.HostVisibleBit) == 0)
            {
                throw new InvalidOperationException(
                    "This buffer does not use host-visible memory.");
            }

            if (destinationOffset > Size ||
                (ulong)data.Length > Size - destinationOffset)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(destinationOffset),
                    "Write range exceeds the buffer size.");
            }

            if (data.Length == 0)
                return;

            Vk vk = _context.Api;

            void* mapped = null;

            Result mapResult = vk.MapMemory(
                _context.Device,
                Memory,
                0,
                Vk.WholeSize,
                0,
                &mapped);

            EnsureSuccess(mapResult, "MapMemory");

            try
            {
                if (mapped == null)
                    throw new InvalidOperationException(
                        "MapMemory returned a null pointer.");

                fixed (byte* source = data)
                {
                    byte* destination =
                        (byte*)mapped + (long)destinationOffset;

                    System.Buffer.MemoryCopy(
                        source,
                        destination,
                        checked((long)(Size - destinationOffset)),
                        data.Length);
                }

                // Host-coherent memory does not require an explicit flush.
                if ((_memoryProperties &
                     MemoryPropertyFlags.HostCoherentBit) == 0)
                {
                    MappedMemoryRange range = new()
                    {
                        SType = StructureType.MappedMemoryRange,
                        Memory = Memory,
                        Offset = 0,
                        Size = Vk.WholeSize
                    };

                    Result flushResult = vk.FlushMappedMemoryRanges(
                        _context.Device,
                        1,
                        &range);

                    EnsureSuccess(
                        flushResult,
                        "FlushMappedMemoryRanges");
                }
            }
            finally
            {
                vk.UnmapMemory(_context.Device, Memory);
            }
        }

        private void EnsureInitialized()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GpuBuffer));

            if (!_initialized)
                throw new InvalidOperationException(
                    "GpuBuffer is not initialized.");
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
                // A bound buffer must be destroyed before its memory
                // allocation is released.
                if (Handle.Handle != 0)
                {
                    _context.Api.DestroyBuffer(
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

            Handle = default;
            Memory = default;

            Size = 0;
            _allocationSize = 0;
            _memoryProperties = 0;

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
