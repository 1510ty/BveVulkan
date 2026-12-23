
using System;
using System.Collections.Generic;
using System.IO;
using BveVulkan.Diagnostics;
using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;
using BveVulkan.Graphics.Resources;
using BveVulkan.Graphics.Commands;
using BveVulkan.Graphics.Pipeline;
using Buffer = Silk.NET.OpenGL.Buffer;

namespace BveVulkan.Graphics
{
    public sealed class VulkanRenderer : IDisposable
    {
        private VulkanContext _context;
        private VulkanSwapchain _swapchain;
        private SwapchainRenderTargets _renderTargets;
        private FrameResources _frames;

        public VulkanContext Context => _context;
        public VulkanSwapchain Swapchain => _swapchain;
        public SwapchainRenderTargets RenderTargets => _renderTargets;
        public FrameResources Frames => _frames;
        
        
        private MeshBufferArena _meshBufferArena;
        
        private TextureCache _textureCache;

        private IReadOnlyList<ModelRenderData> _modelRenderData;

        private Dictionary<int, ModelRenderData> _modelRenderDataByIndex =
            new Dictionary<int, ModelRenderData>();

        private readonly Dictionary<int, MeshUploadData> _meshUploadDataById =
            new Dictionary<int, MeshUploadData>();

        private int _uploadedMeshSetVersion = -1;
        private int _uploadedD3D9TextureCount = -1;
        private FrameSnapshot _pendingFrameSnapshot;
        
        private GraphicsPipeline _graphicsPipeline;

        private IReadOnlyList<MeshDrawCall> _drawCalls;

        public bool HasMeshAssets =>
            _meshBufferArena != null &&
            _meshBufferArena.IsInitialized;

        public MeshBufferArena MeshBuffers => _meshBufferArena;


        public bool SwapchainRecreationRequired { get; private set; }

        public string Initialize(
    IntPtr hwnd,
    uint width,
    uint height)
{
    if (_context != null)
        throw new InvalidOperationException(
            "VulkanRenderer is already initialized.");

    VulkanContext context = new();
    VulkanSwapchain swapchain = null;
    SwapchainRenderTargets renderTargets = null;
    FrameResources frames = null;
    GraphicsPipeline graphicsPipeline = null;
    TextureCache textureCache = null;

    try
    {
        string contextDiagnostics =
            context.Initialize(hwnd);

        swapchain = new VulkanSwapchain(context);

        string swapchainDiagnostics =
            swapchain.Initialize(width, height);

        renderTargets = new SwapchainRenderTargets(
            context,
            swapchain);

        string renderTargetDiagnostics =
            renderTargets.Initialize();

        graphicsPipeline = new GraphicsPipeline(
            context,
            renderTargets);

        string pipelineDiagnostics =
            graphicsPipeline.Initialize();

        textureCache = new TextureCache(
            context,
            graphicsPipeline.TextureDescriptorSetLayout);

        textureCache.Initialize();

        frames = new FrameResources(
            context,
            swapchain);

        string frameDiagnostics =
            frames.Initialize();

        _context = context;
        _swapchain = swapchain;
        _renderTargets = renderTargets;
        _graphicsPipeline = graphicsPipeline;
        _textureCache = textureCache;
        _frames = frames;

        return string.Join(
            Environment.NewLine,
            contextDiagnostics,
            swapchainDiagnostics,
            renderTargetDiagnostics,
            pipelineDiagnostics,
            frameDiagnostics);
    }
    catch
    {
        textureCache?.Dispose();
        graphicsPipeline?.Dispose();
        frames?.Dispose();
        renderTargets?.Dispose();
        swapchain?.Dispose();
        context.Dispose();

        throw;
    }
}
        
        internal void SetFrameSnapshot(FrameSnapshot snapshot)
        {
            _pendingFrameSnapshot = snapshot;
        }

