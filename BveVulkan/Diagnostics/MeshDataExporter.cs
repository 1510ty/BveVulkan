
using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using BveVulkan.Graphics.Resources;

namespace BveVulkan.Diagnostics
{
    internal static class MeshDataExporter
    {
        private const BindingFlags InstanceFlags =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;

        private const long Use32BitIndexFlag = 1;

        public static MeshUploadData CaptureMesh(
            object mesh,
            int meshId)
        {
            if (mesh == null)
                throw new ArgumentNullException(nameof(mesh));

            if (meshId < 0)
                throw new ArgumentOutOfRangeException(nameof(meshId));

            int vertexCount = ReadInt(mesh, "VertexCount");
            int faceCount = ReadInt(mesh, "FaceCount");
            int stride = ReadInt(mesh, "BytesPerVertex");

            // Record the actual D3D9 vertex declaration once per mesh so the
            // Vulkan input layout can be mapped correctly for color-only .x models.
            WriteVertexDeclaration(mesh, meshId, vertexCount, faceCount, stride);

            if (vertexCount <= 0 || faceCount <= 0)
                throw new InvalidDataException(
                    $"Mesh {meshId} has an empty geometry: " +
                    $"Vertices={vertexCount}, Faces={faceCount}.");

            if (stride != 32)
                throw new NotSupportedException(
                    $"Mesh {meshId} uses a {stride}-byte vertex stride; " +
                    "the current Vulkan vertex format requires 32 bytes.");

            object options = ReadMember(mesh, "CreationOptions");
            long optionValue = Convert.ToInt64(
                options,
                CultureInfo.InvariantCulture);

            bool use32BitIndices =
                (optionValue & Use32BitIndexFlag) != 0;

            if (use32BitIndices)
                throw new NotSupportedException(
                    $"Mesh {meshId} uses 32-bit indices; " +
                    "the current Vulkan index buffer uses UInt16.");

            long vertexByteCount = checked((long)vertexCount * stride);
            long indexCount = checked((long)faceCount * 3);
            long indexByteCount = checked(indexCount * sizeof(ushort));

            byte[] vertexData = ReadLockedBuffer(
                mesh,
                "LockVertexBuffer",
                "UnlockVertexBuffer",
                vertexByteCount);

            byte[] indexData = ReadLockedBuffer(
                mesh,
                "LockIndexBuffer",
                "UnlockIndexBuffer",
                indexByteCount);

            return new MeshUploadData(
                meshId,
                vertexData,
                checked((uint)vertexCount),
                indexData,
                checked((uint)indexCount));
        }


        private static readonly object DeclarationLogLock = new object();

        private static readonly string DeclarationLogPath =
            Path.Combine(
                Path.GetTempPath(),
                "BveVulkan-vertex-declarations.txt");

        private static void WriteVertexDeclaration(
            object mesh,
            int meshId,
            int vertexCount,
            int faceCount,
            int stride)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("==================================================");
                sb.AppendLine("MeshId: " + meshId);
                sb.AppendLine("RuntimeType: " + mesh.GetType().FullName);
                sb.AppendLine("VertexCount: " + vertexCount);
                sb.AppendLine("FaceCount: " + faceCount);
                sb.AppendLine("BytesPerVertex: " + stride);

                try
                {
                    object options = ReadMember(mesh, "CreationOptions");
                    sb.AppendLine("CreationOptions: " + options);
                }
                catch (Exception ex)
                {
                    sb.AppendLine("CreationOptions: <error> " + ex.Message);
                }

                try
                {
                    MethodInfo getDeclaration = FindNoArgumentMethod(
                        mesh.GetType(),
                        "GetDeclaration");

                    object raw = getDeclaration.Invoke(mesh, null);
                    Array declaration = raw as Array;

                    if (declaration == null)
                    {
                        sb.AppendLine("Declaration: <not an array>");
                    }
                    else
                    {
                        sb.AppendLine("DeclarationElementCount: " + declaration.Length);
                        for (int i = 0; i < declaration.Length; i++)
                        {
                            object element = declaration.GetValue(i);
                            if (element == null)
                            {
                                sb.AppendLine("Element[" + i + "]: <null>");
                                continue;
                            }

                            sb.Append("Element[").Append(i).Append("]: ");
                            AppendElementMember(sb, element, "Stream");
                            AppendElementMember(sb, element, "Offset");
                            AppendElementMember(sb, element, "Type");
                            AppendElementMember(sb, element, "Method");
                            AppendElementMember(sb, element, "Usage");
                            AppendElementMember(sb, element, "UsageIndex", true);
                            sb.AppendLine();
                        }
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine("DeclarationReadError: " + ex);
                }

                lock (DeclarationLogLock)
                {
                    if (meshId == 0 || !File.Exists(DeclarationLogPath))
                    {
                        File.WriteAllText(
                            DeclarationLogPath,
                            "BveVulkan D3D9 Vertex Declaration Diagnostics" +
                            Environment.NewLine,
                            new UTF8Encoding(false));
                    }

                    File.AppendAllText(
                        DeclarationLogPath,
                        sb.ToString(),
                        new UTF8Encoding(false));
                }
            }
            catch
            {
                // Diagnostics must never interfere with mesh capture.
            }
        }

