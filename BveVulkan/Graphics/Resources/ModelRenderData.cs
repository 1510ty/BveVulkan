using System;
using System.Collections.Generic;

namespace BveVulkan.Graphics.Resources
{
    public readonly struct MaterialColor4
    {
        public float R { get; }
        public float G { get; }
        public float B { get; }
        public float A { get; }

        public static MaterialColor4 White =>
            new MaterialColor4(1, 1, 1, 1);

        public MaterialColor4(
            float r,
            float g,
            float b,
            float a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }
    }

    public sealed class MeshSubsetData
    {
        public uint AttributeId { get; }
        public uint FaceStart { get; }
        public uint FaceCount { get; }
        public uint VertexStart { get; }
        public uint VertexCount { get; }

        public IntPtr TexturePointer { get; }
        public MaterialColor4 DiffuseColor { get; }

        public MeshSubsetData(
            uint attributeId,
            uint faceStart,
            uint faceCount,
            uint vertexStart,
            uint vertexCount,
            IntPtr texturePointer,
            MaterialColor4 diffuseColor)
        {
            AttributeId = attributeId;
            FaceStart = faceStart;
            FaceCount = faceCount;
            VertexStart = vertexStart;
            VertexCount = vertexCount;
            TexturePointer = texturePointer;
            DiffuseColor = diffuseColor;
        }
    }

    public sealed class ModelRenderData
    {
        public int ModelIndex { get; }
        public int MeshIndex { get; }

        public IReadOnlyList<MeshSubsetData> Subsets { get; }

        public ModelRenderData(
            int modelIndex,
            int meshIndex,
            IReadOnlyList<MeshSubsetData> subsets)
        {
            ModelIndex = modelIndex;
            MeshIndex = meshIndex;

            Subsets = subsets ??
                      throw new ArgumentNullException(nameof(subsets));
        }
    }
}