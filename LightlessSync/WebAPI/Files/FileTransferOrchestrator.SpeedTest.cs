using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Diagnostics;

namespace LightlessSync.WebAPI.Files;

internal sealed record FileTransferSpeedTestResult(string Server, long Bytes, TimeSpan Duration, string? Error)
{
    internal double BytesPerSecond => Duration > TimeSpan.Zero ? Bytes / Duration.TotalSeconds : 0;
}

public partial class FileTransferOrchestrator
{
    internal async Task<IReadOnlyList<FileTransferSpeedTestResult>> RunSpeedTestAsync(FileTransferServerList catalog, CancellationToken token)
    {
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, catalog.Connection.Session.Lifetime);
        List<FileTransferSpeedTestResult> results = [];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            foreach (string server in catalog.Servers)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (!IsCurrentConnection(catalog.Connection))
                    throw new OperationCanceledException("The file transfer connection changed.");
                try
                {
                    using HttpResponseMessage response = await SendRequestAsync(catalog.Connection, HttpMethod.Get,
                        new Uri(new Uri(server), "speedtest/run"), lifetime.Token, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    using CancellationTokenSource sample = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    sample.CancelAfter(TimeSpan.FromSeconds(10));
                    long bytes = 0;
                    long started = Stopwatch.GetTimestamp();
                    try
                    {
                        await using Stream stream = await response.Content.ReadAsStreamAsync(sample.Token).ConfigureAwait(false);
                        while (true)
                        {
                            int read = await stream.ReadAsync(buffer, sample.Token).ConfigureAwait(false);
                            if (read == 0) break;
                            bytes += read;
                        }
                    }
                    catch (OperationCanceledException) when (!lifetime.IsCancellationRequested && sample.IsCancellationRequested)
                    {
                        // The sample duration elapsed.
                    }
                    string? error = bytes == 0 ? "No download data received." : null;
                    results.Add(new(server, bytes, Stopwatch.GetElapsedTime(started), error));
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Speed test failed for {server}", server);
                    results.Add(new(server, 0, TimeSpan.Zero, ex.Message));
                }
            }
            lifetime.Token.ThrowIfCancellationRequested();
            if (!IsCurrentConnection(catalog.Connection))
                throw new OperationCanceledException("The file transfer connection changed.");
            return results.AsReadOnly();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
