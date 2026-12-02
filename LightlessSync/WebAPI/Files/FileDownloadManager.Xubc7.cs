using System.Net;
using ASCF;
using LightlessSync.API.Dto.Files;
using LightlessSync.FileCache;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.TextureCompression;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager
{
    private const long MinimumXubc7HandoffBytes = 4L * 1024 * 1024;
    private readonly ByteBudgetLimiter _xubc7HandoffBudget = new(128L * 1024 * 1024);

    internal sealed class Xubc7DirectDownload
    {
        private readonly List<DownloadRouteCandidate>? _rangedCandidates;

        public Xubc7DirectDownload(DownloadFileDerivedDto file, Xubc7TextureOutputPolicy policy)
        {
            File = file;
            Policy = policy;
            Size = file.Size;
            if (Xubc7DownloadRange.SelectByRoute(file, policy) is not { } ranges)
                return;

            _rangedCandidates = BuildCandidates(file.DirectUrls, ranges: ranges) ?? [];
            if (_rangedCandidates.Count == 0)
                return;

            long size = long.MaxValue;
            foreach (var candidate in _rangedCandidates)
                size = Math.Min(size, candidate.Xubc7Range?.Cutoff.EncodedBytes ?? file.Size);
            Size = size;
        }

        public DownloadFileDerivedDto File { get; }
        public Xubc7TextureOutputPolicy Policy { get; }
        public long Size { get; }

        public List<DownloadRouteCandidate> GetCandidates() => _rangedCandidates ?? BuildCandidates(File.DirectUrls) ?? [];
    }

    private Task ProcessXubc7WithFallbackAsync(
        DownloadSession session,
        DownloadFileTransfer download,
        Xubc7DirectDownload derived,
        TextureDownloadOptimizationSession textureOptimization,
        TrackedTaskCollection processing,
        Func<Task> fallback,
        CancellationToken ct)
    {
        return processing.RunUntilHandoffAsync(_xubc7HandoffBudget, ProcessAsync);

        async Task ProcessAsync(Action<long> tryHandoff)
        {
            try
            {
                if (!await TryProcessXubc7DerivedDirectAsync(session, download, derived, textureOptimization, tryHandoff, ct)
                        .ConfigureAwait(false))
                    await fallback().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                SetStatus(session, GetDirectDownloadStatusKey(download), DownloadStatus.Cancelled);
                CompleteOwnedDownload(session, download.Hash, DownloadExecutionResult.TransferFailed);
            }
            catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
            {
                SetStatus(session, GetDirectDownloadStatusKey(download), DownloadStatus.Failed);
                CompleteOwnedDownload(session, download.Hash, ClassifyDownloadFailure(session, ex));
            }
        }
    }

    private async Task<bool> TryProcessXubc7DerivedDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        Xubc7DirectDownload derived,
        TextureDownloadOptimizationSession textureOptimization,
        Action<long> tryHandoff,
        CancellationToken ct)
    {
        using var timing = OperationTimingProfile.MeasureCurrent("download.direct.derived");
        var statusKey = GetDirectDownloadStatusKey(directDownload);
        var progress = CreateDownloadProgress(session, statusKey);
        var derivedFile = derived.File;
        var remainingCandidates = derived.GetCandidates();
        if (remainingCandidates.Count == 0)
        {
            progress.BeginAttempt(0, directDownload.Total);
            return false;
        }

        var tempFilename = _fileDbManager.GetDownloadArtifactPath(
            $"{directDownload.Hash}.{Guid.NewGuid():N}",
            "xubc7.ascf.bin");
        List<string>? gatewayUrls = null;
        Exception? lastFailure = null;
        while (true)
        {
            if (remainingCandidates.Count == 0)
            {
                if (gatewayUrls is null || BuildCandidates(gatewayUrls) is not { } gateways) break;
                remainingCandidates = gateways;
                gatewayUrls = null;
            }
            await using var downloadSlot = await AcquireSlotAsync(session, ct).ConfigureAwait(false);
            downloadSlot.Routing = _shardHealthTracker.Reserve(remainingCandidates,
                new(derivedFile.Size, DownloadRouteKind.Derived, directDownload.DerivedRouting ?? directDownload.Routing,
                    session.Connection.Session.Server.PreferredDownloadRegionId));
            var candidate = downloadSlot.Routing.Candidate;
            remainingCandidates.Remove(candidate);
            ct.ThrowIfCancellationRequested();
            var range = candidate.Xubc7Range;
            progress.BeginAttempt(0, range?.Cutoff.EncodedBytes ?? derivedFile.Size);

            var requestUri = candidate.RequestUri;
            bool transferComplete = false;
            try
            {
                (string Path, DownloadedTexture? Texture, long Transferred) result;
                try
                {
                    result = await ReceiveAsync(range).ConfigureAwait(false);
                }
                catch (Exception ex) when (range is not null && !ct.IsCancellationRequested
                    && !StorageFailureClassifier.IsDiskFull(ex)
                    && (ex is InvalidDataException or EndOfStreamException || ex is HttpRequestException request
                        && request.StatusCode is null or HttpStatusCode.PartialContent or HttpStatusCode.NotFound
                            or HttpStatusCode.RequestedRangeNotSatisfiable))
                {
                    downloadSlot.Release();
                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("Retrying full XUBC7 archive for {hash} on {host} after a prefix failed (prefixBytes={prefixBytes}, archiveBytes={archiveBytes}, error={error})",
                            directDownload.Hash, requestUri.Authority, range.Cutoff.EncodedBytes, range.Archive.EncodedSize, ex.GetType().Name);
                    progress.BeginAttempt(0, range.Archive.EncodedSize);
                    result = await ReceiveAsync(null).ConfigureAwait(false);
                }

                if (result.Texture is { } texture)
                    _sourceHistory.RememberTexture(session.Connection.Session.ServiceUri, directDownload, derivedFile, texture);
                textureOptimization.ScheduleDerivedTexture(directDownload.Hash, result.Path, ct, "derived direct");
                _sessionStats.RecordDirectSuccess(result.Transferred);
                CompleteDirectFileProgress(session, statusKey);
                CompleteOwnedDownload(session, directDownload.Hash, DownloadExecutionResult.Completed);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                SetStatus(session, statusKey, DownloadStatus.Cancelled);
                throw;
            }
            catch (Exception ex)
            {
                if (StorageFailureClassifier.IsDiskFull(ex))
                    throw;

                lastFailure = ex;
                if (!transferComplete && session.Connection.GetDownloadFallback(requestUri, ex, ct) is { } gateway)
                    (gatewayUrls ??= []).Add(gateway.ToString());
                RecordDirectRouteFailure(directDownload.Hash, candidate, ex, ct);
            }

            async Task<(string Path, DownloadedTexture? Texture, long Transferred)> ReceiveAsync(Xubc7DownloadRange? prefixRange)
            {
                string? derivedPath = null;
                DownloadedTexture? writtenFile = null;
                transferComplete = false;
                try
                {
                    SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                    var transfer = await DownloadFileThrottled(requestUri, tempFilename, progress, downloadSlot,
                        ct, session.Connection,
                        ascfConsumer: (encoded, scheduler, length, token) => PersistAsync(encoded, token, scheduler, length),
                        xubc7Range: prefixRange is { } selected ? selected with
                        {
                            ConsumeBufferedAsync = (encoded, token) => PersistAsync(encoded, token, prefix: selected.Prefix),
                        } : null).ConfigureAwait(false);
                    transferComplete = true;
                    var archiveBytes = Math.Max(transfer.BytesTransferred, prefixRange?.Archive.EncodedSize ?? 0);
                    tryHandoff(Math.Max(archiveBytes, MinimumXubc7HandoffBytes));

                    using (OperationTimingProfile.MeasureCurrent("download.xubc7.consumer_completion_wait"))
                        await transfer.ConsumerCompletion.ConfigureAwait(false);

                    if (transfer.IsXubc7Prefix && !transfer.IsBuffered)
                    {
                        await using var spool = new FileStream(tempFilename, FileMode.Open, FileAccess.Read,
                            FileShare.Read, bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await PersistAsync(spool, ct, prefix: prefixRange!.Prefix).ConfigureAwait(false);
                    }
                    if (string.IsNullOrWhiteSpace(derivedPath))
                        throw new InvalidDataException($"{directDownload.Hash}: XUBC7 derived texture could not be persisted.");
                    return (derivedPath, writtenFile, transfer.BytesTransferred);
                }
                finally
                {
                    TryDeleteDownloadArtifacts(tempFilename);
                }
                async Task PersistAsync(Stream encoded, CancellationToken token, IAscfStreamDecodeScheduler? scheduler = null,
                    long? encodedLength = null, Xubc7TexturePrefix? prefix = null)
                {
                    using var processingTiming = OperationTimingProfile.MeasureCurrent("download.xubc7.process");
                    BeginProcessing(session, statusKey);
                    (derivedPath, writtenFile) = await _textureDerivedCacheService.PersistDownloadAsync(
                        directDownload.Hash, encoded, derivedFile.Profile, derived.Policy, token, scheduler, encodedLength,
                        prefix, session.Assets[directDownload.Hash].PreferXubc7).ConfigureAwait(false);
                }
            }
        }

        if (lastFailure is not null && Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug(lastFailure, "Derived XUBC7 download failed for {hash}. Trying the original route", directDownload.Hash);
        progress.BeginAttempt(0, directDownload.Total);
        SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
        return false;
    }
}
