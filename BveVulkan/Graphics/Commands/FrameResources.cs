
using System;

using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;

namespace BveVulkan.Graphics.Commands
{
    public sealed unsafe class FrameResources : IDisposable
    {
        public const int MaxFramesInFlight = 2;

        private readonly VulkanContext _context;
        private readonly VulkanSwapchain _swapchain;

        private CommandPool _commandPool;

        private CommandBuffer[] _commandBuffers =
            Array.Empty<CommandBuffer>();

        private Semaphore[] _imageAvailableSemaphores =
            Array.Empty<Semaphore>();

        private Fence[] _inFlightFences =
            Array.Empty<Fence>();

        // Present待ちSemaphoreはフレーム番号ではなく
        // Swapchain Image番号で管理する。
        private Semaphore[] _presentSemaphores =
            Array.Empty<Semaphore>();

        private int _currentFrameIndex;

        private bool _initialized;
        private bool _disposed;

        public bool IsInitialized => _initialized;

        public int CurrentFrameIndex
        {
            get
            {
                EnsureInitialized();
                return _currentFrameIndex;
            }
        }

        public FrameResources(
            VulkanContext context,
            VulkanSwapchain swapchain)
        {
            _context = context
                ?? throw new ArgumentNullException(nameof(context));

            _swapchain = swapchain
                ?? throw new ArgumentNullException(nameof(swapchain));
        }

        public string Initialize()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(FrameResources));

            if (_initialized)
                throw new InvalidOperationException(
                    "FrameResources is already initialized.");

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized.");

            if (!_swapchain.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanSwapchain is not initialized.");

            int imageCount = _swapchain.Images.Length;

            if (imageCount == 0)
                throw new InvalidOperationException(
                    "Swapchain has no images.");

            try
            {
                CreateCommandPool();
                AllocateCommandBuffers();

                CreateFrameSynchronization();
                CreatePresentSemaphores(imageCount);

                _currentFrameIndex = 0;
                _initialized = true;

                return BuildDiagnostics();
            }
            catch
            {
                DestroyResources();
                throw;
            }
        }

        private void CreateCommandPool()
        {
            CommandPoolCreateInfo createInfo = new()
            {
                SType = StructureType.CommandPoolCreateInfo,

                Flags = CommandPoolCreateFlags.ResetCommandBufferBit,

                QueueFamilyIndex =
                    _context.GraphicsQueueFamilyIndex
            };

            Result result = _context.Api.CreateCommandPool(
                _context.Device,
                in createInfo,
                null,
                out _commandPool);

            EnsureSuccess(result, "CreateCommandPool");
        }

        private void AllocateCommandBuffers()
        {
            _commandBuffers =
                new CommandBuffer[MaxFramesInFlight];

            CommandBufferAllocateInfo allocateInfo = new()
            {
                SType = StructureType.CommandBufferAllocateInfo,

                CommandPool = _commandPool,

                Level = CommandBufferLevel.Primary,

                CommandBufferCount =
                    (uint)_commandBuffers.Length
            };

            fixed (CommandBuffer* commandBuffersPtr = _commandBuffers)
            {
                Result result =
                    _context.Api.AllocateCommandBuffers(
                        _context.Device,
                        in allocateInfo,
                        commandBuffersPtr);

                EnsureSuccess(result, "AllocateCommandBuffers");
            }
        }

        private void CreateFrameSynchronization()
        {
            _imageAvailableSemaphores =
                new Semaphore[MaxFramesInFlight];

            _inFlightFences =
                new Fence[MaxFramesInFlight];

            SemaphoreCreateInfo semaphoreInfo = new()
            {
                SType = StructureType.SemaphoreCreateInfo
            };

            // 最初のフレームでは待ち対象が存在しないため、
            // FenceはSignaled状態で作成する。
            FenceCreateInfo fenceInfo = new()
            {
                SType = StructureType.FenceCreateInfo,

                Flags = FenceCreateFlags.SignaledBit
            };

            for (int i = 0; i < MaxFramesInFlight; i++)
            {
                Result semaphoreResult =
                    _context.Api.CreateSemaphore(
                        _context.Device,
                        in semaphoreInfo,
                        null,
                        out _imageAvailableSemaphores[i]);

                EnsureSuccess(
                    semaphoreResult,
                    $"CreateImageAvailableSemaphore[{i}]");

                Result fenceResult =
                    _context.Api.CreateFence(
                        _context.Device,
                        in fenceInfo,
                        null,
                        out _inFlightFences[i]);

                EnsureSuccess(
                    fenceResult,
                    $"CreateInFlightFence[{i}]");
            }
        }

