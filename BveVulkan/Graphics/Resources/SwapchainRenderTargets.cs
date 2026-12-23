
using System;

using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;

namespace BveVulkan.Graphics.Resources
{
    public sealed unsafe class SwapchainRenderTargets : IDisposable
    {
        private readonly VulkanContext _context;
        private readonly VulkanSwapchain _swapchain;

        private ImageView[] _imageViews = Array.Empty<ImageView>();
        private Framebuffer[] _framebuffers = Array.Empty<Framebuffer>();

        private DepthAttachment[] _depthAttachments =
            Array.Empty<DepthAttachment>();

        private RenderPass _renderPass;
        private Format _depthFormat = Format.Undefined;

        private bool _initialized;
        private bool _disposed;

        public bool IsInitialized => _initialized;

        public RenderPass RenderPass
        {
            get
            {
                EnsureInitialized();
                return _renderPass;
            }
        }

        public Format DepthFormat
        {
            get
            {
                EnsureInitialized();
                return _depthFormat;
            }
        }

        public uint FramebufferCount =>
            (uint)_framebuffers.Length;

        public uint DepthAttachmentCount =>
            (uint)_depthAttachments.Length;

        public SwapchainRenderTargets(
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
                throw new ObjectDisposedException(
                    nameof(SwapchainRenderTargets));

            if (_initialized)
                throw new InvalidOperationException(
                    "SwapchainRenderTargets is already initialized.");

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized.");

            if (!_swapchain.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanSwapchain is not initialized.");

            Image[] images = _swapchain.Images;

            if (images == null || images.Length == 0)
                throw new InvalidOperationException(
                    "The swapchain contains no images.");

            Extent2D extent = _swapchain.Extent;

            if (extent.Width == 0 || extent.Height == 0)
                throw new InvalidOperationException(
                    "The swapchain extent is zero.");

            try
            {
                CreateColorImageViews(images);
                CreateDepthAttachments();
                CreateRenderPass();
                CreateFramebuffers();

                _initialized = true;

                return BuildDiagnostics();
            }
            catch
            {
                DestroyResources();
                throw;
            }
        }

        private void CreateColorImageViews(Image[] images)
        {
            _imageViews = new ImageView[images.Length];

            for (int i = 0; i < images.Length; i++)
            {
                ImageViewCreateInfo createInfo = new()
                {
                    SType = StructureType.ImageViewCreateInfo,

                    Image = images[i],
                    ViewType = ImageViewType.Type2D,
                    Format = _swapchain.ImageFormat,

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
                    out _imageViews[i]);

                EnsureSuccess(result, $"CreateColorImageView[{i}]");
            }
        }

        private void CreateDepthAttachments()
        {
            _depthFormat = SelectDepthFormat();

            _depthAttachments =
                new DepthAttachment[_imageViews.Length];

            for (int i = 0; i < _depthAttachments.Length; i++)
            {
                DepthAttachment depth =
                    new DepthAttachment(_context);

                _depthAttachments[i] = depth;

                depth.Initialize(
                    _depthFormat,
                    _swapchain.Extent);
            }
        }

        private Format SelectDepthFormat()
        {
            // Prefer 32-bit floating point depth.
            // Fall back to 24-bit and then 16-bit depth.
            Format[] candidates =
            {
                Format.D32Sfloat,
                Format.D24UnormS8Uint,
                Format.D16Unorm
            };

            foreach (Format format in candidates)
            {
                FormatProperties properties =
                    _context.Api.GetPhysicalDeviceFormatProperties(
                        _context.PhysicalDevice,
                        format);

                if ((properties.OptimalTilingFeatures &
                     FormatFeatureFlags.DepthStencilAttachmentBit) != 0)
                {
                    return format;
                }
            }

            throw new NotSupportedException(
                "No supported depth attachment format was found.");
        }

        private void CreateRenderPass()
        {
            AttachmentDescription* attachments =
                stackalloc AttachmentDescription[2];

            // Color attachment.
            attachments[0] = new AttachmentDescription
            {
                Format = _swapchain.ImageFormat,
                Samples = SampleCountFlags.Count1Bit,

                LoadOp = AttachmentLoadOp.Clear,
                StoreOp = AttachmentStoreOp.Store,

                StencilLoadOp = AttachmentLoadOp.DontCare,
                StencilStoreOp = AttachmentStoreOp.DontCare,

                InitialLayout = ImageLayout.Undefined,
                FinalLayout = ImageLayout.PresentSrcKhr
            };

            // Depth attachment.
            attachments[1] = new AttachmentDescription
            {
                Format = _depthFormat,
                Samples = SampleCountFlags.Count1Bit,

                LoadOp = AttachmentLoadOp.Clear,
                StoreOp = AttachmentStoreOp.DontCare,

                StencilLoadOp = AttachmentLoadOp.DontCare,
                StencilStoreOp = AttachmentStoreOp.DontCare,

                InitialLayout = ImageLayout.Undefined,
                FinalLayout =
                    ImageLayout.DepthStencilAttachmentOptimal
            };

            AttachmentReference colorReference = new()
            {
                Attachment = 0,
                Layout = ImageLayout.ColorAttachmentOptimal
            };

            AttachmentReference depthReference = new()
            {
                Attachment = 1,
                Layout = ImageLayout.DepthStencilAttachmentOptimal
            };

            SubpassDescription subpass = new()
            {
                PipelineBindPoint = PipelineBindPoint.Graphics,

                ColorAttachmentCount = 1,
                PColorAttachments = &colorReference,

                PDepthStencilAttachment = &depthReference
            };

            // Synchronize access to color and depth attachments
            // between consecutive render pass instances.
            SubpassDependency* dependencies =
                stackalloc SubpassDependency[2];

            dependencies[0] = new SubpassDependency
            {
                SrcSubpass = Vk.SubpassExternal,
                DstSubpass = 0,

                SrcStageMask =
                    PipelineStageFlags.ColorAttachmentOutputBit,

                DstStageMask =
                    PipelineStageFlags.ColorAttachmentOutputBit,

                SrcAccessMask = 0,

                DstAccessMask =
                    AccessFlags.ColorAttachmentWriteBit,

                DependencyFlags = 0
            };

            PipelineStageFlags depthStages =
                PipelineStageFlags.EarlyFragmentTestsBit |
                PipelineStageFlags.LateFragmentTestsBit;

            dependencies[1] = new SubpassDependency
            {
                SrcSubpass = Vk.SubpassExternal,
                DstSubpass = 0,

                SrcStageMask = depthStages,
                DstStageMask = depthStages,

                SrcAccessMask = 0,

                DstAccessMask =
                    AccessFlags.DepthStencilAttachmentWriteBit,

                DependencyFlags = 0
            };

            RenderPassCreateInfo createInfo = new()
            {
                SType = StructureType.RenderPassCreateInfo,

                AttachmentCount = 2,
                PAttachments = attachments,

                SubpassCount = 1,
                PSubpasses = &subpass,

                DependencyCount = 2,
                PDependencies = dependencies
            };

            Result result = _context.Api.CreateRenderPass(
                _context.Device,
                in createInfo,
                null,
                out _renderPass);

            EnsureSuccess(result, "CreateRenderPass");
        }

        private void CreateFramebuffers()
        {
            if (_depthAttachments.Length != _imageViews.Length)
            {
                throw new InvalidOperationException(
                    "Color/Depth attachment counts do not match.");
            }

            _framebuffers =
                new Framebuffer[_imageViews.Length];

            Extent2D extent = _swapchain.Extent;

            for (int i = 0; i < _imageViews.Length; i++)
            {
                ImageView* attachments =
                    stackalloc ImageView[2];

                attachments[0] = _imageViews[i];
                attachments[1] = _depthAttachments[i].View;

                FramebufferCreateInfo createInfo = new()
                {
                    SType = StructureType.FramebufferCreateInfo,

                    RenderPass = _renderPass,

                    AttachmentCount = 2,
                    PAttachments = attachments,

                    Width = extent.Width,
                    Height = extent.Height,

                    Layers = 1
                };

                Result result = _context.Api.CreateFramebuffer(
                    _context.Device,
                    in createInfo,
                    null,
                    out _framebuffers[i]);

                EnsureSuccess(result, $"CreateFramebuffer[{i}]");
            }
        }

        public Framebuffer GetFramebuffer(uint imageIndex)
        {
            EnsureInitialized();

            if (imageIndex >= (uint)_framebuffers.Length)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(imageIndex));
            }

