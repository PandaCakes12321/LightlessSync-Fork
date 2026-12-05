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

            if (!IsValidConversionResult(stagingPath))
            {
                throw new InvalidOperationException($"CPU scratch conversion produced no output for {stagingPath}.");
            }

            await CommitStagedOutputAsync(stagingPath, outputPath, token).ConfigureAwait(false);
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
        string inputPath,
        string outputPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var loadStart = TextureProcessingTelemetry.BeginStage();
        using var source = TexFileHelper.Load(inputPath);
        var loadTicks = TextureProcessingTelemetry.GetElapsedTicks(loadStart);
        var telemetry = await CompressAndSaveAsync(source, outputPath, targetFormat, includeMipMaps, token).ConfigureAwait(false);
        TextureProcessingTelemetry.AddTicks(ref telemetry, TextureTelemetryStage.Load, loadTicks);
        return telemetry;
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

        using var compressionInput = PrepareCompressionInput(source, ref telemetry, preparationMipLevels, token);
        var preparedSource = compressionInput.Input;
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
                && requestedMipLevels != preparedSource.Meta.MipLevels
                && TryEncodeBc7MipChainWithBc7f(
                    preparedSource,
                    requestedMipLevels,
                    FilterFlags.ForceNonWIC | FilterFlags.SeparateAlpha,
                    token,
                    ref telemetry) is { } streamed)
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
                if (TryEncodeBc7WithBc7f(input, token, ref telemetry) is { } bc7)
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

    private const int MaxAccessRetries = 10;
    private static readonly TimeSpan AccessRetryDelay = TimeSpan.FromMilliseconds(200);

    private static async Task WaitForAccessAsync(string filePath, CancellationToken token)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            File.SetAttributes(filePath, FileAttributes.Normal);
        }
        catch
        {
            // ignore attribute changes here
        }

        Exception? lastException = null;
        for (var attempt = 0; attempt < MaxAccessRetries; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None);
                return;
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                lastException = ex;
            }

            if (attempt >= MaxAccessRetries - 1)
            {
                continue;
            }

            await Task.Delay(AccessRetryDelay, token).ConfigureAwait(false);
        }

        if (lastException != null)
        {
            throw lastException;
        }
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
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists || fileInfo.Length <= 0)
            {
                return false;
            }

            return !string.Equals(fileInfo.Extension, ".tex", StringComparison.OrdinalIgnoreCase)
                || TexFileHelper.IsValidTexFile(path);
        }
        catch
        {
            return false;
        }
    }
}