        private void CreatePresentSemaphores(int imageCount)
        {
            _presentSemaphores = new Semaphore[imageCount];

            SemaphoreCreateInfo createInfo = new()
            {
                SType = StructureType.SemaphoreCreateInfo
            };

            for (int i = 0; i < imageCount; i++)
            {
                Result result = _context.Api.CreateSemaphore(
                    _context.Device,
                    in createInfo,
                    null,
                    out _presentSemaphores[i]);

                EnsureSuccess(
                    result,
                    $"CreatePresentSemaphore[{i}]");
            }
        }

        public CommandBuffer GetCurrentCommandBuffer()
        {
            EnsureInitialized();

            return _commandBuffers[_currentFrameIndex];
        }

        public Semaphore GetCurrentImageAvailableSemaphore()
        {
            EnsureInitialized();

            return _imageAvailableSemaphores[_currentFrameIndex];
        }

        public Fence GetCurrentInFlightFence()
        {
            EnsureInitialized();

            return _inFlightFences[_currentFrameIndex];
        }

        public Semaphore GetPresentSemaphore(uint imageIndex)
        {
            EnsureInitialized();

            if (imageIndex >= (uint)_presentSemaphores.Length)
                throw new ArgumentOutOfRangeException(nameof(imageIndex));

            return _presentSemaphores[imageIndex];
        }

        public void AdvanceFrame()
        {
            EnsureInitialized();

            _currentFrameIndex =
                (_currentFrameIndex + 1) % MaxFramesInFlight;
        }

        private string BuildDiagnostics()
        {
            return string.Join(
                Environment.NewLine,
                new[]
                {
                    "===== Frame Resources =====",
                    $"Frames In Flight: {MaxFramesInFlight}",
                    $"Command Buffers: {_commandBuffers.Length}",
                    $"Acquire Semaphores: {_imageAvailableSemaphores.Length}",
                    $"In-Flight Fences: {_inFlightFences.Length}",
                    $"Present Semaphores: {_presentSemaphores.Length}",
                    "Command Pool: Created"
                });
        }

        private void EnsureInitialized()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(FrameResources));

            if (!_initialized)
                throw new InvalidOperationException(
                    "FrameResources is not initialized.");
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
                for (int i = 0; i < _presentSemaphores.Length; i++)
                {
                    if (_presentSemaphores[i].Handle != 0)
                    {
                        _context.Api.DestroySemaphore(
                            _context.Device,
                            _presentSemaphores[i],
                            null);
                    }
                }

                for (int i = 0; i < _imageAvailableSemaphores.Length; i++)
                {
                    if (_imageAvailableSemaphores[i].Handle != 0)
                    {
                        _context.Api.DestroySemaphore(
                            _context.Device,
                            _imageAvailableSemaphores[i],
                            null);
                    }
                }

                for (int i = 0; i < _inFlightFences.Length; i++)
                {
                    if (_inFlightFences[i].Handle != 0)
                    {
                        _context.Api.DestroyFence(
                            _context.Device,
                            _inFlightFences[i],
                            null);
                    }
                }

                // CommandBufferはCommandPoolの所有物。
                // CommandPoolの破棄時にまとめて解放する。
                if (_commandPool.Handle != 0)
                {
                    _context.Api.DestroyCommandPool(
                        _context.Device,
                        _commandPool,
                        null);
                }
            }

            _commandPool = default;

            _commandBuffers = Array.Empty<CommandBuffer>();
            _imageAvailableSemaphores = Array.Empty<Semaphore>();
            _inFlightFences = Array.Empty<Fence>();
            _presentSemaphores = Array.Empty<Semaphore>();

            _currentFrameIndex = 0;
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
