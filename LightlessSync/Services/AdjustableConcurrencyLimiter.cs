using System.Diagnostics;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class AdjustableConcurrencyLimiter : IDisposable
{
    private readonly ILogger _logger;
    private readonly string _name;
    private readonly int _hardLimit;
    private readonly Lock _limitLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _semaphore;
    private readonly ConcurrencyMetrics _metrics = new();
    private int _currentLimit;
    private int _pendingReductions;
    private int _disposeState;
    private int _pendingWaits;
    private bool _disposeCancellationCompleted;

    public AdjustableConcurrencyLimiter(ILogger logger, string name, int initialLimit, int hardLimit = 64)
    {
        _logger = logger;
        _name = string.IsNullOrWhiteSpace(name) ? nameof(AdjustableConcurrencyLimiter) : name;
        _hardLimit = Math.Max(1, hardLimit);
        _currentLimit = Math.Clamp(initialLimit, 1, _hardLimit);
        _semaphore = new SemaphoreSlim(_currentLimit, _hardLimit);
    }

    public int CurrentLimit
        => Volatile.Read(ref _currentLimit);

    internal bool HasUnqueuedCapacity(int maxActive)
    {
        int free = _semaphore.CurrentCount;
        return !IsDisposed && free > 0 && Volatile.Read(ref _pendingWaits) == 0
            && CurrentLimit + Volatile.Read(ref _pendingReductions) - free < maxActive;
    }

    internal ConcurrencyLimiterSnapshot GetSnapshot()
        => _metrics.Snapshot(CurrentLimit);

    internal void ResetMetrics() => _metrics.Reset();

    public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken token)
    {
        long waitStarted = Stopwatch.GetTimestamp();
        lock (_limitLock)
        {
            if (IsDisposed)
                return new ValueTask<IAsyncDisposable>(NoopReleaser.Instance);

            try
            {
                if (_semaphore.Wait(0, token))
                    return new ValueTask<IAsyncDisposable>(FinishAcquisition(waitStarted));

                ++_pendingWaits;
                return WaitForSlotAsync(token, waitStarted);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<IAsyncDisposable>(token);
            }
        }
    }

    internal Releaser? TryAcquireUnqueued(int maxActive = int.MaxValue)
    {
        lock (_limitLock)
        {
            if (!HasUnqueuedCapacity(maxActive) || !_semaphore.Wait(0, CancellationToken.None))
                return null;
            return IsDisposed ? null : CreateReleaser(Stopwatch.GetTimestamp());
        }
    }

    private async ValueTask<IAsyncDisposable> WaitForSlotAsync(CancellationToken token, long waitStarted)
    {
        CancellationTokenSource? linkedTokenSource = null;
        try
        {
            linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeCts.Token);
            _metrics.EnterQueue();
            try
            {
                await _semaphore.WaitAsync(linkedTokenSource.Token).ConfigureAwait(false);
            }
            finally
            {
                _metrics.LeaveQueue();
            }

            return FinishAcquisition(waitStarted);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return NoopReleaser.Instance;
        }
        finally
        {
            linkedTokenSource?.Dispose();
            lock (_limitLock)
            {
                --_pendingWaits;
                DisposeResourcesIfIdle();
            }
        }
    }

    private IAsyncDisposable FinishAcquisition(long waitStarted)
    {
        if (IsDisposed)
        {
            return NoopReleaser.Instance;
        }

        return CreateReleaser(waitStarted);
    }

    private Releaser CreateReleaser(long waitStarted)
    {
        _metrics.Acquired(waitStarted);
        return new Releaser(this);
    }

    public void UpdateLimit(int desiredLimit)
    {
        lock (_limitLock)
        {
            if (IsDisposed)
            {
                return;
            }

            var sanitizedLimit = Math.Clamp(desiredLimit, 1, _hardLimit);
            var previousLimit = _currentLimit;
            if (previousLimit == sanitizedLimit)
            {
                return;
            }

            if (sanitizedLimit > previousLimit)
            {
                var increase = sanitizedLimit - previousLimit;
                var canceledReductions = Math.Min(increase, _pendingReductions);
                _pendingReductions -= canceledReductions;
                increase -= canceledReductions;
                if (increase > 0)
                {
                    TryReleaseSemaphore(increase);
                }
            }
            else
            {
                var reduction = previousLimit - sanitizedLimit;
                while (reduction > 0 && _semaphore.Wait(0))
                {
                    reduction--;
                }

                _pendingReductions += reduction;
            }

            _currentLimit = sanitizedLimit;

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "{Limiter} concurrency updated to {Limit} (pending reductions: {PendingReductions})",
                    _name,
                    sanitizedLimit,
                    _pendingReductions);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        lock (_limitLock)
        {
            _disposeCancellationCompleted = true;
            DisposeResourcesIfIdle();
        }
    }

    private void DisposeResourcesIfIdle()
    {
        if (_disposeCancellationCompleted && _pendingWaits == 0)
        {
            _disposeCts.Dispose();
            _semaphore.Dispose();
        }
    }

    private bool IsDisposed
        => Volatile.Read(ref _disposeState) != 0;

    private void Release()
    {
        _metrics.Released();

        lock (_limitLock)
        {
            if (IsDisposed)
            {
                return;
            }

            if (_pendingReductions > 0)
            {
                _pendingReductions--;
                return;
            }

            TryReleaseSemaphore();
        }
    }

    private void TryReleaseSemaphore(int count = 1)
    {
        try
        {
            _semaphore.Release(count);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    internal sealed class Releaser(AdjustableConcurrencyLimiter owner) : IDisposable, IAsyncDisposable
    {
        private AdjustableConcurrencyLimiter? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoopReleaser : IAsyncDisposable
    {
        public static readonly NoopReleaser Instance = new();

        private NoopReleaser()
        {
        }

        public ValueTask DisposeAsync()
            => ValueTask.CompletedTask;
    }
}
