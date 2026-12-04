using LightlessSync.Utils;

namespace LightlessSync.WebAPI.Files;

internal sealed class DownloadBandwidthLimiter(Func<long> calculateLimit) : IDisposable
{
    private readonly Lock _lock = new();
    private Rate? _current;
    private CancellationTokenSource? _limitChanged;
    private bool _disposed;

    internal sealed class Rate(long bytesPerSecond)
    {
        public long BytesPerSecond { get; } = bytesPerSecond;
    }

    public Rate? Current => Volatile.Read(ref _current);

    public void Refresh()
    {
        CancellationTokenSource? previous;
        lock (_lock)
        {
            if (_disposed)
                return;

            long configured = calculateLimit();
            long rate = configured is > 0 and < long.MaxValue ? configured : 0;
            if ((_current?.BytesPerSecond ?? 0) == rate)
                return;

            previous = _limitChanged;
            _limitChanged = null;
            Volatile.Write(ref _current, rate == 0 ? null : new Rate(rate));
        }

        previous.CancelDispose();
    }

    /// <summary>Links a response's cancellation to the current rate until that rate changes.</summary>
    public CancellationTokenSource? CreatePacingCancellation(Rate rate, CancellationToken token)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_current, rate))
                return null;

            _limitChanged ??= new();
            return CancellationTokenSource.CreateLinkedTokenSource(token, _limitChanged.Token);
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? previous;
        lock (_lock)
        {
            _disposed = true;
            previous = _limitChanged;
            _limitChanged = null;
            Volatile.Write(ref _current, null);
        }

        previous.CancelDispose();
    }
}
