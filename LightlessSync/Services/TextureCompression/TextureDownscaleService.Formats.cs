using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Utils;
using Lumina.Data.Files;
using Microsoft.Extensions.Logging;
using OtterTex;
using System.Buffers.Binary;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private static readonly IReadOnlyDictionary<int, TextureCompressionTarget> BlockCompressedFormatMap =
        new Dictionary<int, TextureCompressionTarget>
        {
            // TexFile.TextureFormat values
            [unchecked((int)TexFile.TextureFormat.BC1)] = TextureCompressionTarget.BC1,
            [unchecked((int)TexFile.TextureFormat.BC2)] = TextureCompressionTarget.BC3,
            [unchecked((int)TexFile.TextureFormat.BC3)] = TextureCompressionTarget.BC3,
            [unchecked((int)TexFile.TextureFormat.BC5)] = TextureCompressionTarget.BC5,
            [unchecked((int)TexFile.TextureFormat.BC7)] = TextureCompressionTarget.BC7,
            [0x6120] = TextureCompressionTarget.BC4, // BC4 format
            [0x6330] = TextureCompressionTarget.BC7, // BC6H treated as BC7 for detection

            // DXGI_FORMAT values (used when downscaling from DXGI metadata)
            [70] = TextureCompressionTarget.BC1, // DXGI_FORMAT_BC1_TYPELESS
            [71] = TextureCompressionTarget.BC1, // DXGI_FORMAT_BC1_UNORM
            [72] = TextureCompressionTarget.BC1, // DXGI_FORMAT_BC1_UNORM_SRGB

            [73] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC2_TYPELESS
            [74] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC2_UNORM
            [75] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC2_UNORM_SRGB
            [76] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC3_TYPELESS
            [77] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC3_UNORM
            [78] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC3_UNORM_SRGB

            [79] = TextureCompressionTarget.BC4, // DXGI_FORMAT_BC4_TYPELESS
            [80] = TextureCompressionTarget.BC4, // DXGI_FORMAT_BC4_UNORM
            [81] = TextureCompressionTarget.BC4, // DXGI_FORMAT_BC4_SNORM

            [82] = TextureCompressionTarget.BC5, // DXGI_FORMAT_BC5_TYPELESS
            [83] = TextureCompressionTarget.BC5, // DXGI_FORMAT_BC5_UNORM
            [84] = TextureCompressionTarget.BC5, // DXGI_FORMAT_BC5_SNORM

            [94] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC6H_TYPELESS (treated as BC7 for block detection)
            [95] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC6H_UF16
            [96] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC6H_SF16
            [97] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC7_TYPELESS
            [98] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC7_UNORM
            [99] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC7_UNORM_SRGB
        };

    private static DXGIFormat ResolveDownscaleSaveTargetFormat(DXGIFormat sourceFormat)
    {
        if (sourceFormat.IsCompressed())
        {
            return sourceFormat;
        }

        return sourceFormat switch
        {
            DXGIFormat.B4G4R4A4UNorm => DXGIFormat.B4G4R4A4UNorm,
            DXGIFormat.B5G5R5A1UNorm => DXGIFormat.B5G5R5A1UNorm,
            DXGIFormat.B8G8R8X8UNorm => DXGIFormat.B8G8R8X8UNorm,
            DXGIFormat.R8UNorm => DXGIFormat.R8UNorm,
            DXGIFormat.A8UNorm => DXGIFormat.A8UNorm,
            _ => DXGIFormat.B8G8R8A8UNorm,
        };
    }

    private int ResolveTargetMaxDimension()
    {
        return TextureOptimizationDefaults.ResolveMaxDimension(_playerPerformanceConfigService.Current.TextureDownscaleMaxDimension);
    }

    internal readonly struct TexHeaderInfo
    {
        public TexHeaderInfo(
            TexFile.Attribute type,
            ushort width,
            ushort height,
            ushort depth,
            byte mipLevels,
            byte arraySize,
            TexFile.TextureFormat format)
        {
            Type = type;
            Width = width;
            Height = height;
            Depth = depth;
            MipLevels = mipLevels;
            ArraySize = arraySize;
            Format = format;
        }

        public TexFile.Attribute Type { get; }
        public ushort Width { get; }
        public ushort Height { get; }
        public ushort Depth { get; }
        public byte MipLevels { get; }
        public byte ArraySize { get; }
        public TexFile.TextureFormat Format { get; }

        public bool IsSupported2D
            => TexFileHelper.IsSupported2DLayout(Type, Depth, ArraySize)
                && Width > 0
                && Height > 0
                && MipLevels is > 0 and <= TexFileHelper.MaxSupportedMipLevels;
    }

    internal static bool TryReadTexHeader(string path, out TexHeaderInfo header)
        => TryReadTexHeader(path, out header, out _);

    private static bool TryReadTexHeader(string path, out TexHeaderInfo header, out bool missing)
    {
        header = default;
        missing = false;

        try
        {
            using var file = CachePathUtils.OpenExistingForRead(path, out missing);
            Span<byte> buffer = stackalloc byte[16];
            if (file is null || !TexFileHelper.TryReadHeaderBytes(file, buffer))
                return false;

            var type = (TexFile.Attribute)BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]);
            var formatValue = BinaryPrimitives.ReadInt32LittleEndian(buffer[4..8]);
            var format = (TexFile.TextureFormat)formatValue;
            var width = BinaryPrimitives.ReadUInt16LittleEndian(buffer[8..10]);
            var height = BinaryPrimitives.ReadUInt16LittleEndian(buffer[10..12]);
            var depth = BinaryPrimitives.ReadUInt16LittleEndian(buffer[12..14]);
            var mipLevels = (byte)(buffer[14] & 0x7F);
            var arraySize = buffer[15];
            header = new TexHeaderInfo(type, width, height, depth, mipLevels, arraySize, format);
            return true;
        }
        catch (Exception ex)
        {
            missing = ex is FileNotFoundException or DirectoryNotFoundException;
            return false;
        }
    }

    private static FileStream? TryOpenValidTexFile(string path, out TexHeaderInfo header)
    {
        header = default;
        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            if (TexFileHelper.TryReadValidHeader(stream, out var parsed))
            {
                header = new TexHeaderInfo(parsed.Type, parsed.Width, parsed.Height, parsed.Depth,
                    checked((byte)parsed.MipCount), parsed.ArraySize, parsed.Format);
                return stream;
            }
        }
        catch
        {
        }

        stream?.Dispose();
        return null;
    }

    private static bool IsBlockCompressedFormat(TexFile.TextureFormat format)
        => TryGetCompressionTarget(format, out _);

    private static bool TryGetCompressionTarget(TexFile.TextureFormat format, out TextureCompressionTarget target)
    {
        if (BlockCompressedFormatMap.TryGetValue(unchecked((int)format), out var mapped))
        {
            target = mapped;
            return true;
        }

        target = default;
        return false;
    }

    private void RegisterDownscaledTexture(string hash, string sourcePath, string destination, bool preserveOriginal, bool outputChanged = true)
    {
        var outputKey = Path.GetFileNameWithoutExtension(destination);
        var key = outputKey.StartsWith(Xubc7TextureCacheKey.GetOptimizedPrefix(hash), StringComparison.OrdinalIgnoreCase) ? outputKey : hash;
        _downscaledPaths.Track(key, destination);
        _sizeCache.InvalidateHash(hash);
        if (outputChanged)
        {
            _outputVersions.AddOrUpdate(hash, 1, static (_, version) => version + 1);
            _logger.LogDebug("Downscaled texture {Hash} -> {Path}", hash, destination);
        }
        else
        {
            _logger.LogTrace("Reusing optimized texture {Hash} -> {Path}", hash, destination);
        }

        _fileCacheManager.RegisterOptimizedFile(hash, sourcePath, destination,
            preserveOriginal || _playerPerformanceConfigService.Current.KeepOriginalTextureFiles);
    }

    private string? GetExistingDownscaledPath(string hash)
    {
        var candidate = Path.Combine(GetDownscaledDirectory(), $"{hash}.tex");
        return File.Exists(candidate) ? candidate : null;
    }

    private string GetDownscaledDirectory()
    {
        var directory = Path.Combine(_configService.Current.CacheFolder, FolderName);
        if (!Directory.Exists(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Failed to create downscaled directory {Directory}", directory);
            }
        }

        return directory;
    }
}
