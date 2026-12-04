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

            var mutableSourcePath = ResolveManagedTexturePath(hash, sourcePath, cancellationToken);
            if (string.IsNullOrWhiteSpace(mutableSourcePath))
            {
                _logger.LogDebug(
                    "Skipping downscale for texture {Hash}; no mutable cache path resolved from: {Path}",
                    hash,
                    sourcePath);
                return;
            }

            sourcePath = mutableSourcePath;
            bool preserved = capturedOutput is { SourcePolicy.PreserveFormat: true };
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
                    if (!preserved)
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
                if (!preserved)
                    await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (mapKind == TextureMapKind.Unknown)
            {
                _logger.LogTrace("Skipping downscale for texture {Hash}; texture map kind is unknown.", hash);
                if (!preserved)
                    await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
                return;
            }

            var indexTexture = IsIndexMap(mapKind);
            isIndexTexture = indexTexture;
            int firstMip;
            if (preserved)
                firstMip = headerInfo is { } authored ? SelectAuthoredMip(capturedOutput!.Value, authored) : 0;
            else if (indexTexture || !TryGetDirectMipTrim(headerInfo, targetMaxDimension, onlyDownscaleUncompressed, out firstMip))
                firstMip = 0;

            if (firstMip > 0)
            {
                var expectedSource = headerInfo!.Value;
                var copied = await _textureCompressionService.TrySaveMipChainToFileAsync(
                    sourcePath, destination, firstMip,
                    (expectedSource.Width, expectedSource.Height, expectedSource.MipLevels, expectedSource.Format),
                    cancellationToken).ConfigureAwait(false);
                if (copied == true)
                {
                    RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal);
                    return;
                }
                if (preserved)
                    return;
                if (copied == false)
                {
                    await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo,
                        cancellationToken, preserveOriginal).ConfigureAwait(false);
                    return;
                }
                headerInfo = null;
            }

            if (preserved)
                return;
            if (!indexTexture)
            {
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

            var (resized, sourceMeta, downscaleTicks) = ResizeIndexTexture(sourcePath, targetMaxDimension, cancellationToken);
            using (resized)
            {
                if (resized is null)
                {
                    _logger.LogTrace("Skipping downscale for index texture {Hash}; already within bounds.", hash);
                }
                else
                {
                    var target = resized.Meta;
                    var telemetry = new TextureTelemetryData { DownscaleTicks = downscaleTicks };
                    TextureProcessingTelemetry.SetDimensions(ref telemetry, sourceMeta.Width, sourceMeta.Height,
                        target.Width, target.Height, target.MipLevels, target.Format);
                    TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "index downscale", telemetry, sourcePath);
                    _logger.LogDebug(
                        "CPU downscaled index texture {Hash} from {SourceWidth}x{SourceHeight} {SourceFormat} ({SourceMipCount} loaded mips) to {TargetWidth}x{TargetHeight}.",
                        hash, sourceMeta.Width, sourceMeta.Height, sourceMeta.Format, sourceMeta.MipLevels, target.Width, target.Height);

                    var reencode = TryResolveCompressionTarget(headerInfo, sourceMeta.Format, out var reencodeTarget)
                        ? reencodeTarget : (TextureCompressionTarget?)null;
                    if (await TryFinalizeDownscaledScratchAsync(
                            hash, sourcePath, destination, mapKind, gamePath, preserveOriginal, headerInfo, sourceMeta.Format,
                            resized, cancellationToken, reencode).ConfigureAwait(false))
                    {
                        return;
                    }

                    _logger.LogTrace("Skipping downscale for index texture {Hash}; failed to finalize output.", hash);
                }
            }

            await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal).ConfigureAwait(false);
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

    private static (ScratchImage? Image, TexMeta Source, long DownscaleTicks) ResizeIndexTexture(
        string sourcePath, int targetMaxDimension, CancellationToken token)
    {
        using var source = TexFileHelper.Load(sourcePath, topMipOnly: true);
        var metadata = source.Meta;
        var target = CalculateTargetSize(metadata.Width, metadata.Height, targetMaxDimension);
        if (target == (metadata.Width, metadata.Height))
            return (null, metadata, 0);

        long started = TextureProcessingTelemetry.BeginStage();
        var output = IndexDownscaler.DownscaleToScratch(source, target, BlockMultiple, token);
        return (output, metadata, TextureProcessingTelemetry.GetElapsedTicks(started));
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
