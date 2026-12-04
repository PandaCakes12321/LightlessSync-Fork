namespace LightlessSync.WebAPI.Files;

internal sealed class ThrottledDownloadBody(Stream body, DownloadBandwidthLimiter limiter, CancellationToken transferToken) : IDisposable
{
    private const int ReadsPerSecond = 20;

    private CancellationToken _transferToken = transferToken;
    private DownloadBandwidthLimiter.Rate? _pacingRate;
    private CancellationTokenSource? _pacingCancellation;
    private long _checkpoint;
    private long _bytesSinceCheckpoint;

    public bool WasBandwidthLimited { get; private set; }

    public void UpdateTransferToken(CancellationToken token)
    {
        _pacingCancellation?.Dispose();
        _pacingCancellation = null;
        _transferToken = token;
    }

    public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
    {
        var rate = limiter.Current;
        if (!ReferenceEquals(_pacingRate, rate))
        {
            _pacingCancellation?.Dispose();
            _pacingCancellation = null;
            _pacingRate = rate;
            _checkpoint = Environment.TickCount64;
            _bytesSinceCheckpoint = 0;
        }

        if (rate is null)
            return body.ReadAsync(destination, token);

        int length = (int)Math.Min(destination.Length, Math.Max(1, rate.BytesPerSecond / ReadsPerSecond));
        return body.ReadAsync(destination[..length], token);
    }

    public long GetPacingDeadline(int bytesRead)
    {
        if (bytesRead == 0 || _pacingRate is not { } rate)
            return 0;

        WasBandwidthLimited = true;
        if (!ReferenceEquals(rate, limiter.Current))
            return 0;

        long now = Environment.TickCount64;
        long elapsed = now - _checkpoint + 1;
        long transferred = _bytesSinceCheckpoint += bytesRead;
        if (elapsed > 1000)
        {
            _checkpoint = now;
            _bytesSinceCheckpoint = 0;
        }

        long delay = transferred * 1000 / rate.BytesPerSecond - elapsed;
        return delay > 0 ? now + delay : 0;
    }

    public async Task WaitForPacingAsync(long deadline)
    {
        long remaining = deadline - Environment.TickCount64;
        if (remaining <= 0 || _pacingRate is not { } rate || !ReferenceEquals(rate, limiter.Current))
            return;

        var cancellation = _pacingCancellation ??= limiter.CreatePacingCancellation(rate, _transferToken);
        if (cancellation is null)
            return;

        var delay = Task.Delay((int)Math.Min(remaining, int.MaxValue), cancellation.Token);
        await delay.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (delay.IsCanceled)
            _transferToken.ThrowIfCancellationRequested();
    }

    public void Dispose() => _pacingCancellation?.Dispose();
}
