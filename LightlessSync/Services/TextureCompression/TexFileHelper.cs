using LightlessSync.FileCache;
using LightlessSync.Utils;
using Lumina.Data.Files;
using OtterTex;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace LightlessSync.Services.TextureCompression;

// base taken from penumbra mostly
internal static class TexFileHelper
{
    private const int HeaderSize = 80;
    internal const int MaxSupportedMipLevels = 13;

    internal readonly struct TexLayout
    {
        public TexLayout(TexFile.TexHeader header, TexMeta meta, int mipCount, uint[] mipOffsets, int[] mipSizes)
        {
            Header = header;
            Meta = meta;
            MipCount = mipCount;
            MipOffsets = mipOffsets;
            MipSizes = mipSizes;
        }

        public TexFile.TexHeader Header { get; }
        public TexMeta Meta { get; }
        public int MipCount { get; }
        public uint[] MipOffsets { get; }
        public int[] MipSizes { get; }
    }

    public static ScratchImage Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Load(stream);
    }

    public static ScratchImage Load(Stream stream)
    {
        if (!TryReadLayout(stream, out var layout))
        {
            throw new InvalidOperationException("TEX file does not contain a valid mip chain.");
        }

        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        stream.Position = HeaderSize;
        var scratch = ScratchImage.Initialize(layout.Meta);
        ReadPixelData(reader, scratch);
        return scratch;
    }

    public static bool IsValidBc7TexFile(string path)
        => TryReadValidHeader(path, out var header) && header.Format == TexFile.TextureFormat.BC7;

    public static bool IsValidTexFile(string path)
        => TryReadValidHeader(path, out _);

    private static bool TryReadValidHeader(string path, out TexFile.TexHeader header)
    {
        header = default;
        try
        {
            using var file = CachePathUtils.OpenExistingForRead(path);
            if (file is null)
                return false;

            long length = RandomAccess.GetLength(file);
            if (length < HeaderSize)
                return false;
            Span<byte> bytes = stackalloc byte[HeaderSize];
            for (int offset = 0; offset < bytes.Length;)
            {
                int read = RandomAccess.Read(file, bytes[offset..], offset);
                if (read == 0)
                    return false;
                offset += read;
            }
            return ValidateHeader(MemoryMarshal.Read<TexFile.TexHeader>(bytes), length, out header);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReadValidHeader(Stream stream, out TexFile.TexHeader header)
    {
        header = default;
        try
        {
            stream.Position = 0;
            return ValidateHeader(ReadHeader(stream), stream.Length, out header);
        }
        catch
        {
            return false;
        }
    }

    private static bool ValidateHeader(in TexFile.TexHeader parsed, long length, out TexFile.TexHeader header)
    {
        header = default;
        if (!TryReadHeaderMetadata(parsed, out var meta) || meta.Width <= 0 || meta.Height <= 0)
            return false;

        Span<uint> offsets = stackalloc uint[MaxSupportedMipLevels];
        Span<int> sizes = stackalloc int[MaxSupportedMipLevels];
        int count = ComputeMipLayout(length, parsed, meta, offsets, sizes, out bool compressed);
        if ((compressed && !TextureCompressionCapabilities.SupportsBlockCompressedDimensions(meta.Width, meta.Height))
            || !HasCompleteMipChain(length, parsed.MipCount, count, offsets, sizes))
            return false;

        header = parsed;
        return true;
    }

    private static bool HasCompleteMipChain(long totalLength, int declaredMipCount, int mipCount,
        ReadOnlySpan<uint> mipOffsets, ReadOnlySpan<int> mipSizes)
    {
        if (declaredMipCount is <= 0 or > MaxSupportedMipLevels
            || mipCount != declaredMipCount)
        {
            return false;
        }

        var lastMip = mipCount - 1;
        return (long)mipOffsets[lastMip] + mipSizes[lastMip] == totalLength;
    }

    internal static unsafe bool TryCopyMipChain(
        Stream source, string stagingPath, int firstMip,
        (ushort Width, ushort Height, byte MipLevels, TexFile.TextureFormat Format) expectedSource,
        CancellationToken cancellationToken, out TexMeta sourceMeta)
    {
        sourceMeta = default;
        cancellationToken.ThrowIfCancellationRequested();
        if (firstMip <= 0
            || !TryReadLayout(source, out var layout)
            || layout.Header.Format != expectedSource.Format
            || layout.Header.Width != expectedSource.Width || layout.Header.Height != expectedSource.Height
            || layout.Header.MipCount != expectedSource.MipLevels
            || layout.Meta.Width <= 0 || layout.Meta.Height <= 0
            || !CanLoadMipChainPartially(layout.Meta, firstMip))
        {
            return false;
        }

        sourceMeta = layout.Meta;
        var outputMeta = sourceMeta;
        outputMeta.Width = ReduceDimension(sourceMeta.Width, firstMip);
        outputMeta.Height = ReduceDimension(sourceMeta.Height, firstMip);
        outputMeta.MipLevels = layout.MipCount - firstMip;
        var header = BuildHeader(outputMeta);
        if (header.Format == TexFile.TextureFormat.Unknown)
        {
            return false;
        }

        var payloadSize = 0;
        for (var mip = firstMip; mip < layout.MipCount; ++mip)
        {
            header.OffsetToSurface[mip - firstMip] = checked((uint)(HeaderSize + payloadSize));
            payloadSize = checked(payloadSize + layout.MipSizes[mip]);
        }
        SetLodOffsets(ref header);
        cancellationToken.ThrowIfCancellationRequested();

        source.Position = layout.MipOffsets[firstMip];
        using var output = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        WriteHeader(output, header);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Min(payloadSize, 1024 * 1024));
        try
        {
            var remaining = payloadSize;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(remaining, buffer.Length);
                var read = source.ReadAtLeast(buffer.AsSpan(0, count), count, throwOnEndOfStream: false);
                if (read != count)
                {
                    throw new InvalidDataException("TEX retained mip payload is truncated.");
                }
                output.Write(buffer.AsSpan(0, count));
                remaining -= count;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        return true;
    }

    public static bool TryLoadMipChain(string path, int firstMip, out ScratchImage? scratch)
    {
        scratch = null;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return TryLoadMipChain(stream, firstMip, out scratch);
    }

    public static bool TryLoadTopMip(string path, out ScratchImage? scratch)
    {
        scratch = null;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return TryLoadTopMip(stream, out scratch);
    }

    public static void Save(string path, ScratchImage image)
    {
        var header = BuildHeader(image);
        if (header.Format == TexFile.TextureFormat.Unknown)
        {
            throw new InvalidOperationException($"Unable to export TEX file with unsupported format {image.Meta.Format}.");
        }

        var mode = File.Exists(path) ? FileMode.Truncate : FileMode.CreateNew;
        using var stream = new FileStream(path, mode, FileAccess.Write, FileShare.Read);
        WriteHeader(stream, header);
        stream.Write(image.Pixels);
        GC.KeepAlive(image);
    }

    public static string? SaveBc7(string path, Xubc7NativeModule.Xubc7Bc7Buffer buffer)
    {
        var header = BuildBc7Header(buffer);
        var mode = File.Exists(path) ? FileMode.Truncate : FileMode.CreateNew;
        using var stream = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.Read);
        var algorithm = FileGenerationIdentityReader.TryRead(stream.SafeFileHandle, out _)
            ? (Crypto.HashAlgo?)null : Crypto.HashAlgo.Blake3;
        var digest = WriteBc7(stream, header, buffer.Pixels, algorithm);
        GC.KeepAlive(buffer);
        return digest;
    }

    public static void WarmRuntimeBackends()
    {
        _ = DXGIFormat.B8G8R8A8UNorm.BitsPerPixel();
        _ = DXGIFormat.B8G8R8X8UNorm.BitsPerPixel();
        _ = DXGIFormat.B4G4R4A4UNorm.BitsPerPixel();
        _ = DXGIFormat.B5G5R5A1UNorm.BitsPerPixel();
        _ = DXGIFormat.R8UNorm.BitsPerPixel();
        _ = DXGIFormat.A8UNorm.BitsPerPixel();
        _ = DXGIFormat.BC3UNorm.BitsPerPixel();
        _ = DXGIFormat.BC5UNorm.BitsPerPixel();
        _ = DXGIFormat.BC7UNorm.BitsPerPixel();
    }

    private static bool TryLoadMipChain(Stream stream, int firstMip, out ScratchImage? scratch)
    {
        scratch = null;
        if (firstMip < 0)
        {
            return false;
        }

        if (!TryReadLayout(stream, out var layout))
        {
            return false;
        }

        if (!CanLoadMipChainPartially(layout.Meta, firstMip))
        {
            return false;
        }

        var adjustedMeta = layout.Meta;
        adjustedMeta.MipLevels = layout.MipCount - firstMip;
        adjustedMeta.Width = ReduceDimension(layout.Meta.Width, firstMip);
        adjustedMeta.Height = ReduceDimension(layout.Meta.Height, firstMip);

        var expectedSize = 0;
        for (var mip = firstMip; mip < layout.MipCount; mip++)
        {
            expectedSize += layout.MipSizes[mip];
        }

        scratch = ScratchImage.Initialize(adjustedMeta);
        if (scratch.Pixels.Length != expectedSize)
        {
            scratch.Dispose();
            scratch = null;
            return false;
        }

        stream.Position = layout.MipOffsets[firstMip];
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        ReadPixelData(reader, scratch);
        return true;
    }

    private static bool TryLoadTopMip(Stream stream, out ScratchImage? scratch)
    {
        scratch = null;

        if (!TryReadLayout(stream, out var layout))
        {
            return false;
        }

        if (!CanLoadTopMipPartially(layout.Meta))
        {
            return false;
        }

        var adjustedMeta = layout.Meta;
        adjustedMeta.MipLevels = 1;

        scratch = ScratchImage.Initialize(adjustedMeta);
        if (scratch.Pixels.Length != layout.MipSizes[0])
        {
            scratch.Dispose();
            scratch = null;
            return false;
        }

        stream.Position = layout.MipOffsets[0];
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        ReadPixelData(reader, scratch);
        return true;
    }

    internal static bool TryReadLayout(Stream stream, out TexLayout layout)
    {
        layout = default;

        try
        {
            if (!TryReadHeaderMetadata(stream, out var header, out var meta))
            {
                return false;
            }
            var mipOffsets = new uint[MaxSupportedMipLevels];
            var mipSizes = new int[MaxSupportedMipLevels];
            var mipCount = ComputeMipLayout(stream.Length, header, meta, mipOffsets, mipSizes, out _);
            if (mipCount <= 0)
            {
                return false;
            }

            meta.MipLevels = mipCount;
            layout = new TexLayout(header, meta, mipCount, mipOffsets, mipSizes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReadCompleteLayout(ReadOnlySpan<byte> bytes, long length, out TexLayout layout)
    {
        layout = default;
        if (bytes.Length < HeaderSize)
            return false;
        try
        {
            var header = MemoryMarshal.Read<TexFile.TexHeader>(bytes);
            if (header.Width == 0 || header.Height == 0 || !TryReadHeaderMetadata(header, out var meta))
                return false;
            var offsets = new uint[MaxSupportedMipLevels];
            var sizes = new int[MaxSupportedMipLevels];
            int count = ComputeMipLayout(length, header, meta, offsets, sizes, out _);
            if (!HasCompleteMipChain(length, header.MipCount, count, offsets, sizes))
                return false;
            layout = new TexLayout(header, meta, count, offsets, sizes);
            return true;
        }
        catch (Exception ex) when (ex is OverflowException or InvalidOperationException)
        {
            return false;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S6640", Justification = "TEX stores mip offsets in a fixed native header array.")]
    internal static unsafe string? SaveBc7(Stream stream, in TexMeta meta, ReadOnlySpan<byte> pixels, Crypto.HashAlgo? algorithm)
    {
        if (!CanLoadTopMipPartially(meta) || meta.MipLevels > MaxSupportedMipLevels
            || meta.Width > ushort.MaxValue || meta.Height > ushort.MaxValue
            || !TextureCompressionCapabilities.SupportsBlockCompressedDimensions(meta.Width, meta.Height))
            throw new InvalidDataException("Unsupported BC7 texture layout.");
        var output = meta;
        output.Format = DXGIFormat.BC7UNorm;
        var header = BuildHeader(output);
        int size = 0;
        for (int mip = 0; mip < output.MipLevels; mip++)
        {
            header.OffsetToSurface[mip] = checked((uint)(HeaderSize + size));
            size = checked(size + Math.Max(1, ((output.Width >> mip) + 3) / 4)
                * Math.Max(1, ((output.Height >> mip) + 3) / 4) * 16);
        }
        if (size != pixels.Length)
            throw new InvalidDataException("BC7 payload does not match its mip layout.");
        SetLodOffsets(ref header);
        return WriteBc7(stream, header, pixels, algorithm);
    }

    private static string? WriteBc7(Stream stream, in TexFile.TexHeader header, ReadOnlySpan<byte> pixels,
        Crypto.HashAlgo? algorithm)
    {
        if (!algorithm.HasValue)
        {
            WriteHeader(stream, header);
            stream.Write(pixels);
            return null;
        }

        Span<byte> headerBytes = stackalloc byte[HeaderSize];
        WriteHeader(headerBytes, header);
        using var blake3 = algorithm == Crypto.HashAlgo.Blake3 ? Crypto.CreateBlake3Hasher() : null;
        using var sha1 = blake3 is null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
        Write(headerBytes);
        const int writeSize = 256 * 1024;
        while (!pixels.IsEmpty)
        {
            var part = pixels[..Math.Min(pixels.Length, writeSize)];
            Write(part);
            pixels = pixels[part.Length..];
        }
        return blake3 is not null ? blake3.Finalize().ToString() : Convert.ToHexString(sha1!.GetHashAndReset());

        void Write(ReadOnlySpan<byte> bytes)
        {
            stream.Write(bytes);
            if (blake3 is not null)
                blake3.Update(bytes);
            else
                sha1!.AppendData(bytes);
        }
    }

    private static bool TryReadHeaderMetadata(Stream stream, out TexFile.TexHeader header, out TexMeta meta)
    {
        stream.Position = 0;
        header = ReadHeader(stream);
        return TryReadHeaderMetadata(header, out meta);
    }

    private static bool TryReadHeaderMetadata(TexFile.TexHeader header, out TexMeta meta)
    {
        meta = default;
        if (header.MipCount is <= 0 or > MaxSupportedMipLevels
            || !IsSupported2DLayout(header.Type, header.Depth, header.ArraySize))
        {
            return false;
        }

        meta = CreateMeta(header);
        return true;
    }

    private static TexFile.TexHeader ReadHeader(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[HeaderSize];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (read != HeaderSize)
        {
            throw new EndOfStreamException($"Incomplete TEX header: expected {HeaderSize} bytes, read {read} bytes.");
        }

        return MemoryMarshal.Read<TexFile.TexHeader>(buffer);
    }

    private static TexMeta CreateMeta(in TexFile.TexHeader header)
    {
        var meta = new TexMeta
        {
            Width = header.Width,
            Height = header.Height,
            Depth = Math.Max(header.Depth, (ushort)1),
            ArraySize = 1,
            MipLevels = header.MipCount,
            Format = header.Format.ToDxgi(),
            Dimension = header.Type.ToDimension(),
            MiscFlags = header.Type.HasFlag(TexFile.Attribute.TextureTypeCube) ? D3DResourceMiscFlags.TextureCube : 0,
            MiscFlags2 = 0,
        };

        if (meta.Format == DXGIFormat.Unknown)
        {
            throw new InvalidOperationException($"TEX format {header.Format} cannot be mapped to DXGI.");
        }

        if (meta.Dimension == TexDimension.Unknown)
        {
            throw new InvalidOperationException($"Unrecognised TEX dimension attribute {header.Type}.");
        }

        return meta;
    }

    private static unsafe int ComputeMipLayout(
        long totalLength,
        in TexFile.TexHeader header,
        in TexMeta meta,
        Span<uint> mipOffsets,
        Span<int> mipSizes,
        out bool isCompressed)
    {
        var width = Math.Max(meta.Width, 1);
        var height = Math.Max(meta.Height, 1);
        // BC7 uses 16 bytes per 4x4 block.
        var isBc7 = meta.Format == DXGIFormat.BC7UNorm;
        isCompressed = isBc7 || meta.Format.IsCompressed();
        var bitsPerPixel = isBc7 ? 8 : meta.Format.BitsPerPixel();
        var bytesPerBlock = isCompressed ? bitsPerPixel * 16 / 8 : 0;

        long expectedOffset = HeaderSize;
        var remaining = totalLength - HeaderSize;

        for (var level = 0; level < MaxSupportedMipLevels; level++)
        {
            var declaredOffset = header.OffsetToSurface[level];
            if (declaredOffset == 0)
            {
                return level;
            }

            if (declaredOffset != expectedOffset || remaining <= 0)
            {
                return level;
            }

            var mipSize = isCompressed
                ? checked(Math.Max(1, (width + 3) / 4) * Math.Max(1, (height + 3) / 4) * bytesPerBlock)
                : checked((int)((long)width * height * bitsPerPixel / 8));
            if (mipSize > remaining)
            {
                return level;
            }

            if (expectedOffset - HeaderSize + mipSize > int.MaxValue)
            {
                return 0;
            }

            mipOffsets[level] = declaredOffset;
            mipSizes[level] = mipSize;

            expectedOffset += mipSize;
            remaining -= mipSize;

            if (width == 1 && height == 1)
            {
                return level + 1;
            }

            width = Math.Max(width / 2, 1);
            height = Math.Max(height / 2, 1);
        }

        return MaxSupportedMipLevels;
    }

    internal static bool IsSupported2DLayout(TexFile.Attribute type, int depth, int arraySize)
        => (type & TexFile.Attribute.TextureTypeMask) == TexFile.Attribute.TextureType2D
            && depth <= 1
            && arraySize == 0;

    private static bool CanLoadMipChainPartially(in TexMeta meta, int firstMip)
        => firstMip > 0
            && meta.Dimension == TexDimension.Tex2D
            && !meta.IsCubeMap
            && meta.ArraySize == 1
            && meta.Depth <= 1
            && meta.MipLevels > firstMip;

    private static bool CanLoadTopMipPartially(in TexMeta meta)
        => meta.Dimension == TexDimension.Tex2D
            && !meta.IsCubeMap
            && meta.ArraySize == 1
            && meta.Depth <= 1
            && meta.MipLevels > 0;

    private static int ReduceDimension(int value, int iterations)
    {
        var result = value;
        for (var i = 0; i < iterations; i++)
        {
            result = ReduceDimension(result);
        }

        return result;
    }

    private static int ReduceDimension(int value)
        => value <= 1 ? 1 : Math.Max(1, value / 2);

    private static unsafe void ReadPixelData(BinaryReader reader, ScratchImage image)
    {
        try
        {
            fixed (byte* destination = image.Pixels)
            {
                var span = new Span<byte>(destination, image.Pixels.Length);
                var read = reader.BaseStream.ReadAtLeast(span, span.Length, throwOnEndOfStream: false);
                if (read < span.Length)
                {
                    throw new InvalidDataException($"TEX pixel buffer is truncated (read {read} of {span.Length} bytes).");
                }
            }
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static TexFile.TexHeader BuildHeader(ScratchImage image)
    {
        var header = BuildHeader(image.Meta);
        PopulateOffsets(ref header, image);
        return header;
    }

    private static TexFile.TexHeader BuildHeader(in TexMeta meta)
    {
        return new TexFile.TexHeader
        {
            Width = (ushort)meta.Width,
            Height = (ushort)meta.Height,
            Depth = (ushort)Math.Max(meta.Depth, 1),
            MipCount = (byte)Math.Min(meta.MipLevels, MaxSupportedMipLevels),
            Format = meta.Format.ToTex(),
            Type = meta.Dimension switch
            {
                _ when meta.IsCubeMap => TexFile.Attribute.TextureTypeCube,
                TexDimension.Tex1D => TexFile.Attribute.TextureType1D,
                TexDimension.Tex2D => TexFile.Attribute.TextureType2D,
                TexDimension.Tex3D => TexFile.Attribute.TextureType3D,
                _ => 0,
            },
        };

    }

    private static unsafe TexFile.TexHeader BuildBc7Header(Xubc7NativeModule.Xubc7Bc7Buffer buffer)
    {
        var header = new TexFile.TexHeader
        {
            Width = buffer.Width,
            Height = buffer.Height,
            Depth = 1,
            MipCount = checked((byte)buffer.MipCount),
            Format = TexFile.TextureFormat.BC7,
            Type = TexFile.Attribute.TextureType2D,
        };

        for (var i = 0; i < buffer.MipCount; i++)
            header.OffsetToSurface[i] = checked(HeaderSize + buffer.GetMipOffset(i));

        SetLodOffsets(ref header);
        return header;
    }

    private static unsafe void PopulateOffsets(ref TexFile.TexHeader header, ScratchImage image)
    {
        var index = 0;
        fixed (byte* basePtr = image.Pixels)
        {
            foreach (var mip in image.Images)
            {
                if (index >= MaxSupportedMipLevels)
                {
                    break;
                }

                var byteOffset = (byte*)mip.Pixels - basePtr;
                header.OffsetToSurface[index++] = HeaderSize + (uint)byteOffset;
            }
        }

        while (index < MaxSupportedMipLevels)
        {
            header.OffsetToSurface[index++] = 0;
        }

        SetLodOffsets(ref header);
    }

    private static unsafe void SetLodOffsets(ref TexFile.TexHeader header)
    {
        header.LodOffset[0] = 0;
        header.LodOffset[1] = (byte)Math.Min(header.MipCount - 1, 1);
        header.LodOffset[2] = (byte)Math.Min(header.MipCount - 1, 2);
    }

    private static void WriteHeader(Stream stream, in TexFile.TexHeader header)
    {
        Span<byte> bytes = stackalloc byte[HeaderSize];
        WriteHeader(bytes, header);
        stream.Write(bytes);
    }

    private static unsafe void WriteHeader(Span<byte> bytes, in TexFile.TexHeader header)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)header.Type);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], (uint)header.Format);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[8..], header.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[10..], header.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[12..], header.Depth);
        bytes[14] = (byte)(header.MipCount | (header.MipUnknownFlag ? 0x80 : 0));
        bytes[15] = header.ArraySize;
        for (var i = 0; i < 3; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[(16 + i * sizeof(uint))..], header.LodOffset[i]);
        for (var i = 0; i < MaxSupportedMipLevels; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[(28 + i * sizeof(uint))..], header.OffsetToSurface[i]);
    }

    private static TexDimension ToDimension(this TexFile.Attribute attribute)
        => (attribute & TexFile.Attribute.TextureTypeMask) switch
        {
            TexFile.Attribute.TextureType1D => TexDimension.Tex1D,
            TexFile.Attribute.TextureType2D => TexDimension.Tex2D,
            TexFile.Attribute.TextureType3D => TexDimension.Tex3D,
            _ => TexDimension.Unknown,
        };

    private static DXGIFormat ToDxgi(this TexFile.TextureFormat format)
        => format switch
        {
            TexFile.TextureFormat.L8 => DXGIFormat.R8UNorm,
            TexFile.TextureFormat.A8 => DXGIFormat.A8UNorm,
            TexFile.TextureFormat.B4G4R4A4 => DXGIFormat.B4G4R4A4UNorm,
            TexFile.TextureFormat.B5G5R5A1 => DXGIFormat.B5G5R5A1UNorm,
            TexFile.TextureFormat.B8G8R8A8 => DXGIFormat.B8G8R8A8UNorm,
            TexFile.TextureFormat.B8G8R8X8 => DXGIFormat.B8G8R8X8UNorm,
            TexFile.TextureFormat.R32F => DXGIFormat.R32Float,
            TexFile.TextureFormat.R16G16F => DXGIFormat.R16G16Float,
            TexFile.TextureFormat.R32G32F => DXGIFormat.R32G32Float,
            TexFile.TextureFormat.R16G16B16A16F => DXGIFormat.R16G16B16A16Float,
            TexFile.TextureFormat.R32G32B32A32F => DXGIFormat.R32G32B32A32Float,
            TexFile.TextureFormat.BC1 => DXGIFormat.BC1UNorm,
            TexFile.TextureFormat.BC2 => DXGIFormat.BC2UNorm,
            TexFile.TextureFormat.BC3 => DXGIFormat.BC3UNorm,
            (TexFile.TextureFormat)0x6120 => DXGIFormat.BC4UNorm,
            TexFile.TextureFormat.BC5 => DXGIFormat.BC5UNorm,
            (TexFile.TextureFormat)0x6330 => DXGIFormat.BC6HSF16,
            TexFile.TextureFormat.BC7 => DXGIFormat.BC7UNorm,
            TexFile.TextureFormat.D16 => DXGIFormat.R16G16B16A16Typeless,
            TexFile.TextureFormat.D24S8 => DXGIFormat.R24G8Typeless,
            TexFile.TextureFormat.Shadow16 => DXGIFormat.R16Typeless,
            TexFile.TextureFormat.Shadow24 => DXGIFormat.R24G8Typeless,
            _ => DXGIFormat.Unknown,
        };

    private static TexFile.TextureFormat ToTex(this DXGIFormat format)
        => format switch
        {
            DXGIFormat.R8UNorm => TexFile.TextureFormat.L8,
            DXGIFormat.A8UNorm => TexFile.TextureFormat.A8,
            DXGIFormat.B4G4R4A4UNorm => TexFile.TextureFormat.B4G4R4A4,
            DXGIFormat.B5G5R5A1UNorm => TexFile.TextureFormat.B5G5R5A1,
            DXGIFormat.B8G8R8A8UNorm => TexFile.TextureFormat.B8G8R8A8,
            DXGIFormat.B8G8R8X8UNorm => TexFile.TextureFormat.B8G8R8X8,
            DXGIFormat.R32Float => TexFile.TextureFormat.R32F,
            DXGIFormat.R16G16Float => TexFile.TextureFormat.R16G16F,
            DXGIFormat.R32G32Float => TexFile.TextureFormat.R32G32F,
            DXGIFormat.R16G16B16A16Float => TexFile.TextureFormat.R16G16B16A16F,
            DXGIFormat.R32G32B32A32Float => TexFile.TextureFormat.R32G32B32A32F,
            DXGIFormat.BC1UNorm => TexFile.TextureFormat.BC1,
            DXGIFormat.BC2UNorm => TexFile.TextureFormat.BC2,
            DXGIFormat.BC3UNorm => TexFile.TextureFormat.BC3,
            DXGIFormat.BC4UNorm => (TexFile.TextureFormat)0x6120,
            DXGIFormat.BC5UNorm => TexFile.TextureFormat.BC5,
            DXGIFormat.BC6HSF16 => (TexFile.TextureFormat)0x6330,
            DXGIFormat.BC7UNorm => TexFile.TextureFormat.BC7,
            DXGIFormat.R16G16B16A16Typeless => TexFile.TextureFormat.D16,
            DXGIFormat.R24G8Typeless => TexFile.TextureFormat.D24S8,
            DXGIFormat.R16Typeless => TexFile.TextureFormat.Shadow16,
            _ => TexFile.TextureFormat.Unknown,
        };
}
