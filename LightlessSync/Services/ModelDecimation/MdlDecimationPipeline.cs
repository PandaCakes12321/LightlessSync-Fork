using LightlessSync.FileCache;
using LightlessSync.FileFormats;
using LightlessSync.Services.ModelDecimation.Engine;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using MdlFile = Penumbra.GameData.Files.Models.MdlFile;

namespace LightlessSync.Services.ModelDecimation;

public sealed class MdlDecimationPipeline(
    ILogger<MdlDecimationPipeline> logger,
    FileCacheManager fileCacheManager)
{
    private const int ReadAttempts = 8;
    private const int ReadRetryDelayMs = 100;

    internal async Task<MdlDecimationResult> DecimateAsync(
        string sourcePath,
        string destinationPath,
        ModelDecimationSettings settings,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var (mdl, metadata, sourceBytes, reason) = await ReadModelAsync(sourcePath, cancellationToken).ConfigureAwait(false);
            if (mdl == null || metadata == null)
            {
                return MdlDecimationResult.Skipped(reason);
            }

            var outputs = new MdlMeshOutput[mdl.Meshes.Length];
            var sources = new MdlMeshSource?[mdl.Meshes.Length];
            var bodyMeshes = new bool[mdl.Meshes.Length];
            var lod = mdl.Lods[0];
            var lodStart = (int)lod.MeshIndex;
            var lodEnd = lodStart + lod.MeshCount;

            for (var meshIndex = 0; meshIndex < mdl.Meshes.Length; meshIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!MdlMeshCodec.TryBuildPassThrough(mdl, 0, meshIndex, out outputs[meshIndex], out reason))
                {
                    return MdlDecimationResult.Skipped($"mesh {meshIndex} cannot round trip: {reason}");
                }

                if (meshIndex < lodStart || meshIndex >= lodEnd)
                {
                    continue;
                }

                if (!MdlMeshCodec.TryRead(mdl, 0, meshIndex, out var source, out var decodeReason))
                {
                    logger.LogDebug("Mesh {MeshIndex} is not eligible for decimation: {Reason}", meshIndex, decodeReason);
                    continue;
                }

                sources[meshIndex] = source;
                var materialIndex = source.Mesh.MaterialIndex;
                bodyMeshes[meshIndex] = materialIndex < mdl.Materials.Length
                    && ModelDecimationFilters.IsBodyMaterial(mdl.Materials[materialIndex]);
            }

            var bodySurface = settings.AvoidBodyIntersection
                && BodySurface.TryCreate(sources, bodyMeshes, out var createdBodySurface)
                    ? createdBodySurface
                    : null;
            var layeredSurfaceConstraints = LayeredSurfaceConstraints.TryCreate(
                sources,
                bodyMeshes,
                out var createdLayeredSurfaceConstraints)
                    ? createdLayeredSurfaceConstraints
                    : null;
            var preserveBodyReference = false;
            if (bodySurface != null)
            {
                for (var meshIndex = lodStart; meshIndex < lodEnd; meshIndex++)
                {
                    if (sources[meshIndex] != null && !bodyMeshes[meshIndex])
                    {
                        preserveBodyReference = true;
                        break;
                    }
                }
            }

            var decimatedMeshes = 0;
            var sourceTriangles = 0;
            var outputTriangles = 0;
            for (var meshIndex = lodStart; meshIndex < lodEnd; meshIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = sources[meshIndex];
                if (source == null)
                {
                    continue;
                }

                if (preserveBodyReference && bodyMeshes[meshIndex])
                {
                    continue;
                }

                var triangleCount = (int)source.Mesh.IndexCount / 3;
                if (triangleCount < settings.TriangleThreshold)
                {
                    continue;
                }

                var targetTriangles = Math.Max(1, (int)Math.Floor(triangleCount * settings.TargetRatio));
                if (targetTriangles >= triangleCount)
                {
                    continue;
                }

                var input = layeredSurfaceConstraints?.Apply(meshIndex, source.DecimationInput)
                    ?? source.DecimationInput;
                if (bodySurface != null && !bodyMeshes[meshIndex])
                {
                    input = bodySurface.Protect(input);
                }
                string? encodeReason = null;
                if (!MeshDecimationEngine.TryDecimate(
                        input,
                        targetTriangles,
                        cancellationToken,
                        out var decimated,
                        out var decimationReason)
                    || !MdlMeshCodec.TryBuildDecimated(source, decimated, out var meshOutput, out encodeReason))
                {
                    logger.LogDebug(
                        "Mesh {MeshIndex} remained unchanged: {Reason}",
                        meshIndex,
                        decimationReason ?? encodeReason);
                    continue;
                }

                outputs[meshIndex] = meshOutput;
                decimatedMeshes++;
                sourceTriangles += decimated.Stats.SourceTriangles;
                outputTriangles += decimated.Stats.OutputTriangles;
            }

            if (decimatedMeshes == 0)
            {
                return MdlDecimationResult.Skipped("no mesh admitted a safe reduction");
            }

            if (!MdlModelAssembler.TryAssemble(mdl, metadata, outputs, out var outputData, out reason))
            {
                return MdlDecimationResult.Skipped($"assembled model failed validation: {reason}");
            }

            ModelTriangleData? originalTriangles = metadata.ReadTriangles();
            await WriteAtomicAsync(destinationPath, outputData, cancellationToken).ConfigureAwait(false);
            logger.LogDebug(
                "Model decimation completed: meshes {MeshCount}, triangles {SourceTriangles}->{OutputTriangles}, bytes {SourceBytes}->{OutputBytes}, elapsed {ElapsedMs:0.###}ms",
                decimatedMeshes,
                sourceTriangles,
                outputTriangles,
                sourceBytes,
                outputData.Length,
                stopwatch.Elapsed.TotalMilliseconds);
            return new MdlDecimationResult(MdlDecimationOutcome.Written, decimatedMeshes, sourceTriangles, outputTriangles, null, originalTriangles);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to decimate model {Path}", sourcePath);
            return MdlDecimationResult.Failed(ex.Message);
        }
    }

    private async Task<(MdlFile? Model, MdlPreservedMetadata? Metadata, int SourceBytes, string? Reason)> ReadModelAsync(
        string sourcePath, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < ReadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var length = stream.Length;
                if (length is <= 0 or > int.MaxValue)
                {
                    throw new IOException("Model file length is invalid.");
                }

                var data = new byte[(int)length];
                await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
                if (stream.Length != length)
                {
                    throw new IOException("Model file length changed during read.");
                }

                return MdlPreservedMetadata.TryRead(data, out MdlFile model, out MdlPreservedMetadata metadata, out string? reason)
                    ? (model, metadata, data.Length, null)
                    : (null, null, data.Length, reason);
            }
            catch (IOException ex)
            {
                lastError = ex;
            }

            if (attempt + 1 < ReadAttempts)
            {
                await Task.Delay(ReadRetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException($"Source model remained unavailable after {ReadAttempts} attempts.", lastError);
    }

    private async Task WriteAtomicAsync(string destinationPath, byte[] data, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new IOException("Model destination has no parent directory.");
        }

        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        using var temporaryWrite = fileCacheManager.BeginManagedCacheWrite(temporaryPath);
        using var destinationWrite = fileCacheManager.BeginManagedCacheWrite(destinationPath);
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, data, cancellationToken).ConfigureAwait(false);
            await MovePreparedOutputAsync(temporaryPath, destinationPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogTrace(ex, "Failed to remove temporary model output {Path}", temporaryPath);
            }
        }
    }

    internal static Task MovePreparedOutputAsync(string temporaryPath, string destinationPath, CancellationToken cancellationToken)
        => CachePathUtils.ReplaceStagedFileAsync(temporaryPath, destinationPath, ReadAttempts,
            TimeSpan.FromMilliseconds(ReadRetryDelayMs), cancellationToken);
}

internal enum MdlDecimationOutcome
{
    Failed,
    Rejected,
    Written,
}

internal readonly record struct MdlDecimationResult(
    MdlDecimationOutcome Outcome,
    int DecimatedMeshes,
    int SourceTriangles,
    int OutputTriangles,
    string? Reason,
    ModelTriangleData? OriginalTriangles)
{
    public bool Written => Outcome == MdlDecimationOutcome.Written;

    public static MdlDecimationResult Skipped(string? reason)
        => new(MdlDecimationOutcome.Rejected, 0, 0, 0, reason, null);

    public static MdlDecimationResult Failed(string? reason)
        => new(MdlDecimationOutcome.Failed, 0, 0, 0, reason, null);
}
