
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace BveVulkan.Graphics.Resources
{
    internal sealed class D3D9TextureImage
    {
        public IntPtr SourcePointer { get; }
        public int Width { get; }
        public int Height { get; }
        public string SourceFormat { get; }
        public byte[] Rgba8 { get; }

        public bool HasTransparency { get; }

        public D3D9TextureImage(
            IntPtr sourcePointer,
            int width,
            int height,
            string sourceFormat,
            byte[] rgba8)
        {
            SourcePointer = sourcePointer;
            Width = width;
            Height = height;
            SourceFormat = sourceFormat;

            Rgba8 = rgba8 ??
                    throw new ArgumentNullException(nameof(rgba8));

            if (rgba8.Length != checked(width * height * 4))
            {
                throw new ArgumentException(
                    "RGBA8 data size does not match texture dimensions.");
            }

            bool hasTransparency = false;

            for (int i = 3; i < rgba8.Length; i += 4)
            {
                if (rgba8[i] != 255)
                {
                    hasTransparency = true;
                    break;
                }
            }

            HasTransparency = hasTransparency;
        }
    }
    
    internal static class D3D9TextureCache
    {
        private static readonly object Gate = new object();

        private static readonly Dictionary<IntPtr, D3D9TextureImage>
            Images = new Dictionary<IntPtr, D3D9TextureImage>();

        private const BindingFlags Flags =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic;

        public static int Count
        {
            get
            {
                lock (Gate)
                    return Images.Count;
            }
        }
        
        public static IReadOnlyList<D3D9TextureImage> Snapshot()
        {
            lock (Gate)
            {
                return new List<D3D9TextureImage>(
                    Images.Values
                );
            }
        }

        public static D3D9TextureImage GetOrRead(object texture)
        {
            if (texture == null)
                throw new ArgumentNullException(nameof(texture));

            IntPtr pointer = (IntPtr)ReadMember(texture, "ComPointer");

            if (pointer == IntPtr.Zero)
                throw new InvalidDataException(
                    "SlimDX Texture has a null COM pointer.");

            lock (Gate)
            {
                if (Images.TryGetValue(pointer, out D3D9TextureImage cached))
                    return cached;

                D3D9TextureImage image = ReadTexture(texture, pointer);

                Images.Add(pointer, image);

                return image;
            }
        }

        public static void Clear()
        {
            lock (Gate)
                Images.Clear();
        }

        private static D3D9TextureImage ReadTexture(
            object texture,
            IntPtr pointer)
        {
            object description = InvokeIntMethod(
                texture,
                "GetLevelDescription",
                0);

            int width = ReadInt(description, "Width");
            int height = ReadInt(description, "Height");

            string format = Convert.ToString(
                ReadMember(description, "Format")
            );

            if (width <= 0 || height <= 0 ||
                width > 16384 || height > 16384)
            {
                throw new InvalidDataException(
                    $"Invalid texture dimensions: {width}x{height}");
            }

            string normalizedFormat = format.ToUpperInvariant();
            bool isDxt = IsDxtFormat(normalizedFormat);

            int bytesPerPixel = isDxt
                ? 0
                : GetBytesPerPixel(normalizedFormat);

            int sourceRowBytes;

            if (isDxt)
            {
                int blockBytes = normalizedFormat == "DXT1" ? 8 : 16;

                sourceRowBytes = checked(
                    ((width + 3) / 4) * blockBytes);
            }
            else
            {
                sourceRowBytes = checked(width * bytesPerPixel);
            }

            int outputLength = checked(width * height * 4);

            object lockedRectangle = null;
            Stream stream = null;
            bool locked = false;

            try
            {
                lockedRectangle = LockTexture(texture);
                locked = true;

                stream = ReadMember(
                    lockedRectangle,
                    "Data") as Stream;

                if (stream == null)
                    throw new InvalidDataException(
                        "Texture lock did not return a readable DataStream.");

                int pitch = ReadInt(lockedRectangle, "Pitch");

                if (pitch < sourceRowBytes)
                {
                    throw new InvalidDataException(
                        $"Texture pitch is too small. " +
                        $"Format={format}, Pitch={pitch}, RowBytes={sourceRowBytes}");
                }

                byte[] rgba = isDxt
                    ? DecodeDxtTexture(
                        stream,
                        pitch,
                        width,
                        height,
                        normalizedFormat,
                        outputLength)
                    : DecodeUncompressedTexture(
                        stream,
                        pitch,
                        width,
                        height,
                        normalizedFormat,
                        bytesPerPixel,
                        outputLength);

                return new D3D9TextureImage(
                    pointer,
                    width,
                    height,
                    format,
                    rgba);
            }
            finally
            {
                if (locked)
                    InvokeIntMethod(texture, "UnlockRectangle", 0);
            }
        }

        private static bool IsDxtFormat(string format)
        {
            return format == "DXT1" ||
                   format == "DXT2" ||
                   format == "DXT3" ||
                   format == "DXT4" ||
                   format == "DXT5";
        }

        private static int GetBytesPerPixel(string format)
        {
            switch (format)
            {
                case "A8R8G8B8":
                case "X8R8G8B8":
                case "A8B8G8R8":
                case "X8B8G8R8":
                    return 4;

                case "R8G8B8":
                    return 3;

                default:
                    throw new NotSupportedException(
                        $"Unsupported D3D9 texture format: {format}");
            }
        }

        private static byte[] DecodeUncompressedTexture(
            Stream stream,
            int pitch,
            int width,
            int height,
            string format,
            int bytesPerPixel,
            int outputLength)
        {
            int sourceRowBytes = checked(width * bytesPerPixel);
            byte[] rgba = new byte[outputLength];
            byte[] row = new byte[sourceRowBytes];

            for (int y = 0; y < height; y++)
            {
                stream.Position = checked((long)y * pitch);
                ReadExactly(stream, row);

                int destinationRow = y * width * 4;

                for (int x = 0; x < width; x++)
                {
                    int src = x * bytesPerPixel;
                    int dst = destinationRow + x * 4;

                    switch (format)
                    {
                        case "A8R8G8B8":
                            rgba[dst + 0] = row[src + 2];
                            rgba[dst + 1] = row[src + 1];
                            rgba[dst + 2] = row[src + 0];
                            rgba[dst + 3] = row[src + 3];
                            break;

                        case "X8R8G8B8":
                            rgba[dst + 0] = row[src + 2];
                            rgba[dst + 1] = row[src + 1];
                            rgba[dst + 2] = row[src + 0];
                            rgba[dst + 3] = 255;
                            break;

                        case "A8B8G8R8":
                            rgba[dst + 0] = row[src + 0];
                            rgba[dst + 1] = row[src + 1];
                            rgba[dst + 2] = row[src + 2];
                            rgba[dst + 3] = row[src + 3];
                            break;

                        case "X8B8G8R8":
                            rgba[dst + 0] = row[src + 0];
                            rgba[dst + 1] = row[src + 1];
                            rgba[dst + 2] = row[src + 2];
                            rgba[dst + 3] = 255;
                            break;

                        case "R8G8B8":
                            rgba[dst + 0] = row[src + 2];
                            rgba[dst + 1] = row[src + 1];
                            rgba[dst + 2] = row[src + 0];
                            rgba[dst + 3] = 255;
                            break;
                    }
                }
            }

            return rgba;
        }

        private static byte[] DecodeDxtTexture(
            Stream stream,
            int pitch,
            int width,
            int height,
            string format,
            int outputLength)
        {
            bool dxt1 = format == "DXT1";
            bool dxt3 = format == "DXT2" || format == "DXT3";
            bool premultiplied = format == "DXT2" || format == "DXT4";
            int blockBytes = dxt1 ? 8 : 16;
            int blocksWide = (width + 3) / 4;
            int blocksHigh = (height + 3) / 4;
            int blockRowBytes = checked(blocksWide * blockBytes);

            byte[] rgba = new byte[outputLength];
            byte[] row = new byte[blockRowBytes];
            byte[] block = new byte[blockBytes];
            byte[] colorPalette = new byte[16];
            byte[] alphaPalette = new byte[8];

            for (int blockY = 0; blockY < blocksHigh; blockY++)
            {
                stream.Position = checked((long)blockY * pitch);
                ReadExactly(stream, row);

                for (int blockX = 0; blockX < blocksWide; blockX++)
                {
                    Buffer.BlockCopy(
                        row,
                        blockX * blockBytes,
                        block,
                        0,
                        blockBytes);

                    DecodeDxtBlock(
                        block,
                        dxt1,
                        dxt3,
                        colorPalette,
                        alphaPalette,
                        width,
                        height,
                        blockX,
                        blockY,
                        rgba);
                }
            }

            if (premultiplied)
                UnpremultiplyAlpha(rgba);

            return rgba;
        }

        private static void DecodeDxtBlock(
            byte[] block,
            bool dxt1,
            bool dxt3,
            byte[] colors,
            byte[] alphaPalette,
            int textureWidth,
            int textureHeight,
            int blockX,
            int blockY,
            byte[] destination)
        {
            int colorOffset = dxt1 ? 0 : 8;

            ushort color0 = ReadUInt16(block, colorOffset);
            ushort color1 = ReadUInt16(block, colorOffset + 2);

            Decode565(color0, colors, 0);
            Decode565(color1, colors, 1);

            if (!dxt1 || color0 > color1)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    colors[8 + channel] = (byte)(
                        (2 * colors[channel] + colors[4 + channel]) / 3);
                    colors[12 + channel] = (byte)(
                        (colors[channel] + 2 * colors[4 + channel]) / 3);
                }

                colors[8 + 3] = 255;
                colors[12 + 3] = 255;
            }
            else
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    colors[8 + channel] = (byte)(
                        (colors[channel] + colors[4 + channel]) / 2);
                    colors[12 + channel] = 0;
                }

                colors[8 + 3] = 255;
                colors[12 + 3] = 0;
            }

            uint colorIndices =
                (uint)(block[colorOffset + 4]) |
                ((uint)block[colorOffset + 5] << 8) |
                ((uint)block[colorOffset + 6] << 16) |
                ((uint)block[colorOffset + 7] << 24);

            ulong alphaIndices = 0;
            if (dxt3)
            {
                for (int i = 0; i < 8; i++)
                    alphaIndices |= (ulong)block[i] << (i * 8);
            }
            else if (!dxt1)
            {
                BuildDxt5AlphaPalette(
                    block[0],
                    block[1],
                    alphaPalette);

                for (int i = 0; i < 6; i++)
                    alphaIndices |= (ulong)block[2 + i] << (i * 8);
            }

            for (int pixel = 0; pixel < 16; pixel++)
            {
                int x = blockX * 4 + (pixel & 3);
                int y = blockY * 4 + (pixel >> 2);

                if (x >= textureWidth || y >= textureHeight)
                    continue;

                int colorIndex = (int)((colorIndices >> (pixel * 2)) & 3);
                int dst = (y * textureWidth + x) * 4;

                int paletteOffset = colorIndex * 4;
                destination[dst + 0] = colors[paletteOffset + 0];
                destination[dst + 1] = colors[paletteOffset + 1];
                destination[dst + 2] = colors[paletteOffset + 2];

                if (dxt1)
                {
                    destination[dst + 3] = colors[paletteOffset + 3];
                }
                else if (dxt3)
                {
                    int alphaNibble = (int)(
                        (alphaIndices >> (pixel * 4)) & 0xF);
                    destination[dst + 3] =
                        (byte)(alphaNibble * 17);
                }
                else
                {
                    int alphaIndex = (int)(
                        (alphaIndices >> (pixel * 3)) & 7);
                    destination[dst + 3] = alphaPalette[alphaIndex];
                }
            }
        }

        private static void BuildDxt5AlphaPalette(
            byte alpha0,
            byte alpha1,
            byte[] palette)
        {
            palette[0] = alpha0;
            palette[1] = alpha1;

            if (alpha0 > alpha1)
            {
                for (int i = 1; i <= 6; i++)
                {
                    palette[i + 1] = (byte)(
                        ((7 - i) * alpha0 + i * alpha1) / 7);
                }
            }
            else
            {
                for (int i = 1; i <= 4; i++)
                {
                    palette[i + 1] = (byte)(
                        ((5 - i) * alpha0 + i * alpha1) / 5);
                }

                palette[6] = 0;
                palette[7] = 255;
            }

        }

        private static void Decode565(
            ushort value,
            byte[] colors,
            int index)
        {
            int red = (value >> 11) & 0x1F;
            int green = (value >> 5) & 0x3F;
            int blue = value & 0x1F;

            int offset = index * 4;
            colors[offset + 0] = (byte)((red * 255 + 15) / 31);
            colors[offset + 1] = (byte)((green * 255 + 31) / 63);
            colors[offset + 2] = (byte)((blue * 255 + 15) / 31);
            colors[offset + 3] = 255;
        }

        private static ushort ReadUInt16(byte[] data, int offset)
        {
            return (ushort)(data[offset] | (data[offset + 1] << 8));
        }

        private static void UnpremultiplyAlpha(byte[] rgba)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                int alpha = rgba[i + 3];

                if (alpha == 0)
                {
                    rgba[i + 0] = 0;
                    rgba[i + 1] = 0;
                    rgba[i + 2] = 0;
                    continue;
                }

                rgba[i + 0] = (byte)Math.Min(
                    255,
                    (rgba[i + 0] * 255 + alpha / 2) / alpha);
                rgba[i + 1] = (byte)Math.Min(
                    255,
                    (rgba[i + 1] * 255 + alpha / 2) / alpha);
                rgba[i + 2] = (byte)Math.Min(
                    255,
                    (rgba[i + 2] * 255 + alpha / 2) / alpha);
            }
        }

        private static object LockTexture(object texture)
        {
            MethodInfo method = FindMethod(
                texture.GetType(),
                "LockRectangle",
                parameters =>
                    parameters.Length == 2 &&
                    parameters[0].ParameterType == typeof(int) &&
                    parameters[1].ParameterType.IsEnum);

            Type flagsType =
                method.GetParameters()[1].ParameterType;

            object readOnly = Enum.Parse(
                flagsType,
                "ReadOnly",
                true);

            return method.Invoke(
                texture,
                new[] { (object)0, readOnly });
        }

        private static object InvokeIntMethod(
            object target,
            string name,
            int argument)
        {
            MethodInfo method = FindMethod(
                target.GetType(),
                name,
                parameters =>
                    parameters.Length == 1 &&
                    parameters[0].ParameterType == typeof(int));

            return method.Invoke(
                target,
                new object[] { argument });
        }

        private static MethodInfo FindMethod(
            Type type,
            string name,
            Predicate<ParameterInfo[]> predicate)
        {
            for (Type current = type;
                 current != null;
                 current = current.BaseType)
            {
                foreach (MethodInfo method in current.GetMethods(Flags))
                {
                    if (method.Name != name)
                        continue;

                    ParameterInfo[] parameters =
                        method.GetParameters();

                    if (predicate(parameters))
                        return method;
                }
            }

            throw new MissingMethodException(
                type.FullName,
                name);
        }

        private static object ReadMember(
            object target,
            string name)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));

            for (Type current = target.GetType();
                 current != null;
                 current = current.BaseType)
            {
                PropertyInfo property =
                    current.GetProperty(
                        name,
                        Flags | BindingFlags.DeclaredOnly);

                if (property != null &&
                    property.CanRead &&
                    property.GetIndexParameters().Length == 0)
                {
                    return property.GetValue(target, null);
                }

                FieldInfo field =
                    current.GetField(
                        name,
                        Flags | BindingFlags.DeclaredOnly);

                if (field != null)
                    return field.GetValue(target);
            }

            throw new MissingMemberException(
                target.GetType().FullName,
                name);
        }

        private static int ReadInt(
            object target,
            string name)
        {
            return Convert.ToInt32(
                ReadMember(target, name));
        }

        private static void ReadExactly(
            Stream stream,
            byte[] destination)
        {
            int offset = 0;

            while (offset < destination.Length)
            {
                int read = stream.Read(
                    destination,
                    offset,
                    destination.Length - offset);

                if (read <= 0)
                    throw new EndOfStreamException(
                        "Texture DataStream ended unexpectedly.");

                offset += read;
            }
        }
    }
}
