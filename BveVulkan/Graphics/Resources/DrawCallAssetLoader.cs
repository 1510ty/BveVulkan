
using System;
using System.Collections.Generic;
using System.IO;

namespace BveVulkan.Graphics.Resources
{
    public sealed class MeshDrawCall
    {
        public int Sequence { get; }
        public int ModelIndex { get; }
        public int MeshIndex { get; }
        public bool SkipZWrite { get; }

        public float[] World { get; }
        public float[] View { get; }
        public float[] Projection { get; }

        internal MeshDrawCall(
            int sequence,
            int modelIndex,
            int meshIndex,
            bool skipZWrite,
            float[] world,
            float[] view,
            float[] projection)
        {
            Sequence = sequence;
            ModelIndex = modelIndex;
            MeshIndex = meshIndex;
            SkipZWrite = skipZWrite;

            World = world;
            View = view;
            Projection = projection;
        }
    }

    public static class DrawCallAssetLoader
    {
        private const uint Magic = 0x31435642;
        private const int Version = 1;

        private const int HeaderSize = 16;
        private const int MatrixFloatCount = 16;
        private const int FloatSize = sizeof(float);

        // 3 int fields + 1 bool + 3 matrices.
        private const int RecordSize =
            sizeof(int) * 3 +
            sizeof(byte) +
            MatrixFloatCount * FloatSize * 3;

        public static IReadOnlyList<MeshDrawCall> Load(
            string path,
            int expectedMeshCount)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException(
                    "Draw Call file path is empty.",
                    nameof(path));

            if (expectedMeshCount <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(expectedMeshCount));

            if (!File.Exists(path))
                throw new FileNotFoundException(
                    "Draw Call file was not found.",
                    path);

            using (FileStream stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read))
            using (BinaryReader reader = new BinaryReader(stream))
            {
                if (stream.Length < HeaderSize)
                    throw new InvalidDataException(
                        "Draw Call file is smaller than its header.");

                uint magic = reader.ReadUInt32();
                int version = reader.ReadInt32();
                int meshCount = reader.ReadInt32();
                int drawCallCount = reader.ReadInt32();

                if (magic != Magic)
                    throw new InvalidDataException(
                        "Invalid Draw Call file magic.");

                if (version != Version)
                    throw new InvalidDataException(
                        $"Unsupported Draw Call version: {version}");

                if (meshCount != expectedMeshCount)
                {
                    throw new InvalidDataException(
                        $"Mesh count mismatch. Capture: {meshCount}, " +
                        $"Loaded assets: {expectedMeshCount}.");
                }

                if (drawCallCount <= 0)
                    throw new InvalidDataException(
                        "Draw Call file contains no Draw Calls.");

                long expectedLength = checked(
                    HeaderSize +
                    (long)drawCallCount * RecordSize);

                if (stream.Length != expectedLength)
                {
                    throw new InvalidDataException(
                        $"Draw Call file size mismatch. " +
                        $"Expected: {expectedLength}, " +
                        $"Actual: {stream.Length}.");
                }

                List<MeshDrawCall> result =
                    new List<MeshDrawCall>(drawCallCount);

                for (int i = 0; i < drawCallCount; i++)
                {
                    int sequence = reader.ReadInt32();
                    int modelIndex = reader.ReadInt32();
                    int meshIndex = reader.ReadInt32();
                    bool skipZWrite = reader.ReadBoolean();

                    if (sequence != i + 1)
                    {
                        throw new InvalidDataException(
                            $"Unexpected Draw sequence at record {i}.");
                    }

                    if (modelIndex < 0)
                        throw new InvalidDataException(
                            $"Invalid Model index at Draw {sequence}.");

                    if (meshIndex < 0 ||
                        meshIndex >= meshCount)
                    {
                        throw new InvalidDataException(
                            $"Invalid Mesh index at Draw {sequence}: " +
                            meshIndex);
                    }

                    float[] world = ReadMatrix(reader);
                    float[] view = ReadMatrix(reader);
                    float[] projection = ReadMatrix(reader);

                    result.Add(
                        new MeshDrawCall(
                            sequence,
                            modelIndex,
                            meshIndex,
                            skipZWrite,
                            world,
                            view,
                            projection));
                }

                if (stream.Position != stream.Length)
                    throw new InvalidDataException(
                        "Unexpected trailing data in Draw Call file.");

                return result;
            }
        }

        private static float[] ReadMatrix(BinaryReader reader)
        {
            float[] matrix = new float[MatrixFloatCount];

            for (int i = 0; i < matrix.Length; i++)
            {
                float value = reader.ReadSingle();

                if (float.IsNaN(value) ||
                    float.IsInfinity(value))
                {
                    throw new InvalidDataException(
                        $"Invalid matrix value at element {i}.");
                }

                matrix[i] = value;
            }

            return matrix;
        }

        public static string BuildDiagnostics(
            IReadOnlyList<MeshDrawCall> drawCalls)
        {
            if (drawCalls == null)
                throw new ArgumentNullException(nameof(drawCalls));

            int skipZWriteCount = 0;

            foreach (MeshDrawCall draw in drawCalls)
            {
                if (draw.SkipZWrite)
                    skipZWriteCount++;
            }

            return string.Join(
                Environment.NewLine,
                new[]
                {
                    "===== Draw Call Asset Loader =====",
                    $"Draw Calls: {drawCalls.Count}",
                    $"Depth Write Disabled: {skipZWriteCount}",
                    $"Depth Write Enabled: " +
                    $"{drawCalls.Count - skipZWriteCount}",
                    "Transform Format: D3D9 Row-Major",
                    "File Validation: Passed"
                });
        }
    }
}
