using LightlessSync.FileCache;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    internal Task<bool> TryCompressTextureFileToFileAsync(
        string inputPath,
        string outputPath,
        TextureCompressionTarget target,
        bool includeMipMaps,
        CancellationToken token)
        => TryGetDxgiTarget(target, out var targetFormat)
            ? TryCompressTextureFileToFileAsync(inputPath, outputPath, targetFormat, includeMipMaps, token)
            : Task.FromResult(false);

    private async Task<bool> TryCompressTextureFileToFileAsync(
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
            var telemetry = await Task.Run(async () =>
            {
                bool inPlace = CachePathUtils.LocalPathComparer.Equals(inputPath, outputPath);
                FileShare share = inPlace || targetFormat is DXGIFormat.BC7UNorm ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete;
                if (inPlace)
                    share |= FileShare.Delete;

                long openStart = TextureProcessingTelemetry.BeginStage();
                using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, share);
                FileGenerationSnapshot? generation = inPlace ? FileGenerationSnapshot.Read(input.SafeFileHandle) : null;
                long openTicks = TextureProcessingTelemetry.GetElapsedTicks(openStart);
                var result = await CompressAndSaveAsync(input, stagingPath, targetFormat, includeMipMaps, inPlace, token)
                    .ConfigureAwait(false);
                TextureProcessingTelemetry.AddTicks(ref result, TextureTelemetryStage.Load, openTicks);

                await CommitConversionOutputAsync(stagingPath, outputPath, token, generation).ConfigureAwait(false);
                return result;
            }, token).ConfigureAwait(false);

            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "compress", telemetry, outputPath);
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

            await CommitConversionOutputAsync(stagingPath, outputPath, token).ConfigureAwait(false);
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

    private async Task CommitStagedOutputAsync(string stagingPath, string destinationPath, CancellationToken token,
        FileGenerationSnapshot? expectedDestination = null)
    {
        var backupPath = await CachePathUtils.ReplaceStagedFileAsync(stagingPath, destinationPath, 10,
            TimeSpan.FromMilliseconds(200), token, clearReadOnly: true, expectedDestination,
            validateStage: expectedDestination.HasValue ? TexFileHelper.IsValidTexFile : null).ConfigureAwait(false);
        if (backupPath is not null)
            _logger.LogWarning("Texture conversion published {Path}. The original remains at {BackupPath}.", destinationPath, backupPath);
    }

    private Task CommitConversionOutputAsync(string stagingPath, string destinationPath, CancellationToken token,
        FileGenerationSnapshot? expectedDestination = null)
    {
        if (!expectedDestination.HasValue && !IsValidConversionResult(stagingPath))
            throw new InvalidOperationException($"Texture conversion produced invalid output at {stagingPath}.");

        return CommitStagedOutputAsync(stagingPath, destinationPath, token, expectedDestination);
    }

    internal async Task<bool> CommitPreparedBc7Async(string stagingPath, string destinationPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_fileCacheManager.CanMutateCacheFilePath(stagingPath)
            || !_fileCacheManager.CanMutateCacheFilePath(destinationPath)
            || !TexFileHelper.IsValidBc7TexFile(stagingPath))
            return false;
        using var outputWrite = _fileCacheManager.BeginManagedCacheWrite(destinationPath);
        if (Path.GetDirectoryName(destinationPath) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        await CommitStagedOutputAsync(stagingPath, destinationPath, token).ConfigureAwait(false);
        return true;
    }
}
