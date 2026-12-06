using Microsoft.Extensions.Logging;
using OtterTex;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private enum MipCopyFallback
    {
        None,
        Rebuild,
        CompressSource,
    }

    private async Task<bool> DownscaleInternalAsync(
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
        string outputFileName = (capturedOutput?.CacheKey ?? hash) + ".tex";
        TexHeaderInfo? headerInfo = null;
        string? destination = null;
        int targetMaxDimension = 0;
        bool onlyDownscaleUncompressed = false;
        bool? isIndexTexture = null;
        bool preserved = capturedOutput is { SourcePolicy.PreserveFormat: true };
        var copyFallback = MipCopyFallback.None;

        Task<bool> AutoCompressSourceAsync()
            => TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, preserveOriginal);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var mutationLease = await _assetReadinessService
                .AcquireMutationLeaseAsync(hash, "tex", cancellationToken)
                .ConfigureAwait(false);

            if (!TryResolveLiveSourcePath(hash, sourcePath, out sourcePath))
            {
                _logger.LogDebug(
                    "Skipping downscale for texture {Hash}; source path missing and no live replacement path was found: {Path}",
                    hash,
                    queuedSourcePath);
                return false;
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
                return false;
            }

            sourcePath = mutableSourcePath;
            if (capturedOutput.HasValue
                && (!TextureDerivedCacheService.TryGetOutputPolicy(hash, sourcePath, _configService.Current.CacheFolder, out var sourcePolicy)
                    || sourcePolicy != capturedOutput.Value.SourcePolicy))
            {
                _logger.LogDebug("Skipping downscale for {Hash}; captured XUBC7 source is no longer available", hash);
                return false;
            }

            headerInfo = TryReadTexHeader(sourcePath, out var header)
                ? header
                : (TexHeaderInfo?)null;
            if (headerInfo is { IsSupported2D: false })
            {
                _logger.LogTrace("Skipping texture optimization for {Hash}; texture layout is not supported.", hash);
                return false;
            }

            var reuseDestination = Path.Combine(GetDownscaledDirectory(), outputFileName);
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
                    return false;
                }
            }

            if (prepared is { } downloaded && headerInfo is { } downloadedHeader
                && downloaded.Header.Equals(downloadedHeader) && !_suppressedHashes.ContainsKey(hash)
                && CanCompressDownload(downloadedHeader, gamePath, mapKind))
            {
                _logger.LogDebug("Using BC7 output prepared during download for {Hash}", hash);
                return await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo,
                    cancellationToken, preserveOriginal, downloaded.Path).ConfigureAwait(false);
            }

            bool useScratch = !preserved && GetRetainedMip(CapturePolicy()) == 0;
            bool? result = await OptimizeWithBudgetAsync(useScratch).ConfigureAwait(false);
            return result ?? (await OptimizeWithBudgetAsync(useScratch: true).ConfigureAwait(false) == true);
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
            return false;
        }

        (bool Enabled, int MaxDimension, bool UncompressedOnly) CapturePolicy()
        {
            var config = _playerPerformanceConfigService.Current;
            return (capturedOutput?.EnableDownscale ?? config.EnableTextureDownscale,
                capturedOutput?.MaxDimension ?? ResolveTargetMaxDimension(),
                capturedOutput?.UncompressedOnly ?? config.OnlyDownscaleUncompressedTextures);
        }

        int GetRetainedMip((bool Enabled, int MaxDimension, bool UncompressedOnly) policy)
        {
            if (!policy.Enabled || mapKind == TextureMapKind.Unknown || headerInfo is not { } expected)
                return 0;
            if (capturedOutput is { SourcePolicy.PreserveFormat: true } authored)
                return SelectAuthoredMip(authored, expected);
            return !IsIndexMap(mapKind) && TryGetDirectMipTrim(expected, policy.MaxDimension, policy.UncompressedOnly, out int mip)
                ? mip : 0;
        }

        void ClearObsoleteDestination(string path)
        {
            if (capturedOutput is { } output)
            {
                _downscaledPaths.Remove(output.CacheKey);
                _fileCacheManager.TryDeleteCacheFile(path);
            }
            else
            {
                TryClearDownscaledTexture(hash, deleteFile: true);
            }
        }

        // A null result requests scratch memory after this copy slot has been released.
        async Task<bool?> OptimizeWithBudgetAsync(bool useScratch)
        {
            if (useScratch)
                await _textureCompressionService.EnsureRuntimeTextureBackendsReadyAsync(cancellationToken).ConfigureAwait(false);
            await using var memoryLease = useScratch
                ? await _memoryLimiter.AcquireAsync(EstimateTextureWorkingSetBytes(sourcePath, headerInfo), cancellationToken).ConfigureAwait(false)
                : null;
            await using var downscaleLease = await _downscaleLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            var policy = CapturePolicy();
            targetMaxDimension = policy.MaxDimension;
            onlyDownscaleUncompressed = policy.UncompressedOnly;

            if (onlyDownscaleUncompressed && !headerInfo.HasValue)
            {
                _logger.LogTrace("Skipping downscale for texture {Hash}; format unknown and only-uncompressed enabled.", hash);
                return false;
            }

            int firstMip = copyFallback == MipCopyFallback.None ? GetRetainedMip(policy) : 0;
            if (!useScratch && !preserved && firstMip == 0)
                return null;

            string outputPath = Path.Combine(GetDownscaledDirectory(), outputFileName);
            if (File.Exists(outputPath))
            {
                var samePath = string.Equals(sourcePath, outputPath, StringComparison.OrdinalIgnoreCase);
                var reuse = false;
                using (var reuseStream = TryOpenValidTexFile(outputPath, out var reuseHeader))
                {
                    if (reuseStream != null
                        && (samePath || (TryReadTexHeader(sourcePath, out var currentSourceHeader)
                            && IsCurrentDownscaledTexture(currentSourceHeader, reuseHeader, mapKind, capturedOutput: capturedOutput))))
                    {
                        if (!useScratch && !preserved && !IsBlockCompressedFormat(reuseHeader.Format))
                            return null;
                        cancellationToken.ThrowIfCancellationRequested();
                        RegisterDownscaledTexture(hash, sourcePath, outputPath, preserveOriginal, outputChanged: false);
                        reuse = true;
                    }
                }

                if (reuse)
                {
                    return useScratch && await TryAutoCompressAsync(hash, outputPath, gamePath, mapKind, null,
                        cancellationToken, preserveOriginal).ConfigureAwait(false);
                }

                if (samePath)
                {
                    return false;
                }

                if (firstMip == 0)
                    ClearObsoleteDestination(outputPath);
            }

            if (!policy.Enabled)
            {
                _logger.LogTrace("Skipping texture downscale for {Hash}; feature disabled.", hash);
                return !preserved && await AutoCompressSourceAsync().ConfigureAwait(false);
            }

            if (mapKind == TextureMapKind.Unknown)
            {
                _logger.LogTrace("Skipping downscale for texture {Hash}; texture map kind is unknown.", hash);
                return !preserved && await AutoCompressSourceAsync().ConfigureAwait(false);
            }

            var indexTexture = IsIndexMap(mapKind);
            isIndexTexture = indexTexture;
            if (firstMip > 0)
            {
                var expectedSource = headerInfo!.Value;
                var copied = await _textureCompressionService.TrySaveMipChainToFileAsync(
                    sourcePath, outputPath, firstMip,
                    (expectedSource.Width, expectedSource.Height, expectedSource.MipLevels, expectedSource.Format),
                    cancellationToken).ConfigureAwait(false);
                if (copied == true)
                {
                    RegisterDownscaledTexture(hash, sourcePath, outputPath, preserveOriginal);
                    return true;
                }
                if (preserved)
                    return false;

                copyFallback = copied == false ? MipCopyFallback.CompressSource : MipCopyFallback.Rebuild;
                if (!useScratch)
                    return null;
                if (File.Exists(outputPath))
                    ClearObsoleteDestination(outputPath);
            }

            if (preserved)
                return false;
            if (copyFallback == MipCopyFallback.CompressSource)
                return await AutoCompressSourceAsync().ConfigureAwait(false);
            if (copyFallback == MipCopyFallback.Rebuild)
                headerInfo = null;

            destination = outputPath;
            if (!indexTexture)
            {
                if (TryCreateTrimmedScratch(hash, sourcePath, targetMaxDimension, onlyDownscaleUncompressed,
                        headerInfo, cancellationToken) is { } trimmed)
                {
                    using (trimmed.Image)
                    {
                        if (await TryFinalizeDownscaledScratchAsync(
                                hash, sourcePath, destination, mapKind, gamePath, preserveOriginal, headerInfo, trimmed.SourceFormat,
                                trimmed.Image, cancellationToken, trimmed.RestoredMipLevels).ConfigureAwait(false))
                        {
                            return true;
                        }
                    }
                }
                else
                {
                    _logger.LogTrace("Skipping downscale for non-index texture {Hash}; no mip reduction required.", hash);
                }

                return await AutoCompressSourceAsync().ConfigureAwait(false);
            }

            if (headerInfo is { } headerValue &&
                headerValue.Width <= targetMaxDimension &&
                headerValue.Height <= targetMaxDimension)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; header dimensions {Width}x{Height} within target.", hash, headerValue.Width, headerValue.Height);
                return await AutoCompressSourceAsync().ConfigureAwait(false);
            }

            if (onlyDownscaleUncompressed && headerInfo.HasValue && IsBlockCompressedFormat(headerInfo.Value.Format))
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; block compressed format {Format}.", hash, headerInfo.Value.Format);
                return await AutoCompressSourceAsync().ConfigureAwait(false);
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

                    if (await TryFinalizeDownscaledScratchAsync(
                            hash, sourcePath, destination, mapKind, gamePath, preserveOriginal, headerInfo, sourceMeta.Format,
                            resized, cancellationToken).ConfigureAwait(false))
                    {
                        return true;
                    }

                    _logger.LogTrace("Skipping downscale for index texture {Hash}; failed to finalize output.", hash);
                }
            }

            return await AutoCompressSourceAsync().ConfigureAwait(false);
        }
    }

    private static (ScratchImage? Image, TexMeta Source, long DownscaleTicks) ResizeIndexTexture(
        string sourcePath, int targetMaxDimension, CancellationToken token)
    {
        using var source = TexFileHelper.Load(sourcePath, topMipOnly: true);
        var metadata = source.Meta;
        var target = TextureMipSelection.CalculateTargetSize(metadata.Width, metadata.Height, targetMaxDimension);
        if (target == (metadata.Width, metadata.Height))
            return (null, metadata, 0);

        long started = TextureProcessingTelemetry.BeginStage();
        var output = IndexDownscaler.DownscaleToScratch(source, target, BlockMultiple, token);
        return (output, metadata, TextureProcessingTelemetry.GetElapsedTicks(started));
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
