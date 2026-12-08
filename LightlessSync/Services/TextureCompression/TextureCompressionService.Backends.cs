using LightlessSync.Interop.Ipc;
using Microsoft.Extensions.Logging;
using OtterTex;
using System.Numerics;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    internal async Task<bool> TryCompressScratchToFileAsync(
        ScratchImage source,
        string outputPath,
        TextureCompressionTarget target,
        bool includeMipMaps,
        CancellationToken token,
        int? restoredMipLevels = null)
    {
        token.ThrowIfCancellationRequested();
        await EnsureRuntimeTextureBackendsReadyAsync(token).ConfigureAwait(false);
        if (!_fileCacheManager.CanMutateCacheFilePath(outputPath))
        {
            _logger.LogWarning("Refusing scratch texture compression outside managed cache roots: {Path}", outputPath);
            return false;
        }

        if (!TryGetDxgiTarget(target, out var targetFormat))
        {
            return false;
        }

        var stagingPath = CreateSiblingStagingPath(outputPath, "compress");
        using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(stagingPath);
        using var outputWrite = _fileCacheManager.BeginManagedCacheWrite(outputPath);

        try
        {
            var telemetry = await Task.Run(
                    () => CompressAndSaveAsync(source, stagingPath, targetFormat, includeMipMaps, token, restoredMipLevels),
                    token)
                .ConfigureAwait(false);

            await CommitConversionOutputAsync(stagingPath, outputPath, token).ConfigureAwait(false);
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "compress scratch", telemetry, outputPath);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CPU scratch texture compression failed for {Path}.", outputPath);
            return false;
        }
        finally
        {
            CleanupStagingFile(stagingPath);
        }
    }

    private async Task<TextureTelemetryData> CompressAndSaveAsync(
        FileStream input,
        string outputPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        bool inPlace,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var loadStart = TextureProcessingTelemetry.BeginStage();
        ScratchImage source;
        using (inPlace ? null : input)
        {
            var layout = TexFileHelper.ReadLayout(input);
            if (targetFormat is DXGIFormat.BC7UNorm
                && layout.MipCount > 1 && (!includeMipMaps || layout.MipCount == CalculateRequestedMipLevels(layout.Meta.Width, layout.Meta.Height))
                && TextureCompressionCapabilities.SupportsBlockCompressedDimensions(layout.Meta.Width, layout.Meta.Height)
                && TextureDirectColorHelper.TryGetDirect32BitLayout(layout.Meta.Format, out var sourceLayout))
            {
                var streamed = default(TextureTelemetryData);
                TextureProcessingTelemetry.EndStage(ref streamed, TextureTelemetryStage.Load, loadStart);
                bool written;
                await using (await AcquireEncodingAsync(token).ConfigureAwait(false))
                    written = _bc7fEncoder.TryWriteAuthoredMips(input, layout, sourceLayout, outputPath, token, ref streamed);
                if (written)
                {
                    _logger.LogDebug("CPU BC7 compression for {Path} used bc7f.", outputPath);
                    return streamed;
                }
            }

            source = TexFileHelper.Load(input, layout);
        }

        using (source)
        {
            var loadTicks = TextureProcessingTelemetry.GetElapsedTicks(loadStart);
            var telemetry = await CompressAndSaveAsync(source, outputPath, targetFormat, includeMipMaps, token).ConfigureAwait(false);
            TextureProcessingTelemetry.AddTicks(ref telemetry, TextureTelemetryStage.Load, loadTicks);
            return telemetry;
        }
    }

    private async Task<TextureTelemetryData> CompressAndSaveAsync(
        ScratchImage source,
        string outputPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token,
        int? restoredMipLevels = null)
    {
        token.ThrowIfCancellationRequested();
        var telemetry = default(TextureTelemetryData);
        ScratchImage compressed;
        await using (var encoding = await AcquireEncodingAsync(token).ConfigureAwait(false))
        {
            compressed = EncodeTexture(source, targetFormat, includeMipMaps, token, restoredMipLevels, ref telemetry);
        }

        using (compressed)
        {
            token.ThrowIfCancellationRequested();
            var saveStart = TextureProcessingTelemetry.BeginStage();
            TexFileHelper.Save(outputPath, compressed);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Save, saveStart);
        }

        if (targetFormat is DXGIFormat.BC7UNorm)
        {
            _logger.LogDebug("CPU BC7 compression for {Path} used bc7f.", outputPath);
        }
        return telemetry;
    }

    private ScratchImage EncodeTexture(
        ScratchImage source,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token,
        int? restoredMipLevels,
        ref TextureTelemetryData telemetry)
    {
        token.ThrowIfCancellationRequested();
        var preparationMipLevels = restoredMipLevels;
        if (targetFormat is DXGIFormat.BC7UNorm && includeMipMaps && restoredMipLevels is > 1
            && source.Meta.Format is DXGIFormat.B4G4R4A4UNorm or DXGIFormat.B5G5R5A1UNorm)
        {
            var fullMipLevels = CalculateRequestedMipLevels(source.Meta.Width, source.Meta.Height);
            if (restoredMipLevels.Value < fullMipLevels && source.Meta.MipLevels < fullMipLevels)
            {
                preparationMipLevels = null;
            }
        }

        using var convertedSource = ConvertCompressionInput(source, ref telemetry, preparationMipLevels, token);
        var preparedSource = convertedSource ?? source;
        var sourceMeta = preparedSource.Meta;
        if (targetFormat.IsCompressed()
            && !TextureCompressionCapabilities.SupportsBlockCompressedDimensions(sourceMeta.Width, sourceMeta.Height))
        {
            throw new InvalidOperationException(
                $"Cannot create a block compressed texture from {sourceMeta.Width}x{sourceMeta.Height}; top level dimensions must be multiples of 4.");
        }

        TextureProcessingTelemetry.SetDimensions(
            ref telemetry,
            sourceMeta.Width,
            sourceMeta.Height,
            sourceMeta.Width,
            sourceMeta.Height,
            sourceMeta.MipLevels,
            targetFormat);

        ScratchImage? mipChain = null;
        try
        {
            var requestedMipLevels = includeMipMaps
                ? CalculateRequestedMipLevels(sourceMeta.Width, sourceMeta.Height)
                : restoredMipLevels ?? sourceMeta.MipLevels;
            var restoreMipChain = restoredMipLevels.HasValue
                && (!includeMipMaps || requestedMipLevels == restoredMipLevels.Value);
            var materializeRestoredChain = restoreMipChain
                && (sourceMeta.Width != sourceMeta.Height || !BitOperations.IsPow2(sourceMeta.Width));
            if (targetFormat is DXGIFormat.BC7UNorm
                && !materializeRestoredChain
                && requestedMipLevels != sourceMeta.MipLevels
                && _bc7fEncoder.TryEncode(preparedSource, token, ref telemetry,
                    (requestedMipLevels, FilterFlags.ForceNonWIC | FilterFlags.SeparateAlpha)) is { } streamed)
            {
                telemetry.MipLevels = requestedMipLevels;
                return streamed;
            }

            var mipStart = TextureProcessingTelemetry.BeginStage();
            mipChain = CreateCompressionMipChain(preparedSource, requestedMipLevels, restoreMipChain, token);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.MipGeneration, mipStart);
            var input = mipChain ?? preparedSource;
            telemetry.MipLevels = input.Meta.MipLevels;
            if (targetFormat is DXGIFormat.BC7UNorm)
            {
                if (_bc7fEncoder.TryEncode(input, token, ref telemetry) is { } bc7)
                {
                    return bc7;
                }

                throw new InvalidOperationException("bc7f could not encode the BC7 texture.");
            }

            var compressStart = TextureProcessingTelemetry.BeginStage();
            var compressed = input.Compress(targetFormat, CompressFlags.Parallel);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Compress, compressStart);
            return compressed;
        }
        finally
        {
            mipChain?.Dispose();
        }
    }

    private ScratchImage? CreateCompressionMipChain(
        ScratchImage input,
        int requestedMipLevels,
        bool forceNonWic,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (requestedMipLevels <= 1 || input.Meta.MipLevels == requestedMipLevels)
        {
            return null;
        }

        var flags = (forceNonWic || _isWine ? FilterFlags.ForceNonWIC : 0) | FilterFlags.SeparateAlpha;
        var ec = input.GenerateMipMaps(out var mipChain, requestedMipLevels, flags);
        if (ec != ErrorCode.Ok)
        {
            mipChain.Dispose();
            throw new InvalidOperationException(
                $"Could not create {requestedMipLevels} mip maps from {input.Meta.MipLevels} with flags [{flags}]: {ec}");
        }

        return mipChain;
    }

    private static int CalculateRequestedMipLevels(int width, int height)
    {
        var maxDimension = Math.Max(1, Math.Max(width, height));
        return Math.Min(MaxTexMipLevels, 1 + BitOperations.Log2((uint)maxDimension));
    }

    private async Task CopyDuplicateTargetsAsync(TextureConversionJob job, bool allowPenumbraMutation, CancellationToken token)
    {
        if (job.DuplicateTargets is not { Count: > 0 } targets)
            return;

        foreach (var duplicate in targets)
        {
            token.ThrowIfCancellationRequested();
            if (!_fileCacheManager.CanMutateManagedFilePath(duplicate, allowPenumbraMutation))
            {
                _logger.LogWarning("Skipping duplicate texture target outside allowed managed roots {Duplicate} for {Path}", duplicate, job.OutputFile);
                continue;
            }

            string stagingPath = string.Empty;
            try
            {
                stagingPath = CreateSiblingStagingPath(duplicate, "copy");
                using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(stagingPath);
                using var cacheWrite = _fileCacheManager.BeginManagedCacheWrite(duplicate);
                File.Copy(job.OutputFile, stagingPath);
                await CommitStagedOutputAsync(stagingPath, duplicate, token).ConfigureAwait(false);
                _fileCacheManager.RefreshConvertedFile(duplicate, allowPenumbraMutation);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to copy duplicate {Duplicate}", duplicate);
            }
            finally
            {
                CleanupStagingFile(stagingPath);
            }
        }
    }

    private static bool TryGetDxgiTarget(TextureCompressionTarget target, out DXGIFormat format)
    {
        format = target switch
        {
            TextureCompressionTarget.BC1 => DXGIFormat.BC1UNorm,
            TextureCompressionTarget.BC3 => DXGIFormat.BC3UNorm,
            TextureCompressionTarget.BC4 => DXGIFormat.BC4UNorm,
            TextureCompressionTarget.BC5 => DXGIFormat.BC5UNorm,
            TextureCompressionTarget.BC7 => DXGIFormat.BC7UNorm,
            _ => DXGIFormat.Unknown,
        };

        return format != DXGIFormat.Unknown;
    }

    private static bool IsSharingViolation(IOException ex) =>
        ex.HResult == unchecked((int)0x80070020);

    private static void CleanupStagingFile(string stagingPath)
    {
        if (string.IsNullOrEmpty(stagingPath))
        {
            return;
        }

        try
        {
            if (File.Exists(stagingPath))
            {
                File.Delete(stagingPath);
            }
        }
        catch
        {
            // avoid killing successful conversions on cleanup failure
        }
    }

    private static bool IsValidConversionResult(string path)
    {
        try
        {
            return Path.GetExtension(path.AsSpan()).Equals(".tex", StringComparison.OrdinalIgnoreCase)
                ? TexFileHelper.IsValidTexFile(path)
                : new FileInfo(path).Length > 0;
        }
        catch
        {
            return false;
        }
    }
}
