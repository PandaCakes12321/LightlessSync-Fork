using LightlessSync.Interop.Ipc;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    public async Task ConvertTexturesAsync(
        IReadOnlyList<TextureCompressionRequest> requests,
        IProgress<TextureConversionProgress>? progress,
        CancellationToken token,
        bool requestRedraw = true,
        bool includeMipMaps = true,
        bool allowPenumbraMutation = false)
    {
        if (requests.Count == 0)
        {
            return;
        }

        var total = requests.Count;
        var convertedAny = false;

        for (int index = 0; index < total; index++)
        {
            token.ThrowIfCancellationRequested();
            if (!TrySanitizeRequestForMutation(requests[index], allowPenumbraMutation, out var request))
                continue;

            string path = request.PrimaryFilePath;
            if (!TextureCompressionCapabilities.TryGetPenumbraTarget(request.Target, path, out var textureType)
                || !TryGetDxgiTarget(request.Target, out var format))
            {
                _logger.LogWarning("Unsupported compression target {Target} requested.", request.Target);
                continue;
            }

            if (Path.GetExtension(path).Equals(".tex", StringComparison.OrdinalIgnoreCase))
            {
                var job = new TextureConversionJob(path, path, textureType, includeMipMaps, request.DuplicateFilePaths);
                progress?.Report(new TextureConversionProgress(index, total, job));
                if (await TryCompressTextureFileToFileAsync(path, path, format, includeMipMaps, token, allowPenumbraMutation).ConfigureAwait(false))
                {
                    _fileCacheManager.RefreshConvertedFile(path, allowPenumbraMutation);
                    await CopyDuplicateTargetsAsync(job, allowPenumbraMutation, token).ConfigureAwait(false);
                    progress?.Report(new TextureConversionProgress(index + 1, total, job));
                    convertedAny = true;
                    continue;
                }
            }

            _logger.LogWarning("Automatic conversion failed for {Path}; skipping conversion.", path);
        }

        if (requestRedraw && convertedAny)
        {
            await _ipcManager.Penumbra.TryRequestImmediateRedrawAsync(0, RedrawType.Redraw, token).ConfigureAwait(false);
        }
    }

    private bool TrySanitizeRequestForMutation(
        TextureCompressionRequest request,
        bool allowPenumbraMutation,
        out TextureCompressionRequest sanitizedRequest)
    {
        sanitizedRequest = request;
        if (!_fileCacheManager.CanMutateManagedFilePath(request.PrimaryFilePath, allowPenumbraMutation))
        {
            _logger.LogWarning("Refusing texture conversion outside allowed managed roots: {Path}", request.PrimaryFilePath);
            return false;
        }

        if (request.DuplicateFilePaths.Count == 0)
        {
            return true;
        }

        var allowedDuplicates = new List<string>(request.DuplicateFilePaths.Count);
        HashSet<string> seen = new(CachePathUtils.LocalPathComparer) { request.PrimaryFilePath };
        foreach (var duplicate in request.DuplicateFilePaths)
        {
            if (!seen.Add(duplicate))
            {
                continue;
            }

            if (!_fileCacheManager.CanMutateManagedFilePath(duplicate, allowPenumbraMutation))
            {
                _logger.LogWarning("Skipping duplicate texture target outside allowed managed roots {Duplicate} for {Path}", duplicate, request.PrimaryFilePath);
                continue;
            }

            allowedDuplicates.Add(duplicate);
        }

        sanitizedRequest = request with { DuplicateFilePaths = allowedDuplicates };
        return true;
    }

}
