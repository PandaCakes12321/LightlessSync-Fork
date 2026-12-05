using LightlessSync.API.Dto.Files;
using LightlessSync.API.Routes;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.Threading.Channels;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager
{
    private const string PlanUpdatesMediaType = "application/vnd.lightless.download-plan-stream.v1+msgpack";
    private const string PlanReleaseHeader = "X-Lightless-Plan-Interest";
    private const int MaximumReleasedFiles = 256;
    private static readonly TimeSpan PlanUpdateTimeout = TimeSpan.FromSeconds(7);

    private async Task<DownloadMetadataResponse> ReadDownloadPlanUpdatesAsync(
        HttpResponseMessage response, FileTransferConnection connection, CancellationToken token,
        IReadOnlyDictionary<string, DownloadFileInterest>? interests)
    {
        using var initialLifetime = CancellationTokenSource.CreateLinkedTokenSource(token, connection.Session.Lifetime);
        initialLifetime.CancelAfter(FileHttpResponseReader.NoProgressTimeout);
        Stream body = await response.Content.ReadAsStreamAsync(initialLifetime.Token).ConfigureAwait(false);
        string format = FileTransferOrchestrator.GetDownloadFormat(connection);
        var length = new byte[sizeof(int)];
        var plan = await ReadPlanFrameAsync(body, length, format, DownloadPlanDto.MaximumBytes, initialLifetime.Token)
            .ConfigureAwait(false);
        Dictionary<string, TaskCompletionSource<DownloadDerivedRoute?>>? pending = null;
        foreach (var file in plan.Files)
        {
            if (file is { Derived.Length: 0, FileExists: true, IsForbidden: false })
                (pending ??= new(StringComparer.OrdinalIgnoreCase)).Add(file.Hash,
                    new(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        var snapshot = new DownloadMetadataResponse(plan.CreateTransfers(), new DownloadRoutingContext(plan))
        {
            PendingRoutes = pending,
        };
        if (pending is null)
            return snapshot;

        Channel<string>? releases = null;
        Uri? releaseUri = null;
        if (interests is { Count: > 0 } && response.Headers.TryGetValues(PlanReleaseHeader, out var values)
            && Guid.TryParseExact(values.FirstOrDefault(), "N", out var id))
        {
            releaseUri = new($"{LightlessFiles.ServerFilesDownloadPlanFullPath(connection.FilesServiceUri)}?releasePlan={id:N}");
            releases = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
            var writer = releases.Writer;
            foreach (var hash in pending.Keys)
                if (interests.TryGetValue(hash, out var interest))
                    interest.Attach(writer, hash);
        }
        var tracked = releases is null ? null : interests;

        _ = ReadUpdatesAsync(pending);
        return snapshot;

        async Task ReadUpdatesAsync(Dictionary<string, TaskCompletionSource<DownloadDerivedRoute?>> pendingRoutes)
        {
            using (response)
            using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(connection.Session.Lifetime))
            {
                lifetime.CancelAfter(PlanUpdateTimeout);
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                var sending = releases is null ? Task.CompletedTask
                    : SendPlanReleasesAsync(connection, releaseUri!, releases.Reader, lifetime.Token);
                int remaining = pendingRoutes.Count;
                try
                {
                    int budget = DownloadPlanDto.MaximumBytes;
                    while (remaining > 0)
                    {
                        var update = await ReadPlanFrameAsync(body, length, format, budget, lifetime.Token).ConfigureAwait(false);
                        budget -= BinaryPrimitives.ReadInt32LittleEndian(length);
                        if (update.Files.Length == 0 || update.Files.Length > remaining)
                            throw new InvalidDataException("Unexpected download plan update count.");

                        DownloadRoutingContext? routing = null;
                        foreach (var file in update.Files)
                        {
                            if (!pendingRoutes.TryGetValue(file.Hash, out var completion)
                                || file is not { FileExists: true, IsForbidden: false, Derived: null or { Length: 1 } })
                                throw new InvalidDataException("Unexpected download plan route update.");
                            if (completion.Task.IsCompleted)
                                throw new InvalidDataException("Repeated download plan route update.");

                            var derived = file.Derived?[0];
                            if (derived is null)
                                continue;
                            if (!string.Equals(derived.Kind, LightlessFiles.Derived_Xubc7, StringComparison.OrdinalIgnoreCase)
                                || derived.Size <= 0 || derived.DirectUrls.Count == 0)
                                throw new InvalidDataException("Invalid XUBC7 route update.");
                            routing ??= new DownloadRoutingContext(update);
                        }

                        lifetime.Token.ThrowIfCancellationRequested();
                        foreach (var file in update.Files)
                        {
                            var derived = file.Derived?[0];
                            pendingRoutes[file.Hash].SetResult(derived is null ? DownloadDerivedRoute.Unavailable : new(derived, routing));
                            tracked?.GetValueOrDefault(file.Hash)?.Finish();
                            --remaining;
                        }
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    if (!connection.Session.Lifetime.IsCancellationRequested && remaining > 0 && Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("Download plan timed out with {remaining} of {total} routes unresolved", remaining, pendingRoutes.Count);
                }
                catch (Exception ex)
                {
                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug(ex, "Download plan ended with {remaining} of {total} routes unresolved", remaining, pendingRoutes.Count);
                }
                finally
                {
                    if (remaining > 0)
                        foreach (var (hash, completion) in pendingRoutes)
                            if (completion.TrySetResult(null))
                                tracked?.GetValueOrDefault(hash)?.Finish();
                    if (releases is not null)
                    {
                        releases.Writer.TryComplete();
                        await lifetime.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        await sending.ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private async Task SendPlanReleasesAsync(FileTransferConnection connection, Uri uri, ChannelReader<string> releases,
        CancellationToken token)
    {
        try
        {
            var batch = new List<string>();
            while (await releases.WaitToReadAsync(token).ConfigureAwait(false))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(5), token).ConfigureAwait(false);
                do
                {
                    batch.Clear();
                    while (batch.Count < MaximumReleasedFiles && releases.TryRead(out var hash))
                        batch.Add(hash);
                    try
                    {
                        using var response = await _orchestrator.SendJsonRequestAsync(connection, HttpMethod.Post, uri,
                            new DownloadPlanRequestDto(batch), token, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                        response.EnsureSuccessStatusCode();
                    }
                    catch (Exception ex)
                    {
                        if (token.IsCancellationRequested) return;
                        if (Logger.IsEnabled(LogLevel.Debug))
                            Logger.LogDebug(ex, "Could not release {count} obsolete download plan entries on {host}", batch.Count, uri.Authority);
                    }
                } while (releases.TryPeek(out _));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    internal static async Task<DownloadPlanDto> ReadPlanFrameAsync(Stream body, byte[] length, string format, int budget, CancellationToken token)
    {
        await body.ReadExactlyAsync(length, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (size <= 0 || size > budget || size > DownloadPlanDto.MaximumBytes)
            throw new InvalidDataException("Download plan frame exceeds the response limit.");

        byte[] payload = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var frame = payload.AsMemory(0, size);
            await body.ReadExactlyAsync(frame, token).ConfigureAwait(false);
            var plan = FileTransferOrchestrator.DecodeDownloadPlan(frame, format);
            token.ThrowIfCancellationRequested();
            return plan;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }
}
