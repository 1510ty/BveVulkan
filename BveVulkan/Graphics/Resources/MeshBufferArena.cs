
using System;
using System.Collections.Generic;

using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace BveVulkan.Graphics.Resources
{
    /// <summary>
    /// CPU側からMeshBufferArenaへ渡すMeshデータ。
    /// VertexDataはPosition/Normal/UVの32-byte形式。
    /// IndexDataはUInt16形式。
    /// </summary>
    public sealed class MeshUploadData
    {
        public int MeshId { get; }
        public byte[] VertexData { get; }
        public byte[] IndexData { get; }
        public uint VertexCount { get; }
        public uint IndexCount { get; }

        public MeshUploadData(
            int meshId,
            byte[] vertexData,
            uint vertexCount,
            byte[] indexData,
            uint indexCount)
        {
            MeshId = meshId;
            VertexData = vertexData
                ?? throw new ArgumentNullException(nameof(vertexData));
            IndexData = indexData
                ?? throw new ArgumentNullException(nameof(indexData));
            VertexCount = vertexCount;
            IndexCount = indexCount;
        }
    }

    /// <summary>
    /// 大きなGPU Buffer内におけるMeshの範囲。
    /// Offsetはバイト単位。
    /// </summary>
    public readonly struct MeshBufferSlice
    {
        public int MeshId { get; }
        public ulong VertexOffset { get; }
        public ulong IndexOffset { get; }
        public uint VertexCount { get; }
        public uint IndexCount { get; }

        public MeshBufferSlice(
            int meshId,
            ulong vertexOffset,
            ulong indexOffset,
            uint vertexCount,
            uint indexCount)
        {
            MeshId = meshId;
            VertexOffset = vertexOffset;
            IndexOffset = indexOffset;
            VertexCount = vertexCount;
            IndexCount = indexCount;
        }
    }

    /// <summary>
    /// 複数MeshのVertex/Indexデータをそれぞれ1本のGPU Bufferへ集約する。
    /// アップロード完了後、Staging Bufferは破棄する。
    /// </summary>
    public sealed unsafe class MeshBufferArena : IDisposable
    {
        private const ulong VertexStride = 32;
        private const ulong IndexElementSize = sizeof(ushort);
        private const ulong IndexOffsetAlignment = 4;

        private readonly VulkanContext _context;

        private GpuBuffer _vertexBuffer;
        private GpuBuffer _indexBuffer;

        private Dictionary<int, MeshBufferSlice> _slices =
            new Dictionary<int, MeshBufferSlice>();

        private bool _initialized;
        private bool _disposed;

        public bool IsInitialized => _initialized;

        public int MeshCount
        {
            get
            {
                EnsureInitialized();
                return _slices.Count;
            }
        }

        public ulong VertexBufferSize { get; private set; }
        public ulong IndexBufferSize { get; private set; }

        public Buffer VertexBuffer
        {
            get
            {
                EnsureInitialized();
                return _vertexBuffer.Handle;
            }
        }

        public Buffer IndexBuffer
        {
            get
            {
                EnsureInitialized();
                return _indexBuffer.Handle;
            }
        }

        public MeshBufferArena(VulkanContext context)
        {
            _context = context
                ?? throw new ArgumentNullException(nameof(context));
        }

        public string Initialize(IReadOnlyList<MeshUploadData> meshes)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(MeshBufferArena));

            if (_initialized)
                throw new InvalidOperationException(
                    "MeshBufferArena is already initialized.");

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized.");

            if (meshes == null)
                throw new ArgumentNullException(nameof(meshes));

            if (meshes.Count == 0)
                throw new ArgumentException(
                    "At least one Mesh is required.",
                    nameof(meshes));

            GpuBuffer stagingVertexBuffer = null;
            GpuBuffer stagingIndexBuffer = null;

            try
            {
                byte[] vertexData;
                byte[] indexData;

                Dictionary<int, MeshBufferSlice> slices;

                BuildPackedData(
                    meshes,
                    out vertexData,
                    out indexData,
                    out slices);

                VertexBufferSize = (ulong)vertexData.Length;
                IndexBufferSize = (ulong)indexData.Length;

                // Device-local destination buffers.
                _vertexBuffer = new GpuBuffer(_context);

                _vertexBuffer.Initialize(
                    VertexBufferSize,
                    BufferUsageFlags.TransferDstBit |
                    BufferUsageFlags.VertexBufferBit,
                    MemoryPropertyFlags.DeviceLocalBit);

                _indexBuffer = new GpuBuffer(_context);

                _indexBuffer.Initialize(
                    IndexBufferSize,
                    BufferUsageFlags.TransferDstBit |
                    BufferUsageFlags.IndexBufferBit,
                    MemoryPropertyFlags.DeviceLocalBit);

                // Host-visible staging buffers.
                stagingVertexBuffer = new GpuBuffer(_context);

                stagingVertexBuffer.Initialize(
                    VertexBufferSize,
                    BufferUsageFlags.TransferSrcBit,
                    MemoryPropertyFlags.HostVisibleBit,
                    MemoryPropertyFlags.HostCoherentBit);

                stagingIndexBuffer = new GpuBuffer(_context);

                stagingIndexBuffer.Initialize(
                    IndexBufferSize,
                    BufferUsageFlags.TransferSrcBit,
                    MemoryPropertyFlags.HostVisibleBit,
                    MemoryPropertyFlags.HostCoherentBit);

                // Write each packed data block once.
                stagingVertexBuffer.Write(vertexData);
                stagingIndexBuffer.Write(indexData);

                // Copy both buffers in a single queue submission.
                ExecuteUpload(
                    stagingVertexBuffer,
                    stagingIndexBuffer);

                _slices = slices;
                _initialized = true;

                return BuildDiagnostics();
            }
            catch
            {
                DestroyResources();
                throw;
            }
            finally
            {
                // The upload fence has completed before this point.
                stagingIndexBuffer?.Dispose();
                stagingVertexBuffer?.Dispose();
            }
        }

        private static void BuildPackedData(
            IReadOnlyList<MeshUploadData> meshes,
            out byte[] vertexData,
            out byte[] indexData,
            out Dictionary<int, MeshBufferSlice> slices)
        {
            ulong totalVertexBytes = 0;
            ulong totalIndexBytes = 0;

            slices = new Dictionary<int, MeshBufferSlice>(
                meshes.Count);

            // First pass: validate and calculate ranges.
            for (int i = 0; i < meshes.Count; i++)
            {
                MeshUploadData mesh = meshes[i];

                if (mesh == null)
                    throw new ArgumentException(
                        $"Mesh entry {i} is null.");

                ValidateMesh(mesh);

                if (slices.ContainsKey(mesh.MeshId))
                {
                    throw new InvalidOperationException(
                        $"Duplicate Mesh ID: {mesh.MeshId}");
                }

                ulong vertexOffset = totalVertexBytes;

                totalIndexBytes = AlignUp(
                    totalIndexBytes,
                    IndexOffsetAlignment);

                ulong indexOffset = totalIndexBytes;

                slices.Add(
                    mesh.MeshId,
                    new MeshBufferSlice(
                        mesh.MeshId,
                        vertexOffset,
                        indexOffset,
                        mesh.VertexCount,
                        mesh.IndexCount));

                totalVertexBytes = checked(
                    totalVertexBytes + (ulong)mesh.VertexData.Length);

                totalIndexBytes = checked(
                    totalIndexBytes + (ulong)mesh.IndexData.Length);
            }

            // GpuBuffer.Write currently accepts managed byte arrays.
            // Reject data that cannot fit in one CLR byte array.
            if (totalVertexBytes > int.MaxValue ||
                totalIndexBytes > int.MaxValue)
            {
                throw new InvalidOperationException(
                    "Packed Mesh data exceeds the maximum managed " +
                    "byte-array size. Split the upload into batches.");
            }

            vertexData = new byte[(int)totalVertexBytes];
            indexData = new byte[(int)totalIndexBytes];

            // Second pass: pack all Mesh data.
            for (int i = 0; i < meshes.Count; i++)
            {
                MeshUploadData mesh = meshes[i];
                MeshBufferSlice slice = slices[mesh.MeshId];

                System.Buffer.BlockCopy(
                    mesh.VertexData,
                    0,
                    vertexData,
                    checked((int)slice.VertexOffset),
                    mesh.VertexData.Length);

                System.Buffer.BlockCopy(
                    mesh.IndexData,
                    0,
                    indexData,
                    checked((int)slice.IndexOffset),
                    mesh.IndexData.Length);
            }
        }

        private static void ValidateMesh(MeshUploadData mesh)
        {
            if (mesh.VertexCount == 0)
                throw new InvalidOperationException(
                    $"Mesh {mesh.MeshId} has no vertices.");

            if (mesh.IndexCount == 0)
                throw new InvalidOperationException(
                    $"Mesh {mesh.MeshId} has no indices.");

            if (mesh.IndexCount % 3 != 0)
                throw new InvalidOperationException(
                    $"Mesh {mesh.MeshId} index count is not a multiple of 3.");

            // UInt16 indices can address vertex indices 0..65535.
            if (mesh.VertexCount > (uint)ushort.MaxValue + 1u)
                throw new InvalidOperationException(
                    $"Mesh {mesh.MeshId} exceeds the UInt16 vertex limit.");

            ulong expectedVertexBytes =
                checked((ulong)mesh.VertexCount * VertexStride);

            ulong expectedIndexBytes =
                checked((ulong)mesh.IndexCount * IndexElementSize);

            if ((ulong)mesh.VertexData.Length != expectedVertexBytes)
            {
                throw new InvalidOperationException(
                    $"Mesh {mesh.MeshId} vertex data size mismatch. " +
                    $"Expected {expectedVertexBytes}, " +
                    $"actual {mesh.VertexData.Length}.");
            }

            if ((ulong)mesh.IndexData.Length != expectedIndexBytes)
            {
                throw new InvalidOperationException(
                    $"Mesh {mesh.MeshId} index data size mismatch. " +
                    $"Expected {expectedIndexBytes}, " +
                    $"actual {mesh.IndexData.Length}.");
            }

            // Validate every UInt16 index against this Mesh's vertices.
            for (int i = 0; i < mesh.IndexData.Length; i += 2)
            {
                uint index = (uint)(
                    mesh.IndexData[i] |
                    (mesh.IndexData[i + 1] << 8));

                if (index >= mesh.VertexCount)
                {
                    throw new InvalidOperationException(
                        $"Mesh {mesh.MeshId} contains an invalid index " +
                        $"{index} at element {i / 2}.");
                }
            }
        }

        private void ExecuteUpload(
            GpuBuffer stagingVertexBuffer,
            GpuBuffer stagingIndexBuffer)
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

                EnsureSuccess(poolResult, "CreateUploadCommandPool");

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
                    "AllocateUploadCommandBuffer");

                CommandBufferBeginInfo beginInfo = new()
                {
                    SType = StructureType.CommandBufferBeginInfo,
                    Flags = CommandBufferUsageFlags.OneTimeSubmitBit
                };

                Result beginResult = vk.BeginCommandBuffer(
                    commandBuffer,
                    in beginInfo);

                EnsureSuccess(beginResult, "BeginUploadCommandBuffer");

                BufferCopy vertexCopy = new()
                {
                    SrcOffset = 0,
                    DstOffset = 0,
                    Size = VertexBufferSize
                };

                vk.CmdCopyBuffer(
                    commandBuffer,
                    stagingVertexBuffer.Handle,
                    _vertexBuffer.Handle,
                    1,
                    &vertexCopy);

                BufferCopy indexCopy = new()
                {
                    SrcOffset = 0,
                    DstOffset = 0,
                    Size = IndexBufferSize
                };

                vk.CmdCopyBuffer(
                    commandBuffer,
                    stagingIndexBuffer.Handle,
                    _indexBuffer.Handle,
                    1,
                    &indexCopy);

                // Make transfer writes visible to vertex/index input.
                BufferMemoryBarrier* barriers =
                    stackalloc BufferMemoryBarrier[2];

                barriers[0] = new BufferMemoryBarrier
                {
                    SType = StructureType.BufferMemoryBarrier,

                    SrcAccessMask = AccessFlags.TransferWriteBit,
                    DstAccessMask = AccessFlags.VertexAttributeReadBit,

                    SrcQueueFamilyIndex = uint.MaxValue,
                    DstQueueFamilyIndex = uint.MaxValue,

                    Buffer = _vertexBuffer.Handle,
                    Offset = 0,
                    Size = Vk.WholeSize
                };

                barriers[1] = new BufferMemoryBarrier
                {
                    SType = StructureType.BufferMemoryBarrier,

                    SrcAccessMask = AccessFlags.TransferWriteBit,
                    DstAccessMask = AccessFlags.IndexReadBit,

                    SrcQueueFamilyIndex = uint.MaxValue,
                    DstQueueFamilyIndex = uint.MaxValue,

                    Buffer = _indexBuffer.Handle,
                    Offset = 0,
                    Size = Vk.WholeSize
                };

                vk.CmdPipelineBarrier(
                    commandBuffer,
                    PipelineStageFlags.TransferBit,
                    PipelineStageFlags.VertexInputBit,
                    0,
                    0,
                    null,
                    2,
                    barriers,
                    0,
                    null);

                Result endResult = vk.EndCommandBuffer(
                    commandBuffer);

                EnsureSuccess(endResult, "EndUploadCommandBuffer");

                FenceCreateInfo fenceInfo = new()
                {
                    SType = StructureType.FenceCreateInfo
                };

                Result fenceResult = vk.CreateFence(
                    _context.Device,
                    in fenceInfo,
                    null,
                    out uploadFence);

                EnsureSuccess(fenceResult, "CreateUploadFence");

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

                EnsureSuccess(submitResult, "SubmitMeshUpload");

                submitted = true;

                Result waitResult = vk.WaitForFences(
                    _context.Device,
                    1,
                    in uploadFence,
                    true,
                    ulong.MaxValue);

                EnsureSuccess(waitResult, "WaitForMeshUpload");

                completed = true;
            }
            finally
            {
                // If submission succeeded but the fence wait failed,
                // do not destroy resources while work may still be pending.
                if (submitted && !completed)
                {
                    try
                    {
                        vk.DeviceWaitIdle(_context.Device);
                    }
                    catch
                    {
                        // Device teardown may already be in progress.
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
                    // Destroying the pool also frees its command buffer.
                    vk.DestroyCommandPool(
                        _context.Device,
                        commandPool,
                        null);
                }
            }
        }

        public MeshBufferSlice GetMesh(int meshId)
        {
            EnsureInitialized();

            if (!_slices.TryGetValue(meshId, out MeshBufferSlice slice))
            {
                throw new KeyNotFoundException(
                    $"Mesh ID {meshId} was not uploaded.");
            }

            return slice;
        }

        public bool TryGetMesh(
            int meshId,
            out MeshBufferSlice slice)
        {
            EnsureInitialized();
            return _slices.TryGetValue(meshId, out slice);
        }

        private static ulong AlignUp(ulong value, ulong alignment)
        {
            ulong remainder = value % alignment;

            if (remainder == 0)
                return value;

            return checked(value + alignment - remainder);
        }

        private string BuildDiagnostics()
        {
            return string.Join(
                Environment.NewLine,
                new[]
                {
                    "===== Mesh Buffer Arena =====",
                    $"Meshes: {_slices.Count}",
                    $"Vertex Buffer: {VertexBufferSize:N0} bytes",
                    $"Index Buffer: {IndexBufferSize:N0} bytes",
                    "Vertex Upload: Completed",
                    "Index Upload: Completed",
                    "Upload Submissions: 1",
                    "Staging Buffers: Released"
                });
        }

        private void EnsureInitialized()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(MeshBufferArena));

            if (!_initialized)
                throw new InvalidOperationException(
                    "MeshBufferArena is not initialized.");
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
            _indexBuffer?.Dispose();
            _indexBuffer = null;

            _vertexBuffer?.Dispose();
            _vertexBuffer = null;

            _slices.Clear();

            VertexBufferSize = 0;
            IndexBufferSize = 0;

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
