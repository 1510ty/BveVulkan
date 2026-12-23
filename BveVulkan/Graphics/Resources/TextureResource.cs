using System;

using Silk.NET.Vulkan;

namespace BveVulkan.Graphics.Resources
{
    public sealed class TextureResource : IDisposable
    {
        public IntPtr SourcePointer { get; }

        public GpuImage Image { get; }

        public DescriptorSet DescriptorSet { get; internal set; }

        public bool HasTransparency { get; }

        public uint Width => Image.Width;
        public uint Height => Image.Height;

        public TextureResource(
            IntPtr sourcePointer,
            GpuImage image,
            DescriptorSet descriptorSet,
            bool hasTransparency)
        {
            SourcePointer = sourcePointer;

            Image = image ??
                    throw new ArgumentNullException(nameof(image));

            DescriptorSet = descriptorSet;
            HasTransparency = hasTransparency;
        }

        public void Dispose()
        {
            Image?.Dispose();
            DescriptorSet = default;
        }
    }
}