        public unsafe void RenderFrame()
        {
            if (_context == null ||
                !_context.IsInitialized ||
                _swapchain == null ||
                !_swapchain.IsInitialized ||
                _renderTargets == null ||
                !_renderTargets.IsInitialized ||
                _frames == null ||
                !_frames.IsInitialized)
            {
                throw new InvalidOperationException(
                    "VulkanRenderer is not initialized.");
            }

            Vk vk = _context.Api;

            // --------------------------------------------------
            // 1. Wait for this frame slot to become available.
            // --------------------------------------------------

            Fence frameFence =
                _frames.GetCurrentInFlightFence();

            Result waitResult = vk.WaitForFences(
                _context.Device,
                1,
                in frameFence,
                true,
                ulong.MaxValue);

            EnsureSuccess(waitResult, "WaitForFences");
            
            // Scenario.Drawで収集された最新フレームをメモリから反映する。
            ProcessPendingFrameSnapshot();

            // --------------------------------------------------
            // 2. Acquire a swapchain image.
            // --------------------------------------------------

            Semaphore imageAvailable =
                _frames.GetCurrentImageAvailableSemaphore();

            uint imageIndex = 0;

            Result acquireResult =
                _context.SwapchainApi.AcquireNextImage(
                    _context.Device,
                    _swapchain.Handle,
                    ulong.MaxValue,
                    imageAvailable,
                    default,
                    ref imageIndex);

            if (acquireResult == Result.ErrorOutOfDateKhr)
            {
                SwapchainRecreationRequired = true;

                throw new InvalidOperationException(
                    "Swapchain is out of date. " +
                    "Swapchain recreation is not implemented yet.");
            }

            if (acquireResult != Result.Success &&
                acquireResult != Result.SuboptimalKhr)
            {
                EnsureSuccess(acquireResult, "AcquireNextImage");
            }

            if (acquireResult == Result.SuboptimalKhr)
                SwapchainRecreationRequired = true;

            if (imageIndex >= (uint)_swapchain.Images.Length)
            {
                throw new InvalidOperationException(
                    $"AcquireNextImage returned invalid image index: {imageIndex}");
            }

            // --------------------------------------------------
            // 3. Record commands for the acquired image.
            // --------------------------------------------------

            CommandBuffer commandBuffer =
                _frames.GetCurrentCommandBuffer();

            RecordFrame(commandBuffer, imageIndex);

            // --------------------------------------------------
            // 4. Submit to the graphics queue.
            // --------------------------------------------------

            // Acquire Semaphore is indexed by frame.
            // Present Semaphore is indexed by swapchain image.
            Semaphore presentComplete =
                _frames.GetPresentSemaphore(imageIndex);

            Semaphore* waitSemaphores =
                stackalloc Semaphore[1];

            PipelineStageFlags* waitStages =
                stackalloc PipelineStageFlags[1];

            CommandBuffer* commandBuffers =
                stackalloc CommandBuffer[1];

            Semaphore* signalSemaphores =
                stackalloc Semaphore[1];

            waitSemaphores[0] = imageAvailable;

            waitStages[0] =
                PipelineStageFlags.ColorAttachmentOutputBit;

            commandBuffers[0] = commandBuffer;

            signalSemaphores[0] = presentComplete;

            SubmitInfo submitInfo = new()
            {
                SType = StructureType.SubmitInfo,

                WaitSemaphoreCount = 1,
                PWaitSemaphores = waitSemaphores,
                PWaitDstStageMask = waitStages,

                CommandBufferCount = 1,
                PCommandBuffers = commandBuffers,

                SignalSemaphoreCount = 1,
                PSignalSemaphores = signalSemaphores
            };

            // FenceはSubmit直前にResetする。
            // Acquire失敗などでFenceが未Signaledのまま
            // 放置されることを避ける。
            Result resetResult = vk.ResetFences(
                _context.Device,
                1,
                in frameFence);

            EnsureSuccess(resetResult, "ResetFences");

            Result submitResult = vk.QueueSubmit(
                _context.GraphicsQueue,
                1,
                in submitInfo,
                frameFence);

            EnsureSuccess(submitResult, "QueueSubmit");

            // Submitが成功したので次のFrame slotへ進む。
            _frames.AdvanceFrame();

            // --------------------------------------------------
            // 5. Present the rendered image.
            // --------------------------------------------------

            
            SwapchainKHR* swapchains =
                stackalloc SwapchainKHR[1];

            swapchains[0] = _swapchain.Handle;

            PresentInfoKHR presentInfo = new()
            {
                SType = StructureType.PresentInfoKhr,

                WaitSemaphoreCount = 1,
                PWaitSemaphores = signalSemaphores,

                SwapchainCount = 1,
                PSwapchains = swapchains,

                PImageIndices = &imageIndex
            };

            Result presentResult =
                _context.SwapchainApi.QueuePresent(
                    _context.PresentQueue,
                    in presentInfo);

            if (presentResult == Result.SuboptimalKhr ||
                presentResult == Result.ErrorOutOfDateKhr)
            {
                SwapchainRecreationRequired = true;

                if (presentResult == Result.ErrorOutOfDateKhr)
                {
                    throw new InvalidOperationException(
                        "QueuePresent failed: swapchain is out of date.");
                }

                return;
            }

            EnsureSuccess(presentResult, "QueuePresent");
        }

        
        private unsafe void RecordFrame(
    CommandBuffer commandBuffer,
    uint imageIndex)
{
    Vk vk = _context.Api;

    Result resetResult = vk.ResetCommandBuffer(
        commandBuffer,
        default);

    EnsureSuccess(resetResult, "ResetCommandBuffer");

    CommandBufferBeginInfo beginInfo = new()
    {
        SType = StructureType.CommandBufferBeginInfo,
        Flags = CommandBufferUsageFlags.OneTimeSubmitBit
    };

    Result beginResult = vk.BeginCommandBuffer(
        commandBuffer,
        in beginInfo);

    EnsureSuccess(beginResult, "BeginCommandBuffer");

    ClearValue* clearValues = stackalloc ClearValue[2];

    clearValues[0] = new ClearValue
    {
        Color = new ClearColorValue
        {
            Float32_0 = 0.05f,
            Float32_1 = 0.10f,
            Float32_2 = 0.35f,
            Float32_3 = 1.0f
        }
    };

    clearValues[1] = new ClearValue
    {
        DepthStencil = new ClearDepthStencilValue
        {
            Depth = 1.0f,
            Stencil = 0
        }
    };

    RenderPassBeginInfo renderPassInfo = new()
    {
        SType = StructureType.RenderPassBeginInfo,

        RenderPass = _renderTargets.RenderPass,

        Framebuffer =
            _renderTargets.GetFramebuffer(imageIndex),

        RenderArea = new Rect2D
        {
            Offset = new Offset2D
            {
                X = 0,
                Y = 0
            },
            Extent = _swapchain.Extent
        },

        ClearValueCount = 2,
        PClearValues = clearValues
    };

    vk.CmdBeginRenderPass(
        commandBuffer,
        in renderPassInfo,
        SubpassContents.Inline);

    if (_graphicsPipeline != null &&
        _graphicsPipeline.IsInitialized &&
        HasMeshAssets &&
        _drawCalls != null &&
        _drawCalls.Count > 0)
    {
        RecordMeshDrawCalls(commandBuffer);
    }

    vk.CmdEndRenderPass(commandBuffer);

    Result endResult = vk.EndCommandBuffer(commandBuffer);

    EnsureSuccess(endResult, "EndCommandBuffer");
}
        
        
        
