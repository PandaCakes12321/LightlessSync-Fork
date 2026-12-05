using LightlessSync.Utils;
using Lumina.Data.Files;
using Microsoft.Extensions.Logging;
using OtterTex;
using System.Numerics;
using OtterImage = OtterTex.Image;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private static (int width, int height) CalculateTargetSize(int width, int height, int targetMaxDimension)
        => TextureMipSelection.CalculateTargetSize(width, height, targetMaxDimension);

    private ScratchImage? TryConvertForSave(
        ScratchImage source,
        DXGIFormat sourceFormat,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var isCompressed = sourceFormat.IsCompressed();
        var targetFormat = ResolveDownscaleSaveTargetFormat(sourceFormat);
        _logger.LogDebug(
            "Downscale convert target {TargetFormat} (source {SourceFormat}, compressed {IsCompressed})",
            targetFormat,
            sourceFormat,
            isCompressed);

        try
        {
            return source.Convert(targetFormat);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to convert downscaled texture to {Format}.{Fallback}",
                targetFormat,
                isCompressed ? " Skipping downscale." : " Falling back to B8G8R8A8.");
            if (isCompressed)
            {
                return null;
            }

            return source.Convert(DXGIFormat.B8G8R8A8UNorm);
        }
    }

    private bool TryResolveCompressionTarget(TexHeaderInfo? headerInfo, DXGIFormat sourceFormat, out TextureCompressionTarget target)
    {
        if (headerInfo is { } info && TryGetCompressionTarget(info.Format, out target))
        {
            return _textureCompressionService.IsTargetSelectable(target);
        }

        if (sourceFormat.IsCompressed() && BlockCompressedFormatMap.TryGetValue((int)sourceFormat, out target))
        {
            return _textureCompressionService.IsTargetSelectable(target);
        }

        target = default;
        return false;
    }

    private bool TryResolveInlineAutoCompressionTarget(
        string sourcePath,
        string? gamePath,
        TextureMapKind mapKind,
        TexHeaderInfo? headerInfo,
        DXGIFormat sourceFormat,
        out TextureCompressionTarget target,
        out bool includeMipMaps)
    {
        target = default;
        includeMipMaps = false;

        var performanceConfig = _playerPerformanceConfigService.Current;
        if (!performanceConfig.EnableUncompressedTextureCompression)
        {
            return false;
        }

        if (!TryResolveAutoCompressionSourceFormat(headerInfo, sourceFormat, out var sourceTextureFormat))
        {
            return false;
        }

        if (IsBlockCompressedFormat(sourceTextureFormat))
        {
            return false;
        }

        if (!IsAutoCompressSourceFormat(sourceTextureFormat))
        {
            return false;
        }

        var suggestion = TextureMetadataHelper.GetSuggestedTarget(sourceTextureFormat.ToString(), mapKind, gamePath ?? sourcePath);
        if (suggestion is null)
        {
            return false;
        }

        target = _textureCompressionService.NormalizeTarget(suggestion.Value.Target);
        if (!_textureCompressionService.IsTargetSelectable(target))
        {
            return false;
        }

        includeMipMaps = !performanceConfig.SkipUncompressedTextureCompressionMipMaps;
        return true;
    }

    private static bool TryResolveAutoCompressionSourceFormat(
        TexHeaderInfo? headerInfo,
        DXGIFormat sourceFormat,
        out TexFile.TextureFormat format)
    {
        if (headerInfo is { } info)
        {
            format = info.Format;
            return true;
        }

        format = sourceFormat switch
        {
            DXGIFormat.B8G8R8A8UNorm => TexFile.TextureFormat.B8G8R8A8,
            DXGIFormat.B8G8R8X8UNorm => TexFile.TextureFormat.B8G8R8X8,
            DXGIFormat.B4G4R4A4UNorm => TexFile.TextureFormat.B4G4R4A4,
            DXGIFormat.B5G5R5A1UNorm => TexFile.TextureFormat.B5G5R5A1,
            DXGIFormat.R8UNorm => TexFile.TextureFormat.L8,
            DXGIFormat.A8UNorm => TexFile.TextureFormat.A8,
            _ => TexFile.TextureFormat.Unknown,
        };

        return format != TexFile.TextureFormat.Unknown;
    }

    private async Task<bool> TryCompressDownscaledScratchAsync(
        string hash,
        string destination,
        ScratchImage resizedScratch,
        TextureCompressionTarget target,
        bool includeMipMaps,
        CancellationToken cancellationToken,
        int? restoredMipLevels)
    {
        try
        {
            _logger.LogDebug("Downscale inline compress target {Target} for {Hash}.", target, hash);
            var compressed = await _textureCompressionService.TryCompressScratchToFileAsync(
                    resizedScratch,
                    destination,
                    target,
                    includeMipMaps,
                    cancellationToken,
                    restoredMipLevels)
                .ConfigureAwait(false);

            if (!compressed)
            {
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inline compress downscaled texture {Hash} to {Target}.", hash, target);
            return false;
        }
    }

    internal async Task TryAutoCompressAsync(
        string hash,
        string texturePath,
        string? gamePath,
        TextureMapKind mapKind,
        TexHeaderInfo? headerInfo,
        CancellationToken cancellationToken,
        bool preserveOriginal,
        string? preparedBc7 = null)
    {
        var performanceConfig = _playerPerformanceConfigService.Current;
        if (!performanceConfig.EnableUncompressedTextureCompression)
        {
            return;
        }

        var mutableTexturePath = ResolveManagedTexturePath(hash, texturePath, cancellationToken);
        if (string.IsNullOrWhiteSpace(mutableTexturePath))
        {
            _logger.LogDebug(
                "Skipping auto-compress for texture {Hash}; no mutable cache path resolved from: {Path}",
                hash,
                texturePath);
            return;
        }
        if (!string.Equals(texturePath, mutableTexturePath, StringComparison.Ordinal))
        {
            headerInfo = null;
        }
        texturePath = mutableTexturePath;
        var sourceTexturePath = texturePath;
        var outputTexturePath = sourceTexturePath;
        var shouldPreserveOriginal = preserveOriginal || performanceConfig.KeepOriginalTextureFiles;

        if (shouldPreserveOriginal
            && !string.IsNullOrWhiteSpace(hash)
            && !IsManagedDownscaledPath(sourceTexturePath))
        {
            var downscaledOutputPath = Path.Combine(GetDownscaledDirectory(), $"{hash}.tex");
            if (!CachePathUtils.LocalPathComparer.Equals(sourceTexturePath, downscaledOutputPath))
            {
                if (!_fileCacheManager.CanMutateCacheFilePath(downscaledOutputPath))
                {
                    _logger.LogWarning("Skipping auto-compress for texture {Hash}, destination path is outside managed cache roots: {Path}", hash, downscaledOutputPath);
                    return;
                }

                try
                {
                    var outputDirectory = Path.GetDirectoryName(downscaledOutputPath);
                    if (!string.IsNullOrWhiteSpace(outputDirectory))
                    {
                        Directory.CreateDirectory(outputDirectory);
                    }

                    outputTexturePath = downscaledOutputPath;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Skipping auto-compress for texture {Hash}, failed to create preserved output at: {Path}", hash, downscaledOutputPath);
                    return;
                }
            }
        }

        var info = headerInfo ?? (TryReadTexHeader(sourceTexturePath, out var header) ? header : (TexHeaderInfo?)null);
        if (!info.HasValue)
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; unable to read header.", hash);
            return;
        }

        if (!info.Value.IsSupported2D)
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; texture layout is not supported.", hash);
            return;
        }

        if (IsBlockCompressedFormat(info.Value.Format))
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; already block-compressed.", hash);
            return;
        }

        if (!IsAutoCompressSourceFormat(info.Value.Format))
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; unsupported format {Format}.", hash, info.Value.Format);
            return;
        }

        if (!TextureCompressionCapabilities.SupportsBlockCompressedDimensions(info.Value.Width, info.Value.Height))
        {
            _logger.LogDebug(
                "Skipping auto-compress for texture {Hash}; {Width}x{Height} is not compatible with block compression.",
                hash,
                info.Value.Width,
                info.Value.Height);
            return;
        }

        var suggestion = TextureMetadataHelper.GetSuggestedTarget(info.Value.Format.ToString(), mapKind, gamePath ?? sourceTexturePath);
        if (suggestion is null)
        {
            return;
        }

        var target = _textureCompressionService.NormalizeTarget(suggestion.Value.Target);
        if (!_textureCompressionService.IsTargetSelectable(target))
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; target {Target} not supported.", hash, target);
            return;
        }

        _logger.LogDebug(
            "Auto-compressing texture {Hash} ({Path}) format {Format} map {MapKind} -> {Target}",
            hash,
            sourceTexturePath,
            info.Value.Format,
            mapKind,
            target);

        try
        {
            var includeMipMaps = !performanceConfig.SkipUncompressedTextureCompressionMipMaps;
            var compressed = preparedBc7 is not null && target == TextureCompressionTarget.BC7
                ? await _textureCompressionService.CommitPreparedBc7Async(preparedBc7, outputTexturePath, cancellationToken).ConfigureAwait(false)
                : await _textureCompressionService.TryCompressTextureFileToFileAsync(
                        sourceTexturePath,
                        outputTexturePath,
                        target,
                        includeMipMaps,
                        cancellationToken)
                .ConfigureAwait(false);

            if (compressed
                && (!CachePathUtils.LocalPathComparer.Equals(sourceTexturePath, outputTexturePath)
                    || IsManagedDownscaledPath(outputTexturePath)))
            {
                RegisterDownscaledTexture(hash, sourceTexturePath, outputTexturePath, preserveOriginal: true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-compress failed for texture {Hash} ({Path})", hash, sourceTexturePath);
        }
    }

    private static bool IsAutoCompressSourceFormat(TexFile.TextureFormat format)
        => format == TexFile.TextureFormat.B8G8R8A8
            || format == TexFile.TextureFormat.B8G8R8X8
            || format == TexFile.TextureFormat.B4G4R4A4
            || format == TexFile.TextureFormat.B5G5R5A1;

    private static bool IsIndexMap(TextureMapKind kind)
        => kind == TextureMapKind.Index;

    private string? ResolveManagedTexturePath(string hash, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return _fileCacheManager.ResolveMutableManagedPath(hash, path, "tex");
    }

    private async Task<bool> TryFinalizeDownscaledScratchAsync(
        string hash,
        string sourcePath,
        string destination,
        TextureMapKind mapKind,
        string? gamePath,
        bool preserveOriginal,
        TexHeaderInfo? headerInfo,
        DXGIFormat sourceFormat,
        ScratchImage scratch,
        CancellationToken cancellationToken,
        TextureCompressionTarget? preferredCompressionTarget = null,
        bool preferredCompressionIncludeMipMaps = true,
        int? restoredMipLevels = null)
    {
        var attemptedInlineAutoCompression = false;
        var shouldRunAutoCompressFallback = false;
        var hasPreferredCompressionTarget = preferredCompressionTarget.HasValue;

        try
        {
            if (hasPreferredCompressionTarget
                && await TryCompressDownscaledScratchAsync(
                        hash,
                        destination,
                        scratch,
                        preferredCompressionTarget!.Value,
                        preferredCompressionIncludeMipMaps,
                        cancellationToken,
                        restoredMipLevels).ConfigureAwait(false))
            {
                RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal);
                return true;
            }

            var hasInlineAutoCompressionTarget = TryResolveInlineAutoCompressionTarget(
                sourcePath,
                gamePath,
                mapKind,
                headerInfo,
                sourceFormat,
                out var inlineAutoCompressionTarget,
                out var inlineAutoCompressMipMaps);

            if (hasInlineAutoCompressionTarget
                && (!hasPreferredCompressionTarget
                    || preferredCompressionTarget!.Value != inlineAutoCompressionTarget
                    || preferredCompressionIncludeMipMaps != inlineAutoCompressMipMaps))
            {
                attemptedInlineAutoCompression = true;
                if (await TryCompressDownscaledScratchAsync(
                        hash,
                        destination,
                        scratch,
                        inlineAutoCompressionTarget,
                        inlineAutoCompressMipMaps,
                        cancellationToken,
                        restoredMipLevels).ConfigureAwait(false))
                {
                    RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal);
                    return true;
                }

                shouldRunAutoCompressFallback = true;
            }

            var saveScratch = scratch;
            ScratchImage? restoredChain = null;
            ScratchImage? convertedScratch = null;
            try
            {
                if (restoredMipLevels is > 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scratch.GenerateMipMaps(out restoredChain, restoredMipLevels.Value,
                        FilterFlags.ForceNonWIC | FilterFlags.SeparateAlpha).ThrowIfError();
                    saveScratch = restoredChain;
                }

                if (!IsScratchReadyForSave(saveScratch, sourceFormat))
                {
                    convertedScratch = TryConvertForSave(saveScratch, sourceFormat, cancellationToken);
                    if (convertedScratch == null)
                    {
                        return false;
                    }

                    saveScratch = convertedScratch;
                }

                if (!await _textureCompressionService.TrySaveScratchToFileAsync(saveScratch, destination, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal);

                if (attemptedInlineAutoCompression && shouldRunAutoCompressFallback)
                {
                    await TryAutoCompressAsync(hash, destination, gamePath, mapKind, null, cancellationToken, preserveOriginal).ConfigureAwait(false);
                }

                return true;
            }
            finally
            {
                convertedScratch?.Dispose();
                restoredChain?.Dispose();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to finalize downscaled texture {Hash} from {SourcePath} -> {Destination}. MapKind={MapKind}, SourceFormat={SourceFormat}, HeaderFormat={HeaderFormat}",
                hash,
                sourcePath,
                destination,
                mapKind,
                sourceFormat,
                headerInfo?.Format);
            return false;
        }
    }

    private bool TryGetDirectMipTrim(
        TexHeaderInfo? headerInfo, int targetMaxDimension, bool onlyDownscaleUncompressed, out int firstMip)
    {
        firstMip = 0;
        if (headerInfo is not { IsSupported2D: true, MipLevels: > 1 } header
            || !ShouldTrimDimensions(header.Width, header.Height, Math.Max(1, (int)header.Depth), targetMaxDimension))
        {
            return false;
        }

        var compressed = IsBlockCompressedFormat(header.Format);
        if ((onlyDownscaleUncompressed && compressed)
            || (!compressed && header.Format is not (TexFile.TextureFormat.B8G8R8A8 or TexFile.TextureFormat.B8G8R8X8
                or TexFile.TextureFormat.B4G4R4A4 or TexFile.TextureFormat.B5G5R5A1
                or TexFile.TextureFormat.L8 or TexFile.TextureFormat.A8))
            || (!compressed && IsAutoCompressSourceFormat(header.Format)
                && _playerPerformanceConfigService.Current.EnableUncompressedTextureCompression))
        {
            return false;
        }

        var targetSize = CalculateTargetSize(header.Width, header.Height, targetMaxDimension);
        firstMip = CalculateDropCount(header.Width, header.Height, header.MipLevels, targetSize.width, targetSize.height);
        return firstMip > 0 && (!compressed || TextureCompressionCapabilities.SupportsBlockCompressedDimensions(
            ReduceDimension(header.Width, firstMip), ReduceDimension(header.Height, firstMip)));
    }

    private ScratchImage? TryCreateTrimmedScratch(
        string hash,
        string sourcePath,
        int targetMaxDimension,
        bool onlyDownscaleUncompressed,
        out DXGIFormat sourceFormat,
        out int? restoredMipLevels,
        TexHeaderInfo? headerInfo = null,
        CancellationToken cancellationToken = default)
    {
        sourceFormat = DXGIFormat.Unknown;
        restoredMipLevels = null;
        TexHeaderInfo? header = headerInfo;
        int dropCount = -1;
        int originalWidth = 0;
        int originalHeight = 0;
        int originalMipLevels = 0;

        try
        {
            if (!File.Exists(sourcePath))
            {
                _logger.LogWarning("Cannot trim mip levels for texture {Hash}; source path missing: {Path}", hash, sourcePath);
                return null;
            }

            if (header is null && TryReadTexHeader(sourcePath, out var discoveredHeader))
            {
                header = discoveredHeader;
            }

            if (header is TexHeaderInfo info)
            {
                originalWidth = info.Width;
                originalHeight = info.Height;
                originalMipLevels = info.MipLevels;

                if (onlyDownscaleUncompressed && IsBlockCompressedFormat(info.Format))
                {
                    _logger.LogTrace("Skipping mip trim for texture {Hash}; block compressed format {Format}.", hash, info.Format);
                    return null;
                }

                if (info.MipLevels <= 1)
                {
                    return null;
                }

                var headerDepth = info.Depth == 0 ? 1 : info.Depth;
                if (!ShouldTrimDimensions(info.Width, info.Height, headerDepth, targetMaxDimension))
                {
                    return null;
                }

                var headerTargetSize = CalculateTargetSize(info.Width, info.Height, targetMaxDimension);
                dropCount = CalculateDropCount(info.Width, info.Height, info.MipLevels, headerTargetSize.width, headerTargetSize.height);
                if (dropCount <= 0)
                {
                    return null;
                }

                if (IsBlockCompressedFormat(info.Format)
                    && !TextureCompressionCapabilities.SupportsBlockCompressedDimensions(
                        ReduceDimension(info.Width, dropCount), ReduceDimension(info.Height, dropCount)))
                {
                    return null;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (TexFileHelper.TryLoadMipChain(sourcePath, dropCount, out var partialTrimmed)
                && partialTrimmed != null)
            {
                sourceFormat = partialTrimmed.Meta.Format;
                var partialTrimTelemetry = default(TextureTelemetryData);
                TextureProcessingTelemetry.SetDimensions(
                    ref partialTrimTelemetry,
                    header?.Width ?? 0,
                    header?.Height ?? 0,
                    partialTrimmed.Meta.Width,
                    partialTrimmed.Meta.Height,
                    partialTrimmed.Meta.MipLevels,
                    (DXGIFormat)(int)partialTrimmed.Meta.Format);
                TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "mip trim", partialTrimTelemetry, sourcePath, "partial load");
                _logger.LogDebug("CPU trimmed {DropCount} top mip level(s) for texture {Hash} with partial mip load.", dropCount, hash);
                return partialTrimmed;
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var original = TexFileHelper.Load(sourcePath);
            var meta = original.Meta;
            sourceFormat = meta.Format;
            originalWidth = meta.Width;
            originalHeight = meta.Height;
            originalMipLevels = meta.MipLevels;
            if (!ShouldTrim(meta, targetMaxDimension))
            {
                return null;
            }

            if (dropCount < 0)
            {
                var targetSize = CalculateTargetSize(meta.Width, meta.Height, targetMaxDimension);
                dropCount = CalculateDropCount(meta, targetSize.width, targetSize.height);
            }
            if (dropCount <= 0)
            {
                return null;
            }

            if (meta.MipLevels <= dropCount)
            {
                var width = ReduceDimension(meta.Width, dropCount);
                var height = ReduceDimension(meta.Height, dropCount);
                var mipLevels = Math.Min((header?.MipLevels ?? meta.MipLevels) - dropCount,
                    1 + BitOperations.Log2((uint)Math.Max(width, height)));
                var rebuilt = ResizeTopMip(original, width, height, cancellationToken);
                restoredMipLevels = mipLevels;
                _logger.LogDebug(
                    "CPU resized validated mip 0 for texture {Hash}: {Width}x{Height}, {MipLevels} required mip levels.",
                    hash, width, height, mipLevels);
                return rebuilt;
            }

            var cpuTrimTelemetry = default(TextureTelemetryData);
            TextureProcessingTelemetry.SetDimensions(
                ref cpuTrimTelemetry,
                meta.Width,
                meta.Height,
                ReduceDimension(meta.Width, dropCount),
                ReduceDimension(meta.Height, dropCount),
                meta.MipLevels - dropCount,
                (DXGIFormat)(int)meta.Format);
            var trimStart = TextureProcessingTelemetry.BeginStage();
            var trimmed = TrimMipChain(original, dropCount);
            TextureProcessingTelemetry.EndStage(ref cpuTrimTelemetry, TextureTelemetryStage.Trim, trimStart);
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "mip trim", cpuTrimTelemetry, sourcePath);
            _logger.LogDebug("CPU trimmed {DropCount} top mip level(s) for texture {Hash}.", dropCount, hash);
            return trimmed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to build trimmed mip chain for texture {Hash} from {SourcePath}. TargetMax={TargetMaxDimension}, OnlyUncompressed={OnlyDownscaleUncompressed}, HeaderFormat={HeaderFormat}, OriginalSize={OriginalWidth}x{OriginalHeight}, OriginalMipLevels={OriginalMipLevels}, DropAttempt={DropCount}",
                hash,
                sourcePath,
                targetMaxDimension,
                onlyDownscaleUncompressed,
                header?.Format,
                originalWidth,
                originalHeight,
                originalMipLevels,
                dropCount);
            return null;
        }
    }

    private static int CalculateDropCount(in TexMeta meta, int targetWidth, int targetHeight)
        => CalculateDropCount(meta.Width, meta.Height, meta.MipLevels, targetWidth, targetHeight);

    private static int CalculateDropCount(int width, int height, int mipLevels, int targetWidth, int targetHeight)
        => TextureMipSelection.CalculateDropCount(width, height, mipLevels, targetWidth, targetHeight);

    private static ScratchImage ResizeTopMip(
        ScratchImage source, int width, int height, CancellationToken cancellationToken)
    {
        ScratchImage? decoded = null;
        ScratchImage? resized = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Meta.Format.IsCompressed())
            {
                decoded = TextureDirectColorHelper.ConvertToRgba(source, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var flags = FilterFlags.ForceNonWIC | FilterFlags.SeparateAlpha;
            (decoded ?? source).Resize(out resized, width, height, flags).ThrowIfError();
            cancellationToken.ThrowIfCancellationRequested();
            return resized;
        }
        catch
        {
            resized?.Dispose();
            throw;
        }
        finally
        {
            decoded?.Dispose();
        }
    }

    private static ScratchImage TrimMipChain(ScratchImage source, int dropCount)
    {
        var meta = source.Meta;
        var newMeta = meta;
        newMeta.MipLevels = meta.MipLevels - dropCount;
        newMeta.Width = ReduceDimension(meta.Width, dropCount);
        newMeta.Height = ReduceDimension(meta.Height, dropCount);
        if (meta.Dimension == TexDimension.Tex3D)
        {
            newMeta.Depth = ReduceDimension(meta.Depth, dropCount);
        }

        var result = ScratchImage.Initialize(newMeta);
        CopyMipChainData(source, result, dropCount, meta);
        return result;
    }

    private static unsafe void CopyMipChainData(ScratchImage source, ScratchImage destination, int dropCount, in TexMeta sourceMeta)
    {
        var destinationMeta = destination.Meta;
        var arraySize = Math.Max(1, sourceMeta.ArraySize);
        var isCube = sourceMeta.IsCubeMap;
        var isVolume = sourceMeta.Dimension == TexDimension.Tex3D;

        for (var item = 0; item < arraySize; item++)
        {
            for (var mip = 0; mip < destinationMeta.MipLevels; mip++)
            {
                var sourceMip = mip + dropCount;
                var sliceCount = GetSliceCount(sourceMeta, sourceMip, isCube, isVolume);

                for (var slice = 0; slice < sliceCount; slice++)
                {
                    var srcImage = source.GetImage(sourceMip, item, slice);
                    var dstImage = destination.GetImage(mip, item, slice);
                    CopyImage(srcImage, dstImage);
                }
            }
        }
    }

    private static int GetSliceCount(in TexMeta meta, int mip, bool isCube, bool isVolume)
    {
        if (isCube)
        {
            return 6;
        }

        if (isVolume)
        {
            return Math.Max(1, meta.Depth >> mip);
        }

        return 1;
    }

    private static unsafe void CopyImage(in OtterImage source, in OtterImage destination)
    {
        var srcPtr = (byte*)source.Pixels;
        var dstPtr = (byte*)destination.Pixels;
        var bytesToCopy = Math.Min(source.SlicePitch, destination.SlicePitch);
        System.Buffer.MemoryCopy(srcPtr, dstPtr, destination.SlicePitch, bytesToCopy);
    }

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

    private static bool IsScratchReadyForSave(ScratchImage scratch, DXGIFormat sourceFormat)
        => scratch.Meta.Format == ResolveDownscaleSaveTargetFormat(sourceFormat);

    private static bool ShouldTrim(in TexMeta meta, int targetMaxDimension)
    {
        var depth = meta.Dimension == TexDimension.Tex3D ? Math.Max(1, meta.Depth) : 1;
        return ShouldTrimDimensions(meta.Width, meta.Height, depth, targetMaxDimension);
    }

    private static bool ShouldTrimDimensions(int width, int height, int depth, int targetMaxDimension)
    {
        if (width <= targetMaxDimension && height <= targetMaxDimension && depth <= targetMaxDimension)
        {
            return false;
        }

        return true;
    }
}