            return _framebuffers[imageIndex];
        }

        private string BuildDiagnostics()
        {
            return string.Join(
                Environment.NewLine,
                new[]
                {
                    "===== Swapchain Render Targets =====",
                    $"Color Image Views: {_imageViews.Length}",
                    $"Depth Format: {_depthFormat}",
                    $"Depth Attachments: {_depthAttachments.Length}",
                    "Render Pass: Created",
                    $"Framebuffers: {_framebuffers.Length}"
                });
        }

        private void EnsureInitialized()
        {
            if (!_initialized)
                throw new InvalidOperationException(
                    "SwapchainRenderTargets is not initialized.");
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
                // Framebuffers depend on the RenderPass and all views.
                for (int i = 0; i < _framebuffers.Length; i++)
                {
                    if (_framebuffers[i].Handle != 0)
                    {
                        _context.Api.DestroyFramebuffer(
                            _context.Device,
                            _framebuffers[i],
                            null);
                    }
                }

                _framebuffers = Array.Empty<Framebuffer>();

                if (_renderPass.Handle != 0)
                {
                    _context.Api.DestroyRenderPass(
                        _context.Device,
                        _renderPass,
                        null);
                }

                _renderPass = default;

                // Destroy depth views/images/memory.
                for (int i = 0; i < _depthAttachments.Length; i++)
                {
                    _depthAttachments[i]?.Dispose();
                }

                // Destroy swapchain image views.
                for (int i = 0; i < _imageViews.Length; i++)
                {
                    if (_imageViews[i].Handle != 0)
                    {
                        _context.Api.DestroyImageView(
                            _context.Device,
                            _imageViews[i],
                            null);
                    }
                }
            }

            _framebuffers = Array.Empty<Framebuffer>();
            _depthAttachments = Array.Empty<DepthAttachment>();
            _imageViews = Array.Empty<ImageView>();

            _renderPass = default;
            _depthFormat = Format.Undefined;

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
