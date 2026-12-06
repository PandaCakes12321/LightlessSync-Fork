using LightlessSync.FileCache;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager
{
    private static readonly StringWithQualityHeaderValue IdentityDownloadEncoding = new("identity");

    private readonly record struct DownloadResponse(HttpResponseMessage Message, long ResumeOffset, bool IsXubc7Prefix);

    // The transfer awaits this result once.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<DownloadResponse> OpenDownloadResponseAsync(Uri requestUrl, FileTransferConnection connection,
        DownloadProgress progress, DownloadSlotLease downloadSlot, bool queued, DirectDownloadResumeState resume,
        Xubc7DownloadRange? xubc7Range, CancellationToken ct)
    {
        const int maxRetries = 5;
        var timingProfile = OperationTimingProfile.Current;
        AdaptiveThrottle? throttle = queued ? null : _shardHealthTracker.GetThrottle(requestUrl, downloadSlot.Routing);
        if (resume is not { Offset: > 0, Validator: not null })
            resume = DirectDownloadResumeState.Restart;
        Action<HttpRequestMessage> configure = resume.Offset == 0 && xubc7Range is null
            ? ConfigureIdentityDownload : ConfigureRange;
        int retryCount = 0;

        while (true)
        {
            HttpResponseMessage? candidate = null;
            TimeSpan? retryWait = null;
            bool accepted = false;
            try
            {
                if (downloadSlot.Routing is not { HasOriginRateLimit: true } && throttle?.ShouldReject() == true)
                {
                    downloadSlot.Release();
                    // Self-throttle if there's a decent chance that the server will reject it as 429
                    // ("Decent chance" being calculated by the throttler itself from previous responses)
                    var throttleWait = DownloadBackoff.FullJitter(retryCount, _retryBaseDelay, _retryDelayCap);
                    await WaitForServerAsync(throttleWait).ConfigureAwait(false);
                }
                await downloadSlot.AcquireAsync(ct).ConfigureAwait(false);

                var routing = downloadSlot.Routing ??= _shardHealthTracker.BeginTransfer(requestUrl.ToString(),
                    queued ? DownloadRouteKind.Queued : DownloadRouteKind.Cached);
                while (routing.TryStartRequest() is { } cooldown)
                {
                    downloadSlot.Release();
                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("Download origin {host} is still cooling down ({remainingMs}ms remaining)",
                            requestUrl.Authority, cooldown.TotalMilliseconds);
                    await WaitForServerAsync(DownloadBackoff.JitteredFloor(cooldown, _retryDelayCap)).ConfigureAwait(false);
                    await downloadSlot.AcquireAsync(ct).ConfigureAwait(false);
                }
                progress.ReportServerBackoff(null);

                long headersStarted = timingProfile is null ? 0 : OperationTimingProfile.GetTimestamp();
                candidate = await _orchestrator.OpenDownloadBodyAsync(connection, requestUrl, queued, ct, configure)
                    .ConfigureAwait(false);
                timingProfile?.RecordElapsed("download.http_response_headers", headersStarted);
                var wasRateLimited = candidate.StatusCode == HttpStatusCode.TooManyRequests;
                throttle?.RecordResponse(wasRateLimited);
                TimeSpan? retryAfter = wasRateLimited || (queued && candidate.StatusCode == HttpStatusCode.ServiceUnavailable)
                    ? DownloadBackoff.RetryAfter(candidate.Headers.RetryAfter, _retryDelayCap)
                    : null;
                if (queued && retryAfter is { } queueDelay)
                    throw new QueuedDownloadRetryException(candidate.StatusCode, DownloadBackoff.JitteredFloor(queueDelay, _retryDelayCap));

                if (wasRateLimited)
                {
                    var minimumDelay = TimeSpan.Zero;
                    if (!queued && DownloadBackoff.IsOriginRateLimit(candidate))
                    {
                        minimumDelay = routing.RecordBackoff(retryAfter ?? _retryBaseDelay);
                        ct.ThrowIfCancellationRequested();
                        if (routing.CanRetryOnAnotherShard)
                            throw new HttpRequestException("Download origin is at capacity.", null, HttpStatusCode.TooManyRequests);
                    }
                    if (++retryCount >= maxRetries)
                        throw new HttpRequestException("Download rate-limit retries exhausted.", null, HttpStatusCode.TooManyRequests);

                    ct.ThrowIfCancellationRequested();
                    var wait = DownloadBackoff.ForRetry(retryAfter, retryCount - 1, _retryBaseDelay, _retryDelayCap, minimumDelay);
                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("Download HTTP 429 from {host}. Retrying in {delayMs}ms (retry={retry}, originCooldownMs={originCooldownMs})",
                            requestUrl.Authority, wait.TotalMilliseconds, retryCount, minimumDelay.TotalMilliseconds);
                    retryWait = wait;
                }
                else
                {
                    candidate.EnsureSuccessStatusCode();
                    if (candidate.Headers.TryGetValues("cf-cache-status", out var cfValues))
                        _sessionStats.RecordCfCacheStatus(cfValues.FirstOrDefault());
                    bool isXubc7Prefix = xubc7Range is not null && candidate.StatusCode == HttpStatusCode.PartialContent;
                    if (isXubc7Prefix)
                        xubc7Range!.Validate(candidate);
                    else
                        ValidateDownloadResponse(candidate, resume);
                    if (resume.Offset > 0 && candidate.StatusCode == HttpStatusCode.OK)
                    {
                        Logger.LogDebug("Resume ignored for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
                        resume = DirectDownloadResumeState.Restart;
                    }
                    routing.HeadersReceived();
                    accepted = true;
                    return new(candidate, resume.Offset, isXubc7Prefix);
                }
            }
            catch (HttpRequestException ex) when (resume.Offset > 0 && ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                retryCount = 0;
                resume = DirectDownloadResumeState.Restart;
                if (xubc7Range is null)
                    configure = ConfigureIdentityDownload;
                Logger.LogDebug("Resume range not satisfiable for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
            }
            catch (Exception ex) when (ex is HttpRequestException request && (request.InnerException is TimeoutException || request.StatusCode is null)
                || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                if (StorageFailureClassifier.IsDiskFull(ex) || downloadSlot.Routing?.CanRetryOnAnotherOrigin == true
                    || !queued && connection.GetDownloadFallback(requestUrl, ex, ct) is not null) throw;
                retryCount++;

                if (retryCount >= maxRetries)
                {
                    Logger.LogError(ex, "Download request failed for {requestUrl} after {attempts} attempts",
                        SanitizeDirectUrl(requestUrl.ToString()), retryCount);
                    throw;
                }

                var wait = retryCount == 1 && FileTransferOrchestrator.IsTransientNetworkException(ex)
                    ? TimeSpan.FromMilliseconds(200)
                    : TimeSpan.FromSeconds(2);
                if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.LogDebug(ex, "Retrying download from {host} after {delayMs}ms (retry={retry}, maximum={maximum})",
                        requestUrl.Authority, wait.TotalMilliseconds, retryCount, maxRetries - 1);
                retryWait = wait;
            }
            finally
            {
                if (!accepted)
                {
                    try { candidate?.Dispose(); }
                    catch (Exception ex) { Logger.LogDebug(ex, "Could not close the rejected download response."); }
                    finally { downloadSlot.Release(); }
                }
            }

            if (retryWait is { } backoff)
                await WaitForServerAsync(backoff).ConfigureAwait(false);
        }

        Task WaitForServerAsync(TimeSpan wait)
        {
            progress.ReportServerBackoff(wait);
            return Task.Delay(wait, ct);
        }

        void ConfigureRange(HttpRequestMessage request)
        {
            ConfigureIdentityDownload(request);
            if (xubc7Range is not null)
                xubc7Range.Configure(request);
            else
            {
                request.Headers.Range = new RangeHeaderValue(resume.Offset, null);
                request.Headers.IfRange = new RangeConditionHeaderValue(resume.Validator!);
            }
        }
    }

    private static void ConfigureIdentityDownload(HttpRequestMessage request)
        => request.Headers.AcceptEncoding.Add(IdentityDownloadEncoding);

    private static void ValidateDownloadResponse(HttpResponseMessage response, DirectDownloadResumeState resume)
    {
        var headers = response.Content.Headers;
        bool valid = FileHttpResponseReader.HasArchiveContentEncoding(headers, allowWrappedLz4: true);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            valid = valid
                && resume is { Offset: > 0, Validator: { } savedTag }
                && FileHttpResponseReader.HasStrongWireBlake3Tag(response.Headers.ETag)
                && string.Equals(savedTag.Tag, response.Headers.ETag!.Tag, StringComparison.Ordinal)
                && FileHttpResponseReader.GetSinglePartByteRange(headers) is { } range
                && range.From == resume.Offset
                && range.Length > resume.Offset
                && range.To == range.Length - 1
                && (!headers.ContentLength.HasValue || headers.ContentLength == range.Length - resume.Offset);
        }
        else
        {
            valid = valid && response.StatusCode == HttpStatusCode.OK && headers.ContentRange is null;
        }

        if (!valid)
            throw new HttpRequestException("Download response does not match the requested representation and byte range.", null, response.StatusCode);
    }
}