        private static void AppendElementMember(
            StringBuilder sb,
            object element,
            string memberName,
            bool last = false)
        {
            try
            {
                object value = ReadMember(element, memberName);
                sb.Append(memberName).Append('=').Append(value);
                if (value != null && value.GetType().IsEnum)
                {
                    sb.Append(" (").Append(Convert.ToInt32(value, CultureInfo.InvariantCulture)).Append(')');
                }
            }
            catch (Exception ex)
            {
                sb.Append(memberName).Append("=<error:").Append(ex.GetType().Name).Append('>');
            }

            sb.Append(last ? "" : ", ");
        }

        private static byte[] ReadLockedBuffer(
            object mesh,
            string lockMethodName,
            string unlockMethodName,
            long expectedBytes)
        {
            if (expectedBytes < 0 ||
                expectedBytes > int.MaxValue)
            {
                throw new InvalidOperationException(
                    $"Invalid buffer size: {expectedBytes}"
                );
            }

            MethodInfo lockMethod = FindLockMethod(
                mesh.GetType(),
                lockMethodName
            );

            MethodInfo unlockMethod = FindUnlockMethod(
                mesh.GetType(),
                unlockMethodName
            );

            Type flagsType =
                lockMethod.GetParameters()[0].ParameterType;

            object readOnlyFlags = Enum.Parse(
                flagsType,
                "ReadOnly",
                true
            );

            object rawStream = lockMethod.Invoke(
                mesh,
                new[] { readOnlyFlags }
            );

            if (rawStream == null)
            {
                throw new InvalidOperationException(
                    lockMethodName + " returned null."
                );
            }

            bool locked = true;

            try
            {
                Stream stream = rawStream as Stream;

                if (stream == null)
                {
                    throw new InvalidOperationException(
                        "Locked DataStream is not a System.IO.Stream. " +
                        rawStream.GetType().FullName
                    );
                }

                if (stream.CanSeek)
                    stream.Position = 0;

                int byteCount = checked((int)expectedBytes);
                byte[] data = new byte[byteCount];

                int totalRead = 0;

                while (totalRead < byteCount)
                {
                    int read = stream.Read(
                        data,
                        totalRead,
                        byteCount - totalRead
                    );

                    if (read <= 0)
                    {
                        throw new EndOfStreamException(
                            $"Buffer ended at {totalRead} / {byteCount} bytes."
                        );
                    }

                    totalRead += read;
                }

                return data;
            }
            finally
            {
                if (locked)
                {
                    // Always unlock, even when reading fails.
                    unlockMethod.Invoke(mesh, null);
                }
            }
        }

        private static MethodInfo FindLockMethod(
            Type type,
            string name)
        {
            foreach (MethodInfo method in type.GetMethods(
                         BindingFlags.Instance |
                         BindingFlags.Public |
                         BindingFlags.NonPublic))
            {
                if (method.Name != name)
                    continue;

                ParameterInfo[] parameters =
                    method.GetParameters();

                if (parameters.Length == 1 &&
                    parameters[0].ParameterType.IsEnum)
                {
                    return method;
                }
            }

            throw new MissingMethodException(
                type.FullName,
                name
            );
        }

        private static MethodInfo FindUnlockMethod(
            Type type,
            string name)
        {
            return FindNoArgumentMethod(type, name);
        }

        private static MethodInfo FindNoArgumentMethod(
            Type type,
            string name)
        {
            foreach (MethodInfo method in type.GetMethods(
                         BindingFlags.Instance |
                         BindingFlags.Public |
                         BindingFlags.NonPublic))
            {
                if (method.Name == name &&
                    method.GetParameters().Length == 0)
                {
                    return method;
                }
            }

            throw new MissingMethodException(
                type.FullName,
                name
            );
        }

        private static int ReadInt(
            object target,
            string name)
        {
            object value = ReadMember(target, name);

            return Convert.ToInt32(
                value,
                CultureInfo.InvariantCulture
            );
        }

        private static object ReadMember(
            object target,
            string name)
        {
            for (
                Type type = target.GetType();
                type != null;
                type = type.BaseType
            )
            {
                PropertyInfo property =
                    type.GetProperty(name, InstanceFlags);

                if (property != null &&
                    property.CanRead &&
                    property.GetIndexParameters().Length == 0)
                {
                    return property.GetValue(target, null);
                }

                FieldInfo field =
                    type.GetField(name, InstanceFlags);

                if (field != null)
                    return field.GetValue(target);
            }

            throw new MissingMemberException(
                target.GetType().FullName,
                name
            );
        }
    }
}