        private unsafe void RecordMeshDrawCalls(
    CommandBuffer commandBuffer)
{
    Vk vk = _context.Api;

    Viewport viewport = new()
    {
        X = 0.0f,
        Y = (float)_swapchain.Extent.Height,
        Width = (float)_swapchain.Extent.Width,
        Height = -(float)_swapchain.Extent.Height,
        MinDepth = 0.0f,
        MaxDepth = 1.0f
    };

    Rect2D scissor = new()
    {
        Offset = new Offset2D
        {
            X = 0,
            Y = 0
        },
        Extent = _swapchain.Extent
    };

    vk.CmdSetViewport(commandBuffer, 0, 1, &viewport);
    vk.CmdSetScissor(commandBuffer, 0, 1, &scissor);

    Silk.NET.Vulkan.Buffer* vertexBuffers =
        stackalloc Silk.NET.Vulkan.Buffer[1];

    ulong* vertexOffsets = stackalloc ulong[1];

    Silk.NET.Vulkan.Buffer vertexBuffer =
        _meshBufferArena.VertexBuffer;

    Silk.NET.Vulkan.Buffer indexBuffer =
        _meshBufferArena.IndexBuffer;

    vertexBuffers[0] = vertexBuffer;

    float* drawConstants = stackalloc float[20];
    float* mvp = drawConstants;

    bool? currentSkipZWrite = null;

    foreach (MeshDrawCall draw in _drawCalls)
    {
        if (!_modelRenderDataByIndex.TryGetValue(
            draw.ModelIndex,
            out ModelRenderData model))
        {
            throw new InvalidDataException(
                $"Missing ModelRenderData for Model {draw.ModelIndex}.");
        }

        if (model.MeshIndex != draw.MeshIndex)
        {
            throw new InvalidDataException(
                $"Mesh mismatch at Draw {draw.Sequence}. " +
                $"Draw={draw.MeshIndex}, Model={model.MeshIndex}");
        }

        MeshBufferSlice slice =
            _meshBufferArena.GetMesh(draw.MeshIndex);

        if (slice.IndexCount == 0)
            continue;


        // Bind the current Mesh buffers.
        vertexOffsets[0] = slice.VertexOffset;

        vk.CmdBindVertexBuffers(
            commandBuffer,
            0,
            1,
            vertexBuffers,
            vertexOffsets);

        vk.CmdBindIndexBuffer(
            commandBuffer,
            indexBuffer,
            slice.IndexOffset,
            IndexType.Uint16);

        BuildMvp(
            draw.World,
            draw.View,
            draw.Projection,
            mvp);

        // vk.CmdPushConstants(
        //     commandBuffer,
        //     _graphicsPipeline.Layout,
        //     ShaderStageFlags.VertexBit,
        //     0,
        //     64,
        //     mvp);

        // If Attribute Table is unavailable, retain the
        // previous whole-Mesh fallback behavior.
        if (model.Subsets.Count == 0)
        {
            bool disableDepthWrite = draw.SkipZWrite;

            if (!currentSkipZWrite.HasValue ||
                currentSkipZWrite.Value != disableDepthWrite)
            {
                Silk.NET.Vulkan.Pipeline pipeline =
                    disableDepthWrite
                        ? _graphicsPipeline.DepthWriteDisabledHandle
                        : _graphicsPipeline.Handle;

                vk.CmdBindPipeline(
                    commandBuffer,
                    PipelineBindPoint.Graphics,
                    pipeline);

                currentSkipZWrite = disableDepthWrite;
            }

            DescriptorSet fallback =
                _textureCache.DefaultTexture.DescriptorSet;

            vk.CmdBindDescriptorSets(
                commandBuffer,
                PipelineBindPoint.Graphics,
                _graphicsPipeline.Layout,
                0,
                1,
                &fallback,
                0,
                null);

            drawConstants[16] = 1.0f;
            drawConstants[17] = 1.0f;
            drawConstants[18] = 1.0f;
            drawConstants[19] = 1.0f;

            vk.CmdPushConstants(
                commandBuffer,
                _graphicsPipeline.Layout,
                ShaderStageFlags.VertexBit |
                ShaderStageFlags.FragmentBit,
                0,
                80,
                drawConstants);
            
            vk.CmdDrawIndexed(
                commandBuffer,
                slice.IndexCount,
                1,
                0,
                0,
                0);

            continue;
        }

        // Draw each Attribute Table range independently.
        foreach (MeshSubsetData subset in model.Subsets)
        {
            if (subset.FaceCount == 0)
                continue;

            ulong faceEnd =
                (ulong)subset.FaceStart + subset.FaceCount;

            if (faceEnd > slice.IndexCount / 3UL)
            {
                throw new InvalidDataException(
                    $"Subset {subset.AttributeId} exceeds Mesh " +
                    $"{draw.MeshIndex} index range.");
            }

            TextureResource texture =
                _textureCache.GetBySourcePointer(
                    subset.TexturePointer);

// Respect BVE's per-draw Z-write decision.
            // Do not disable depth writes merely because a texture contains
            // transparent texels: that makes every opaque texel on the same
            // surface fail to occlude later geometry, allowing distant models
            // to appear through foreground objects.
            bool disableDepthWrite = draw.SkipZWrite;

            if (!currentSkipZWrite.HasValue ||
                currentSkipZWrite.Value != disableDepthWrite)
            {
                Silk.NET.Vulkan.Pipeline pipeline =
                    disableDepthWrite
                        ? _graphicsPipeline.DepthWriteDisabledHandle
                        : _graphicsPipeline.Handle;

                vk.CmdBindPipeline(
                    commandBuffer,
                    PipelineBindPoint.Graphics,
                    pipeline);

                currentSkipZWrite = disableDepthWrite;
            }

            DescriptorSet descriptorSet =
                texture.DescriptorSet;

            vk.CmdBindDescriptorSets(
                commandBuffer,
                PipelineBindPoint.Graphics,
                _graphicsPipeline.Layout,
                0,
                1,
                &descriptorSet,
                0,
                null);

            // Material Diffuse RGBA.
            drawConstants[16] = subset.DiffuseColor.R;
            drawConstants[17] = subset.DiffuseColor.G;
            drawConstants[18] = subset.DiffuseColor.B;
            drawConstants[19] = subset.DiffuseColor.A;

            vk.CmdPushConstants(
                commandBuffer,
                _graphicsPipeline.Layout,
                ShaderStageFlags.VertexBit |
                ShaderStageFlags.FragmentBit,
                0,
                80,
                drawConstants);

            uint indexCount =
                checked(subset.FaceCount * 3);

            uint firstIndex =
                checked(subset.FaceStart * 3);

            vk.CmdDrawIndexed(
                commandBuffer,
                indexCount,
                1,
                firstIndex,
                0,
                0);
        }
    }
}
        
