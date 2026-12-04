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
        public Xubc7DirectDownload(DownloadFileDerivedDto file, Xubc7TextureOutputPolicy policy, DownloadRoutingContext? routing = null)
        {
            Profile = file.Profile ?? string.Empty;
            Policy = policy;
            Routing = routing;
            FullSize = Size = file.Size;
            HasMipArchiveMetadata = file.Xubc7MipArchives is { Length: > 0 };
            var ranges = Xubc7DownloadRange.SelectByRoute(file, policy);
            Candidates = BuildCandidates(file.DirectUrls, ranges: ranges) ?? [];
            if (ranges is null || Candidates.Count == 0)
                return;

            long size = long.MaxValue;
            foreach (var candidate in Candidates)
                size = Math.Min(size, candidate.Xubc7Range?.Prefix.EncodedBytes ?? FullSize);
            Size = size;
        }

        public string Profile { get; }
        public Xubc7TextureOutputPolicy Policy { get; }
        public DownloadRoutingContext? Routing { get; }
        public bool HasMipArchiveMetadata { get; }
        public long FullSize { get; }
        public long Size { get; }
        public List<DownloadRouteCandidate> Candidates { get; }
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
        var remainingCandidates = derived.Candidates;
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
                new(derived.FullSize, DownloadRouteKind.Derived, derived.Routing ?? directDownload.Routing,
                    session.Connection.Session.Server.PreferredDownloadRegionId));
            var candidate = downloadSlot.Routing.Candidate;
            remainingCandidates.Remove(candidate);
            ct.ThrowIfCancellationRequested();
            var range = candidate.Xubc7Range;
            progress.BeginAttempt(0, range?.Prefix.EncodedBytes ?? derived.FullSize);

            var requestUri = candidate.RequestUri;
            DownloadTransferResult? received = null;
            try
            {
                (string Path, DownloadedTexture? Texture, long Transferred) result;
                try
                {
                    result = await ReceiveAsync(range).ConfigureAwait(false);
                }
                catch (Exception ex) when (range is not null
                    && (received is not { IsXubc7Prefix: false } full || full.BytesTransferred < range.Prefix.EncodedSize)
                    && !ct.IsCancellationRequested
                    && !StorageFailureClassifier.IsDiskFull(ex)
                    && (ex is InvalidDataException or EndOfStreamException || ex is HttpRequestException request
                        && request.StatusCode is null or HttpStatusCode.PartialContent or HttpStatusCode.NotFound
                            or HttpStatusCode.RequestedRangeNotSatisfiable))
                {
                    downloadSlot.Release();
                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("Retrying full XUBC7 archive for {hash} on {host} after a prefix failed (prefixBytes={prefixBytes}, archiveBytes={archiveBytes}, error={error})",
                            directDownload.Hash, requestUri.Authority, range.Prefix.EncodedBytes, range.Prefix.EncodedSize, ex.GetType().Name);
                    progress.BeginAttempt(0, range.Prefix.EncodedSize);
                    result = await ReceiveAsync(null).ConfigureAwait(false);
                }

                if (range is null && !derived.Policy.IsFull && Logger.IsEnabled(LogLevel.Trace))
                {
                    string reason = !derived.HasMipArchiveMetadata ? "plan has no mip archive metadata"
                        : remainingCandidates.Any(static other => other.Xubc7Range is not null) ? "selected route has no cutoff"
                        : "plan has no usable cutoff for the remaining routes";
                    Logger.LogTrace("XUBC7 full archive without a range for {hash} from {host}. {reason}. "
                        + "Received {receivedBytes} bytes with a {maxDimension} texture limit",
                        directDownload.Hash, requestUri.Host, reason, result.Transferred, derived.Policy.MaxDimension);
                }

                if (result.Texture is { } texture)
                    _sourceHistory.RememberTexture(session.Connection.Session.ServiceUri, directDownload, derived.Profile, derived.FullSize, texture);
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
                if (received is null && session.Connection.GetDownloadFallback(requestUri, ex, ct) is { } gateway)
                    (gatewayUrls ??= []).Add(gateway.ToString());
                RecordDirectRouteFailure(directDownload.Hash, candidate, ex, ct);
            }

            async Task<(string Path, DownloadedTexture? Texture, long Transferred)> ReceiveAsync(Xubc7DownloadRange? prefixRange)
            {
                string? derivedPath = null;
                DownloadedTexture? writtenFile = null;
                received = null;
                try
                {
                    SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                    var transfer = await DownloadFileThrottled(requestUri, tempFilename, progress, downloadSlot,
                        ct, session.Connection,
                        ascfConsumer: (encoded, scheduler, token) =>
                            PersistAsync(new(encoded, scheduler, scheduler.ExpectedEncodedLength), token),
                        xubc7Range: prefixRange is { } selected ? selected with
                        {
                            ConsumeBufferedAsync = PersistAsync,
                        } : null).ConfigureAwait(false);
                    received = transfer;
                    var archiveBytes = Math.Max(transfer.BytesTransferred, prefixRange?.Prefix.EncodedSize ?? 0);
                    tryHandoff(Math.Max(archiveBytes, MinimumXubc7HandoffBytes));

                    using (OperationTimingProfile.MeasureCurrent("download.xubc7.consumer_completion_wait"))
                        await transfer.ConsumerCompletion.ConfigureAwait(false);

                    if (transfer.IsXubc7Prefix && !transfer.IsBuffered)
                        await PersistAsync(new(tempFilename, prefixRange!.Prefix), ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(derivedPath))
                        throw new InvalidDataException($"{directDownload.Hash}: XUBC7 derived texture could not be persisted.");
                    return (derivedPath, writtenFile, transfer.BytesTransferred);
                }
                finally
                {
                    TryDeleteDownloadArtifacts(tempFilename);
                }
                async Task PersistAsync(Xubc7TextureInput input, CancellationToken token)
                {
                    using var processingTiming = OperationTimingProfile.MeasureCurrent("download.xubc7.process");
                    BeginProcessing(session, statusKey);
                    (derivedPath, writtenFile) = await _textureDerivedCacheService.PersistDownloadAsync(
                        directDownload.Hash, input, derived.Profile, derived.Policy, token,
                        session.Assets[directDownload.Hash].PreferXubc7).ConfigureAwait(false);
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
