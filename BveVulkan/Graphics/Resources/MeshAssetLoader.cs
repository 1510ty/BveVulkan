
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace BveVulkan.Graphics.Resources
{
    /// <summary>
    /// MeshDataExporterが出力したVertex/Indexバイナリを読み込む。
    /// ファイル番号をMesh IDとして保持する。
    /// </summary>
    public static class MeshAssetLoader
    {
        private const string VertexSuffix = ".vertex.bin";
        private const string IndexSuffix = ".index.bin";

        private const int VertexStride = 32;
        private const int IndexElementSize = sizeof(ushort);

        public static IReadOnlyList<MeshUploadData> Load(
            string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                throw new ArgumentException(
                    "Mesh directory is empty.",
                    nameof(directory));

            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException(
                    $"Mesh directory was not found: {directory}");

            Dictionary<int, string> vertexFiles =
                IndexFiles(directory, VertexSuffix);

            Dictionary<int, string> indexFiles =
                IndexFiles(directory, IndexSuffix);

            if (vertexFiles.Count == 0)
                throw new InvalidDataException(
                    "No Vertex Buffer files were found.");

            if (vertexFiles.Count != indexFiles.Count)
            {
                throw new InvalidDataException(
                    "Vertex/Index file counts do not match. " +
                    $"Vertex: {vertexFiles.Count}, " +
                    $"Index: {indexFiles.Count}.");
            }

            int meshCount = vertexFiles.Count;

            // MeshDataExporter assigns consecutive zero-based IDs.
            // Reject gaps rather than silently changing the mapping.
            for (int meshId = 0; meshId < meshCount; meshId++)
            {
                if (!vertexFiles.ContainsKey(meshId))
                {
                    throw new InvalidDataException(
                        $"Missing Vertex Buffer for Mesh {meshId:D3}.");
                }

                if (!indexFiles.ContainsKey(meshId))
                {
                    throw new InvalidDataException(
                        $"Missing Index Buffer for Mesh {meshId:D3}.");
                }
            }

            List<MeshUploadData> meshes =
                new List<MeshUploadData>(meshCount);

            for (int meshId = 0; meshId < meshCount; meshId++)
            {
                byte[] vertexData =
                    ReadBinary(vertexFiles[meshId]);

                byte[] indexData =
                    ReadBinary(indexFiles[meshId]);

                ValidateBufferSizes(
                    meshId,
                    vertexData,
                    indexData);

                uint vertexCount =
                    checked((uint)(vertexData.Length / VertexStride));

                uint indexCount =
                    checked((uint)(indexData.Length / IndexElementSize));

                meshes.Add(
                    new MeshUploadData(
                        meshId,
                        vertexData,
                        vertexCount,
                        indexData,
                        indexCount));
            }

            return meshes;
        }

        private static Dictionary<int, string> IndexFiles(
            string directory,
            string suffix)
        {
            string pattern = "mesh_*" + suffix;

            string[] paths = Directory.GetFiles(
                directory,
                pattern,
                SearchOption.TopDirectoryOnly);

            Dictionary<int, string> result =
                new Dictionary<int, string>();

            foreach (string path in paths)
            {
                string fileName = Path.GetFileName(path);

                const string prefix = "mesh_";

                if (!fileName.StartsWith(
                    prefix,
                    StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Invalid Mesh filename: {fileName}");
                }

                string idText = fileName.Substring(
                    prefix.Length,
                    fileName.Length - prefix.Length - suffix.Length);

                if (!int.TryParse(
                    idText,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int meshId) ||
                    meshId < 0)
                {
                    throw new InvalidDataException(
                        $"Invalid Mesh ID in filename: {fileName}");
                }

                string expectedName =
                    "mesh_" +
                    meshId.ToString(
                        "D3",
                        CultureInfo.InvariantCulture) +
                    suffix;

                if (!string.Equals(
                    fileName,
                    expectedName,
                    StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Non-canonical Mesh filename: {fileName}. " +
                        $"Expected: {expectedName}");
                }

                if (result.ContainsKey(meshId))
                {
                    throw new InvalidDataException(
                        $"Duplicate Mesh ID {meshId}.");
                }

                result.Add(meshId, path);
            }

            return result;
        }

        private static byte[] ReadBinary(string path)
        {
            FileInfo info = new FileInfo(path);

            if (!info.Exists)
                throw new FileNotFoundException(
                    "Mesh binary file was not found.",
                    path);

            if (info.Length <= 0)
                throw new InvalidDataException(
                    $"Mesh binary file is empty: {path}");

            if (info.Length > int.MaxValue)
                throw new InvalidDataException(
                    $"Mesh binary file is too large: {path}");

            byte[] data = File.ReadAllBytes(path);

            if (data.LongLength != info.Length)
            {
                throw new IOException(
                    $"File size changed while reading: {path}");
            }

            return data;
        }

        private static void ValidateBufferSizes(
            int meshId,
            byte[] vertexData,
            byte[] indexData)
        {
            if (vertexData.Length % VertexStride != 0)
            {
                throw new InvalidDataException(
                    $"Mesh {meshId:D3}: Vertex data size " +
                    $"{vertexData.Length} is not divisible by " +
                    $"{VertexStride}.");
            }

            if (indexData.Length % IndexElementSize != 0)
            {
                throw new InvalidDataException(
                    $"Mesh {meshId:D3}: Index data size " +
                    $"{indexData.Length} is not divisible by " +
                    $"{IndexElementSize}.");
            }

            if (vertexData.Length == 0 || indexData.Length == 0)
            {
                throw new InvalidDataException(
                    $"Mesh {meshId:D3} contains an empty buffer.");
            }

            uint indexCount =
                checked((uint)(indexData.Length / IndexElementSize));

            if (indexCount % 3 != 0)
            {
                throw new InvalidDataException(
                    $"Mesh {meshId:D3}: Index count {indexCount} " +
                    "is not divisible by 3.");
            }
        }

        public static string BuildDiagnostics(
            IReadOnlyList<MeshUploadData> meshes)
        {
            if (meshes == null)
                throw new ArgumentNullException(nameof(meshes));

            ulong totalVertices = 0;
            ulong totalIndices = 0;
            ulong totalVertexBytes = 0;
            ulong totalIndexBytes = 0;

            foreach (MeshUploadData mesh in meshes)
            {
                totalVertices += mesh.VertexCount;
                totalIndices += mesh.IndexCount;
                totalVertexBytes += (ulong)mesh.VertexData.Length;
                totalIndexBytes += (ulong)mesh.IndexData.Length;
            }

            return string.Join(
                Environment.NewLine,
                new[]
                {
                    "===== Mesh Asset Loader =====",
                    $"Mesh Count: {meshes.Count}",
                    $"Total Vertices: {totalVertices:N0}",
                    $"Total Indices: {totalIndices:N0}",
                    $"Vertex Data: {totalVertexBytes:N0} bytes",
                    $"Index Data: {totalIndexBytes:N0} bytes",
                    "Vertex Format: Position3 / Normal3 / UV2",
                    "Vertex Stride: 32 bytes",
                    "Index Format: UInt16",
                    "File Validation: Passed"
                });
        }
    }
}
