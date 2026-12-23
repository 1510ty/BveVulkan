
using System;
using System.Collections.Generic;

using Silk.NET.Vulkan;

using BveVulkan.Graphics.Core;

namespace BveVulkan.Graphics.Resources
{
    public sealed unsafe class TextureCache : IDisposable
    {
        private const uint MaxTextures = 4096;

        private readonly VulkanContext _context;
        private readonly DescriptorSetLayout _descriptorSetLayout;

        private readonly Dictionary<IntPtr, TextureResource> _textures =
            new Dictionary<IntPtr, TextureResource>();

        private TextureResource _defaultTexture;

        private DescriptorPool _descriptorPool;
        private Sampler _sampler;

        private bool _initialized;
        private bool _disposed;

        public bool IsInitialized => _initialized;

        public int Count => _textures.Count;

        public TextureResource DefaultTexture
        {
            get
            {
                EnsureInitialized();
                return _defaultTexture;
            }
        }

        public TextureCache(
            VulkanContext context,
            DescriptorSetLayout descriptorSetLayout)
        {
            _context = context ??
                throw new ArgumentNullException(nameof(context));

            _descriptorSetLayout = descriptorSetLayout;
        }

        public void Initialize()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TextureCache));

            if (_initialized)
                throw new InvalidOperationException(
                    "TextureCache is already initialized.");

            if (!_context.IsInitialized)
                throw new InvalidOperationException(
                    "VulkanContext is not initialized.");

            if (_descriptorSetLayout.Handle == 0)
                throw new ArgumentException(
                    "DescriptorSetLayout is invalid.");

            try
            {
                CreateSampler();
                CreateDescriptorPool();

                // 1x1 opaque white texture for materials
                // without an assigned texture.
                byte[] whitePixel =
                {
                    255, 255, 255, 255
                };

                D3D9TextureImage fallbackImage =
                    new D3D9TextureImage(
                        IntPtr.Zero,
                        1,
                        1,
                        "RGBA8",
                        whitePixel);

                _defaultTexture =
                    CreateTexture(fallbackImage);

                _initialized = true;
            }
            catch
            {
                DestroyResources();
                throw;
            }
        }

        internal TextureResource GetOrCreate(
            D3D9TextureImage source)
        {
            EnsureInitialized();

            if (source == null)
                return _defaultTexture;

            if (source.SourcePointer == IntPtr.Zero)
                return _defaultTexture;

            if (_textures.TryGetValue(
                source.SourcePointer,
                out TextureResource cached))
            {
                return cached;
            }

            if ((uint)_textures.Count >= MaxTextures - 1)
            {
                throw new InvalidOperationException(
                    $"Texture cache limit reached: {MaxTextures}");
            }

            TextureResource created = CreateTexture(source);

            _textures.Add(
                source.SourcePointer,
                created);

            return created;
        }
        
        public TextureResource GetBySourcePointer(
            IntPtr sourcePointer)
        {
            EnsureInitialized();

            if (sourcePointer == IntPtr.Zero)
                return _defaultTexture;

            if (_textures.TryGetValue(
                    sourcePointer,
                    out TextureResource texture))
            {
                return texture;
            }

            return _defaultTexture;
        }

        private TextureResource CreateTexture(
            D3D9TextureImage source)
        {
            GpuImage image = new GpuImage(_context);

            try
            {
                image.Initialize(
                    checked((uint)source.Width),
                    checked((uint)source.Height));

                image.Upload(source.Rgba8);

                DescriptorSet descriptorSet =
                    AllocateDescriptorSet();

                UpdateDescriptorSet(
                    descriptorSet,
                    image.View);

                return new TextureResource(
                    source.SourcePointer,
                    image,
                    descriptorSet,
                    source.HasTransparency);
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        private void CreateSampler()
        {
            SamplerCreateInfo createInfo = new()
            {
                SType = StructureType.SamplerCreateInfo,

                MagFilter = Filter.Linear,
                MinFilter = Filter.Linear,

                MipmapMode = SamplerMipmapMode.Linear,

                AddressModeU = SamplerAddressMode.Repeat,
                AddressModeV = SamplerAddressMode.Repeat,
                AddressModeW = SamplerAddressMode.Repeat,

                MipLodBias = 0.0f,

                AnisotropyEnable = false,
                MaxAnisotropy = 1.0f,

                CompareEnable = false,
                CompareOp = CompareOp.Always,

                MinLod = 0.0f,
                MaxLod = 0.0f,

                BorderColor = BorderColor.FloatOpaqueWhite,

                UnnormalizedCoordinates = false
            };

            Result result = _context.Api.CreateSampler(
                _context.Device,
                in createInfo,
                null,
                out _sampler);

            EnsureSuccess(result, "CreateTextureSampler");
        }

        private void CreateDescriptorPool()
        {
            DescriptorPoolSize poolSize = new()
            {
                Type = DescriptorType.CombinedImageSampler,
                DescriptorCount = MaxTextures
            };

            DescriptorPoolCreateInfo createInfo = new()
            {
                SType = StructureType.DescriptorPoolCreateInfo,

                MaxSets = MaxTextures,

                PoolSizeCount = 1,
                PPoolSizes = &poolSize
            };

            Result result = _context.Api.CreateDescriptorPool(
                _context.Device,
                in createInfo,
                null,
                out _descriptorPool);

            EnsureSuccess(result, "CreateTextureDescriptorPool");
        }

        private DescriptorSet AllocateDescriptorSet()
        {
            DescriptorSetLayout layout = _descriptorSetLayout;

            DescriptorSetAllocateInfo allocateInfo = new()
            {
                SType = StructureType.DescriptorSetAllocateInfo,

                DescriptorPool = _descriptorPool,

                DescriptorSetCount = 1,

                PSetLayouts = &layout
            };

            DescriptorSet descriptorSet = default;

            Result result = _context.Api.AllocateDescriptorSets(
                _context.Device,
                in allocateInfo,
                &descriptorSet);

            EnsureSuccess(result, "AllocateTextureDescriptorSet");

            return descriptorSet;
        }

        private void UpdateDescriptorSet(
            DescriptorSet descriptorSet,
            ImageView imageView)
        {
            DescriptorImageInfo imageInfo = new()
            {
                Sampler = _sampler,
                ImageView = imageView,
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal
            };

            WriteDescriptorSet write = new()
            {
                SType = StructureType.WriteDescriptorSet,

                DstSet = descriptorSet,
                DstBinding = 0,
                DstArrayElement = 0,

                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,

                PImageInfo = &imageInfo
            };

            _context.Api.UpdateDescriptorSets(
                _context.Device,
                1,
                &write,
                0,
                null);
        }

        private void EnsureInitialized()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TextureCache));

            if (!_initialized)
                throw new InvalidOperationException(
                    "TextureCache is not initialized.");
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
                // Destroy the pool before destroying resources
                // referenced by its descriptor sets.
                if (_descriptorPool.Handle != 0)
                {
                    _context.Api.DestroyDescriptorPool(
                        _context.Device,
                        _descriptorPool,
                        null);
                }
            }

            _descriptorPool = default;

            foreach (TextureResource texture in _textures.Values)
                texture.Dispose();

            _textures.Clear();

            _defaultTexture?.Dispose();
            _defaultTexture = null;

            if (_context.IsInitialized &&
                _sampler.Handle != 0)
            {
                _context.Api.DestroySampler(
                    _context.Device,
                    _sampler,
                    null);
            }

            _sampler = default;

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
