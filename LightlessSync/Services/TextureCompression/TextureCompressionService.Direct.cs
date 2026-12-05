using LightlessSync.Interop.Ipc;
using Microsoft.Extensions.Logging;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    internal async Task<bool> TryCompressTextureFileToFileAsync(
        string inputPath,
        string outputPath,
        TextureCompressionTarget target,
        bool includeMipMaps,
        CancellationToken token,
        bool allowPenumbraMutation = false)
    {
        if (!TryGetDxgiTarget(target, out var targetFormat))
        {
            return false;
        }

        return await TryCompressTextureFileToFileAsync(
                inputPath,
                outputPath,
                targetFormat,
                includeMipMaps,
                token,
                allowPenumbraMutation)
            .ConfigureAwait(false);
    }

    internal async Task<bool> TryCompressTextureFileToFileAsync(
        string inputPath,
        string outputPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token,
        bool allowPenumbraMutation = false)
    {
        token.ThrowIfCancellationRequested();
        await EnsureRuntimeTextureBackendsReadyAsync(token).ConfigureAwait(false);

        if (!_fileCacheManager.CanMutateManagedFilePath(outputPath, allowPenumbraMutation))
        {
            _logger.LogWarning("Refusing direct texture compression outside allowed managed roots: {Path}", outputPath);
            return false;
        }

        if (!string.Equals(Path.GetExtension(inputPath), ".tex", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(outputPath), ".tex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stagingPath = CreateSiblingStagingPath(outputPath, "compress");
        using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(stagingPath);
        using var outputWrite = _fileCacheManager.BeginManagedCacheWrite(outputPath);

        try
        {
            var telemetry = await TryWriteCompressedTextureFileWithCpuAsync(
                    inputPath,
                    stagingPath,
                    targetFormat,
                    includeMipMaps,
                    token)
                .ConfigureAwait(false);
            if (telemetry is null)
            {
                return false;
            }

            await CommitStagedOutputAsync(stagingPath, outputPath, token).ConfigureAwait(false);
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "compress", telemetry.Value, outputPath);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Direct texture conversion failed for {InputPath} -> {OutputPath}.", inputPath, outputPath);
            return false;
        }
        finally
        {
            CleanupStagingFile(stagingPath);
        }
    }

    internal async Task<bool?> TrySaveMipChainToFileAsync(
        string sourcePath, string outputPath, int firstMip,
        (ushort Width, ushort Height, byte MipLevels, Lumina.Data.Files.TexFile.TextureFormat Format) expectedSource,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await EnsureRuntimeTextureBackendsReadyAsync(token).ConfigureAwait(false);
        if (!_fileCacheManager.CanMutateManagedFilePath(outputPath, false)
            || !string.Equals(Path.GetExtension(outputPath), ".tex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stagingPath = CreateSiblingStagingPath(outputPath, "trim");
        using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(stagingPath);
        using var outputWrite = _fileCacheManager.BeginManagedCacheWrite(outputPath);
        try
        {
            var telemetry = default(TextureTelemetryData);
            var saveStart = TextureProcessingTelemetry.BeginStage();
            TexMeta sourceMeta;
            try
            {
                using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!TexFileHelper.TryCopyMipChain(source, stagingPath, firstMip, expectedSource, token, out sourceMeta))
                {
                    return null;
                }
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                return null;
            }
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Save, saveStart);
            TextureProcessingTelemetry.SetDimensions(ref telemetry, sourceMeta.Width, sourceMeta.Height,
                Math.Max(1, sourceMeta.Width >> firstMip), Math.Max(1, sourceMeta.Height >> firstMip),
                sourceMeta.MipLevels - firstMip, sourceMeta.Format);
            if (!IsValidConversionResult(stagingPath))
            {
                throw new InvalidOperationException($"Mip copy produced no valid output for {stagingPath}.");
            }

            await CommitStagedOutputAsync(stagingPath, outputPath, token).ConfigureAwait(false);
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "copy mip chain", telemetry, outputPath);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to copy retained texture mips from {SourcePath} to {OutputPath}.", sourcePath, outputPath);
            return false;
        }
        finally
        {
            CleanupStagingFile(stagingPath);
        }
    }

    internal async Task<bool> TrySaveScratchToFileAsync(
        ScratchImage source,
        string outputPath,
        CancellationToken token,
        bool allowPenumbraMutation = false)
    {
        token.ThrowIfCancellationRequested();
        await EnsureRuntimeTextureBackendsReadyAsync(token).ConfigureAwait(false);

        if (!_fileCacheManager.CanMutateManagedFilePath(outputPath, allowPenumbraMutation))
        {
            _logger.LogWarning("Refusing scratch save outside allowed managed roots: {Path}", outputPath);
            return false;
        }

        if (!string.Equals(Path.GetExtension(outputPath), ".tex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stagingPath = CreateSiblingStagingPath(outputPath, "save");
        using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(stagingPath);
        using var outputWrite = _fileCacheManager.BeginManagedCacheWrite(outputPath);

        try
        {
            var telemetry = default(TextureTelemetryData);
            TextureProcessingTelemetry.SetDimensions(
                ref telemetry,
                source.Meta.Width,
                source.Meta.Height,
                source.Meta.Width,
                source.Meta.Height,
                source.Meta.MipLevels,
                source.Meta.Format);

            var saveStart = TextureProcessingTelemetry.BeginStage();
            TexFileHelper.Save(stagingPath, source);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Save, saveStart);

            if (!IsValidConversionResult(stagingPath))
            {
                throw new InvalidOperationException($"Scratch save produced no output for {stagingPath}.");
            }

            await CommitStagedOutputAsync(stagingPath, outputPath, token).ConfigureAwait(false);
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "save scratch", telemetry, outputPath);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save scratch texture to {Path}.", outputPath);
            return false;
        }
        finally
        {
            CleanupStagingFile(stagingPath);
        }
    }

    private async Task<TextureTelemetryData?> TryWriteCompressedTextureFileWithCpuAsync(
        string inputPath,
        string stagingPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token)
    {
        try
        {
            var telemetry = await Task.Run(
                    () => CompressAndSaveAsync(inputPath, stagingPath, targetFormat, includeMipMaps, token),
                    token)
                .ConfigureAwait(false);

            if (!IsValidConversionResult(stagingPath))
            {
                throw new InvalidOperationException($"CPU conversion produced no output for {stagingPath}.");
            }

            return telemetry;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CPU texture conversion failed for {Path}.", inputPath);
            return null;
        }
    }

    private static string CreateSiblingStagingPath(string filePath, string label)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".tmp";
        }

        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(filePath);
        return Path.Combine(directory ?? string.Empty, $"{fileNameWithoutExtension}.{label}.{Guid.NewGuid():N}{extension}");
    }

    private static async Task CommitStagedOutputAsync(string stagingPath, string destinationPath, CancellationToken token)
    {
        if (!File.Exists(stagingPath))
        {
            throw new FileNotFoundException($"Cannot commit missing staged texture {stagingPath}.", stagingPath);
        }

        await WaitForAccessAsync(destinationPath, token).ConfigureAwait(false);

        var destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        token.ThrowIfCancellationRequested();
        File.Move(stagingPath, destinationPath, overwrite: true);
    }

    internal async Task<bool> CommitPreparedBc7Async(string stagingPath, string destinationPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_fileCacheManager.CanMutateCacheFilePath(stagingPath)
            || !_fileCacheManager.CanMutateCacheFilePath(destinationPath)
            || !TexFileHelper.IsValidBc7TexFile(stagingPath))
            return false;
        using var outputWrite = _fileCacheManager.BeginManagedCacheWrite(destinationPath);
        await CommitStagedOutputAsync(stagingPath, destinationPath, token).ConfigureAwait(false);
        return true;
    }
}
