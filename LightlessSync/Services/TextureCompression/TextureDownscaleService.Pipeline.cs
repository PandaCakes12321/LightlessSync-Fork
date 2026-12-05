using Microsoft.Extensions.Logging;
using OtterTex;
using LightlessSync.Utils;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private async Task DownscaleInternalAsync(
        string hash,
        string sourcePath,
        string? gamePath,
        TextureMapKind mapKind,
        bool preserveOriginal,
        CancellationToken cancellationToken,
        Xubc7DownscaleOutput? capturedOutput = null,
        PreparedDownloadCompression? prepared = null)
    {
        var queuedSourcePath = sourcePath;
        TexHeaderInfo? headerInfo = null;
        string? destination = null;
        int targetMaxDimension = 0;
        bool onlyDownscaleUncompressed = false;
        bool? isIndexTexture = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _textureCompressionService.EnsureRuntimeTextureBackendsReadyAsync(cancellationToken).ConfigureAwait(false);
            await using var mutationLease = await _assetReadinessService
                .AcquireMutationLeaseAsync(hash, "tex", cancellationToken)
                .ConfigureAwait(false);

            if (!TryResolveLiveSourcePath(hash, sourcePath, out sourcePath))
            {
                _logger.LogDebug(
                    "Skipping downscale for texture {Hash}; source path missing and no live replacement path was found: {Path}",
                    hash,
                    queuedSourcePath);
                return;
            }

            if (!string.Equals(queuedSourcePath, sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogTrace(
                    "Resolved downscale source for texture {Hash}: {QueuedPath} -> {ResolvedPath}",
                    hash,
                    queuedSourcePath,
                    sourcePath);
            }

            var mutableSourcePath = await ManagedAssetPathUtils.ResolveMutableManagedPathAsync(
                    _fileCacheManager,
                    hash,
                    sourcePath,
                    "tex",
                    cancellationToken,
                    attempts: 1)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(mutableSourcePath))
            {
                _logger.LogDebug(
                    "Skipping downscale for texture {Hash}; no mutable cache path resolved from: {Path}",
                    hash,
                    sourcePath);
                return;
            }

            sourcePath = mutableSourcePath;
            if (capturedOutput.HasValue
                && (!TextureDerivedCacheService.TryGetOutputPolicy(hash, sourcePath, _configService.Current.CacheFolder, out var sourcePolicy)
                    || sourcePolicy != capturedOutput.Value.SourcePolicy))
            {
                _logger.LogDebug("Skipping downscale for {Hash}; captured XUBC7 source is no longer available", hash);
                return;
            }

            headerInfo = TryReadTexHeader(sourcePath, out var header)
                ? header
                : (TexHeaderInfo?)null;
            if (headerInfo is { IsSupported2D: false })
            {
                _logger.LogTrace("Skipping texture optimization for {Hash}; texture layout is not supported.", hash);
                return;
            }

            var reuseDestination = Path.Combine(GetDownscaledDirectory(), $"{capturedOutput?.CacheKey ?? hash}.tex");
            if (File.Exists(reuseDestination))
            {
                using var reuseStream = TryOpenValidTexFile(reuseDestination, out var reuseHeader);
                if (reuseStream != null
                    && IsBlockCompressedFormat(reuseHeader.Format)
                    && (string.Equals(sourcePath, reuseDestination, StringComparison.OrdinalIgnoreCase)
                        || (headerInfo is { } sourceHeader
                            && IsCurrentDownscaledTexture(sourceHeader, reuseHeader, mapKind, capturedOutput: capturedOutput))))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    destination = reuseDestination;
                    RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal, outputChanged: false);
                    return;
                }
            }

            if (prepared is { } downloaded && headerInfo is { } downloadedHeader
                && downloaded.Header.Equals(downloadedHeader) && !_suppressedHashes.ContainsKey(hash)
                && CanCompressDownload(downloadedHeader, gamePath, mapKind))
            {
                _logger.LogDebug("Using BC7 output prepared during download for {Hash}", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo,
                    cancellationToken, preserveOriginal, downloaded.Path).ConfigureAwait(false);
                return;
            }

            await using var memoryLease = await _memoryLimiter
                .AcquireAsync(EstimateTextureWorkingSetBytes(sourcePath, headerInfo), cancellationToken)
                .ConfigureAwait(false);
            await using var downscaleLease = await _downscaleLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            var performanceConfig = _playerPerformanceConfigService.Current;
            targetMaxDimension = capturedOutput?.MaxDimension ?? ResolveTargetMaxDimension();
            onlyDownscaleUncompressed = capturedOutput?.UncompressedOnly ?? performanceConfig.OnlyDownscaleUncompressedTextures;

            if (onlyDownscaleUncompressed && !headerInfo.HasValue)
            {
                _logger.LogTrace("Skipping downscale for texture {Hash}; format unknown and only-uncompressed enabled.", hash);
                return;
            }

            destination = Path.Combine(GetDownscaledDirectory(), $"{capturedOutput?.CacheKey ?? hash}.tex");
            if (File.Exists(destination))
            {
                var samePath = string.Equals(sourcePath, destination, StringComparison.OrdinalIgnoreCase);
                var reuse = false;
                using (var reuseStream = TryOpenValidTexFile(destination, out var reuseHeader))
                {
                    if (reuseStream != null
                        && (samePath || (TryReadTexHeader(sourcePath, out var currentSourceHeader)
                            && IsCurrentDownscaledTexture(currentSourceHeader, reuseHeader, mapKind, capturedOutput: capturedOutput))))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal, outputChanged: false);
                        reuse = true;
                    }
                }

                if (reuse)
                {
                    await TryAutoCompressAsync(hash, destination, gamePath, mapKind, null, cancellationToken, preserveOriginal).ConfigureAwait(false);
                    return;
                }

                if (samePath)
                {
                    return;
                }

                if (capturedOutput.HasValue)
                {
                    _downscaledPaths.Remove(capturedOutput.Value.CacheKey);
                    _fileCacheManager.TryDeleteCacheFile(destination);
                }
                else
                {
                    TryClearDownscaledTexture(hash, deleteFile: true);
                }
            }

            if (!(capturedOutput?.EnableDownscale ?? performanceConfig.EnableTextureDownscale))
            {
                _logger.LogTrace("Skipping texture downscale for {Hash}; feature disabled.", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (mapKind == TextureMapKind.Unknown)
            {
                _logger.LogTrace("Skipping downscale for texture {Hash}; texture map kind is unknown.", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                return;
            }

            var indexTexture = IsIndexMap(mapKind);
            isIndexTexture = indexTexture;
            if (!indexTexture)
            {
                if (TryGetDirectMipTrim(headerInfo, targetMaxDimension, onlyDownscaleUncompressed, out var firstMip))
                {
                    var expectedSource = headerInfo!.Value;
                    var copied = await _textureCompressionService.TrySaveMipChainToFileAsync(
                        sourcePath, destination, firstMip,
                        (expectedSource.Width, expectedSource.Height, expectedSource.MipLevels, expectedSource.Format),
                        cancellationToken).ConfigureAwait(false);
                    if (copied.HasValue)
                    {
                        if (copied.Value)
                        {
                            RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal);
                        }
                        else
                        {
                            await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo,
                                cancellationToken, preserveOriginal).ConfigureAwait(false);
                        }
                        return;
                    }
                    headerInfo = null;
                }

                var trimmedScratch = TryCreateTrimmedScratch(
                        hash,
                        sourcePath,
                        targetMaxDimension,
                        onlyDownscaleUncompressed,
                        out var trimSourceFormat,
                        out var restoredMipLevels,
                        headerInfo,
                        cancellationToken);
                if (trimmedScratch != null)
                {
                    using (trimmedScratch)
                    {
                        TextureCompressionTarget? trimCompressionTarget = null;
                        if (trimSourceFormat.IsCompressed() && !trimmedScratch.Meta.Format.IsCompressed()
                            && TryResolveCompressionTarget(headerInfo, trimSourceFormat, out var trimReencodeTarget))
                        {
                            trimCompressionTarget = trimReencodeTarget;
                        }
                        if (await TryFinalizeDownscaledScratchAsync(
                                hash,
                                sourcePath,
                                destination,
                                mapKind,
                                gamePath,
                                preserveOriginal,
                                headerInfo,
                                trimSourceFormat,
                                trimmedScratch,
                                cancellationToken,
                                trimCompressionTarget,
                                preferredCompressionIncludeMipMaps: false,
                                restoredMipLevels).ConfigureAwait(false))
                        {
                            return;
                        }
                    }

                    await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                    return;
                }

                _logger.LogTrace("Skipping downscale for non-index texture {Hash}; no mip reduction required.", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (headerInfo is { } headerValue &&
                headerValue.Width <= targetMaxDimension &&
                headerValue.Height <= targetMaxDimension)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; header dimensions {Width}x{Height} within target.", hash, headerValue.Width, headerValue.Height);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (onlyDownscaleUncompressed && headerInfo.HasValue && IsBlockCompressedFormat(headerInfo.Value.Format))
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; block compressed format {Format}.", hash, headerInfo.Value.Format);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                return;
            }

            var usedTopMipOnlySource = TexFileHelper.TryLoadTopMip(sourcePath, out var topMipScratch);
            using var sourceScratch = usedTopMipOnlySource
                ? topMipScratch!
                : TexFileHelper.Load(sourcePath);
            var sourceFormat = sourceScratch.Meta.Format;
            var width = sourceScratch.Meta.Width;
            var height = sourceScratch.Meta.Height;
            var targetSize = CalculateTargetSize(width, height, targetMaxDimension);
            if (targetSize.width == width && targetSize.height == height)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; already within bounds.", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                return;
            }

            var hasReencodeTarget = TryResolveCompressionTarget(headerInfo, sourceFormat, out var reencodeTarget);
            var cpuDownscaleTelemetry = default(TextureTelemetryData);
            TextureProcessingTelemetry.SetDimensions(
                ref cpuDownscaleTelemetry,
                width,
                height,
                targetSize.width,
                targetSize.height,
                mipLevels: 1,
                DXGIFormat.R8G8B8A8UNorm);
            var downscaleStart = TextureProcessingTelemetry.BeginStage();
            var usedDirectCpuSource = false;
            ScratchImage resizedScratch;
            if (TextureDirectColorHelper.IsDirect32BitFormat(sourceFormat))
            {
                var sourceImage = sourceScratch.GetImage(0, 0, 0);
                resizedScratch = IndexDownscaler.DownscaleToScratch(
                    sourceImage.Pixels,
                    sourceImage.RowPitch,
                    sourceFormat,
                    width,
                    height,
                    targetSize.width,
                    targetSize.height,
                    BlockMultiple);
                usedDirectCpuSource = true;
            }
            else
            {
                using var rgbaScratch = sourceScratch.GetRGBA(out var rgbaInfo).ThrowIfError(rgbaInfo);
                var bytesPerPixel = rgbaInfo.Meta.Format.BitsPerPixel() / 8;
                var requiredLength = checked(width * height * bytesPerPixel);
                var rgbaPixels = rgbaScratch.Pixels.Slice(0, requiredLength);
                resizedScratch = IndexDownscaler.DownscaleToScratch(
                    rgbaPixels,
                    width,
                    height,
                    targetSize.width,
                    targetSize.height,
                    BlockMultiple);
            }

            TextureProcessingTelemetry.EndStage(ref cpuDownscaleTelemetry, TextureTelemetryStage.Downscale, downscaleStart);
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "index downscale", cpuDownscaleTelemetry, sourcePath);
            if (usedDirectCpuSource)
            {
                _logger.LogDebug(
                    "CPU index downscale for {Hash} used direct 32 bit source format {SourceFormat}.",
                    hash,
                    sourceFormat);
            }
            if (usedTopMipOnlySource)
            {
                _logger.LogDebug(
                    "Index downscale for {Hash} loaded only mip 0 before the CPU path.",
                    hash);
            }
            _logger.LogDebug(
                "CPU downscaled index texture {Hash} from {SourceWidth}x{SourceHeight} to {TargetWidth}x{TargetHeight}.",
                hash,
                width,
                height,
                targetSize.width,
                targetSize.height);

            using (resizedScratch)
            {
                if (await TryFinalizeDownscaledScratchAsync(
                        hash,
                        sourcePath,
                        destination,
                        mapKind,
                        gamePath,
                        preserveOriginal,
                        headerInfo,
                        sourceFormat,
                        resizedScratch,
                        cancellationToken,
                        hasReencodeTarget ? reencodeTarget : null,
                        preferredCompressionIncludeMipMaps: true).ConfigureAwait(false))
                {
                    return;
                }

                _logger.LogTrace(
                    "Skipping downscale for index texture {Hash}; failed to finalize output.",
                    hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _fileCacheManager.TryDeleteCacheFile(destination);
            _logger.LogWarning(
                ex,
                "Texture downscale failed for {Hash} ({MapKind}) from {SourcePath} -> {Destination}. TargetMax={TargetMaxDimension}, OnlyUncompressed={OnlyDownscaleUncompressed}, IsIndex={IsIndexTexture}, HeaderFormat={HeaderFormat}",
                hash,
                mapKind,
                sourcePath,
                destination ?? "<unresolved>",
                targetMaxDimension,
                onlyDownscaleUncompressed,
                isIndexTexture,
                headerInfo?.Format);
        }
    }

    internal async Task ReuseDownscaledDestinationAsync(
        string hash,
        string sourcePath,
        string destination,
        TextureMapKind mapKind,
        string? gamePath,
        bool preserveOriginal,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using (var stream = TryOpenValidTexFile(destination, out _))
        {
            if (stream == null)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal, outputChanged: false);
        }

        await TryAutoCompressAsync(hash, destination, gamePath, mapKind, null, cancellationToken, preserveOriginal).ConfigureAwait(false);
    }

    private static long EstimateTextureWorkingSetBytes(string sourcePath, TexHeaderInfo? header)
    {
        long sourceBytes;
        try
        {
            sourceBytes = new FileInfo(sourcePath).Length;
        }
        catch
        {
            sourceBytes = 0;
        }

        return header is { } info
            ? TextureProcessingMemory.EstimateWorkingSetBytes(
                info.Width,
                info.Height,
                Math.Max(1, (int)info.Depth),
                sourceBytes)
            : Math.Clamp(sourceBytes, 1, TextureProcessingMemory.BudgetBytes);
    }
}