        private static unsafe void BuildMvp(
            float[] world,
            float[] view,
            float[] projection,
            float* destination)
        {
            if (world == null || world.Length != 16 ||
                view == null || view.Length != 16 ||
                projection == null || projection.Length != 16)
            {
                throw new InvalidDataException(
                    "Invalid D3D transform matrix.");
            }

            fixed (float* worldPointer = world)
            fixed (float* viewPointer = view)
            fixed (float* projectionPointer = projection)
            {
                float* worldView = stackalloc float[16];

                MultiplyMatrix(
                    worldPointer,
                    viewPointer,
                    worldView);

                MultiplyMatrix(
                    worldView,
                    projectionPointer,
                    destination);
            }
        }

        private static unsafe void MultiplyMatrix(
            float* left,
            float* right,
            float* result)
        {
            for (int row = 0; row < 4; row++)
            {
                for (int column = 0; column < 4; column++)
                {
                    float value = 0.0f;

                    for (int k = 0; k < 4; k++)
                    {
                        value +=
                            left[row * 4 + k] *
                            right[k * 4 + column];
                    }

                    result[row * 4 + column] = value;
                }
            }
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

        public void Dispose()
        {
            if (_context != null && _context.IsInitialized)
            {
                try
                {
                    // Shutdown時のみDeviceWaitIdleを実行。
                    _context.Api.DeviceWaitIdle(_context.Device);
                }
                catch
                {
                    // 後続のリソース解放は続行する。
                }
            }

            // Descriptor sets and images must be released before their
            // descriptor-set layout owner (GraphicsPipeline).
            _textureCache?.Dispose();
            _textureCache = null;

            _graphicsPipeline?.Dispose();
            _graphicsPipeline = null;

            _drawCalls = null;
            _modelRenderData = null;
            _modelRenderDataByIndex.Clear();
            _pendingFrameSnapshot = null;
            _meshUploadDataById.Clear();

            _meshBufferArena?.Dispose();
            _meshBufferArena = null;

            _uploadedMeshSetVersion = -1;
            _uploadedD3D9TextureCount = -1;
            
            // 所有関係と逆順で解放する。
            _frames?.Dispose();
            _frames = null;

            _renderTargets?.Dispose();
            _renderTargets = null;

            _swapchain?.Dispose();
            _swapchain = null;

            _context?.Dispose();
            _context = null;

            SwapchainRecreationRequired = false;
        }
        
        
        private void ProcessPendingFrameSnapshot()
        {
            FrameSnapshot snapshot = _pendingFrameSnapshot;

            if (snapshot == null)
                return;

            _pendingFrameSnapshot = null;

            // Per-frame data: the draw list and the model subset table.
            _drawCalls = snapshot.DrawCalls;
            _modelRenderData = snapshot.Models;

            Dictionary<int, ModelRenderData> modelMap =
                new Dictionary<int, ModelRenderData>(
                    snapshot.Models.Count);

            foreach (ModelRenderData model in snapshot.Models)
            {
                if (modelMap.ContainsKey(model.ModelIndex))
                {
                    throw new InvalidOperationException(
                        $"Duplicate Model Index: {model.ModelIndex}");
                }

                modelMap.Add(model.ModelIndex, model);
            }

            _modelRenderDataByIndex = modelMap;

            // Texture images are cached on the D3D9 side by COM pointer.
            // Upload only when a previously unseen texture was discovered.
            int d3dTextureCount = D3D9TextureCache.Count;

            if (d3dTextureCount != _uploadedD3D9TextureCount)
            {
                IReadOnlyList<D3D9TextureImage> textureImages =
                    D3D9TextureCache.Snapshot();

                foreach (D3D9TextureImage textureImage in textureImages)
                    _textureCache.GetOrCreate(textureImage);

                _uploadedD3D9TextureCount = d3dTextureCount;
            }

            // Mesh bytes remain in CPU memory after their first read.
            // Rebuild the packed arena only when the set of discovered meshes
            // changes; ordinary frames never re-read or re-upload them.
            if (snapshot.MeshSetVersion != _uploadedMeshSetVersion)
            {
                foreach (MeshUploadData mesh in snapshot.AllMeshes)
                    _meshUploadDataById[mesh.MeshId] = mesh;

                if (_meshUploadDataById.Count > 0)
                {
                    List<MeshUploadData> allMeshes =
                        new List<MeshUploadData>(
                            _meshUploadDataById.Values);

                    allMeshes.Sort(
                        (a, b) => a.MeshId.CompareTo(b.MeshId));

                    MeshBufferArena candidate =
                        new MeshBufferArena(_context);

                    try
                    {
                        candidate.Initialize(allMeshes);

                        MeshBufferArena previous = _meshBufferArena;

                        if (previous != null)
                        {
                            // The old arena may still be referenced by one
                            // of the in-flight frames. Wait only on the rare
                            // event that a new mesh forces an arena rebuild.
                            EnsureSuccess(
                                _context.Api.DeviceWaitIdle(_context.Device),
                                "DeviceWaitIdleBeforeMeshArenaReplace");
                        }

                        _meshBufferArena = candidate;
                        candidate = null;
                        previous?.Dispose();
                    }
                    finally
                    {
                        candidate?.Dispose();
                    }
                }

                _uploadedMeshSetVersion = snapshot.MeshSetVersion;
            }
        }
    }
}
