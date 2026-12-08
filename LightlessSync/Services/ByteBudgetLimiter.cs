namespace LightlessSync.Services;

internal sealed class ByteBudgetLimiter
{
    private readonly Lock _sync = new();
    private readonly Queue<Waiter> _waiters = [];
    private readonly long _capacity;
    private long _available;

    public ByteBudgetLimiter(long capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _available = capacity;
    }

    public ValueTask<Lease> AcquireAsync(long bytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reservedBytes = Math.Clamp(bytes, 1, _capacity);

        lock (_sync)
        {
            if (TryReserve(reservedBytes) is { } lease)
                return ValueTask.FromResult(lease);

            var waiter = new Waiter(this, reservedBytes);
            _waiters.Enqueue(waiter);
            waiter.CancellationRegistration = cancellationToken.UnsafeRegister(
                static (state, token) => ((Waiter)state!).Cancel(token), waiter);
            return AwaitWaiterAsync(waiter);
        }
    }

    internal bool TryAcquire(long bytes, out IAsyncDisposable? lease)
    {
        lock (_sync)
            lease = TryReserve(bytes);
        return lease is not null;
    }

    private Lease? TryReserve(long bytes)
        => _waiters.Count == 0 && bytes > 0 && bytes <= _available ? Reserve(bytes) : null;

    private Lease Reserve(long bytes)
    {
        _available -= bytes;
        return new Lease(this, bytes);
    }

    private static async ValueTask<Lease> AwaitWaiterAsync(Waiter waiter)
    {
        try
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            waiter.CancellationRegistration.Dispose();
        }
    }

    private void Cancel(Waiter waiter, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (waiter.Completion.TrySetCanceled(cancellationToken))
                AdmitWaiters();
        }
    }

    private void ReleaseUnused(ref long reservedBytes, long retainedBytes)
    {
        lock (_sync)
        {
            if (reservedBytes <= retainedBytes)
                return;
            _available += reservedBytes - retainedBytes;
            reservedBytes = retainedBytes;
            AdmitWaiters();
        }
    }

    private void AdmitWaiters()
    {
        while (_waiters.TryPeek(out var waiter))
        {
            if (waiter.Completion.Task.IsCompleted)
            {
                _waiters.Dequeue();
                continue;
            }

            if (waiter.Bytes > _available)
                return;

            _waiters.Dequeue();
            waiter.Completion.TrySetResult(Reserve(waiter.Bytes));
        }
    }

    internal sealed class Lease(ByteBudgetLimiter owner, long bytes) : IAsyncDisposable
    {
        private long _bytes = bytes;

        internal void ReduceTo(long remainingBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(remainingBytes);
            owner.ReleaseUnused(ref _bytes, remainingBytes);
        }

        public ValueTask DisposeAsync()
        {
            ReduceTo(0);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Waiter(ByteBudgetLimiter owner, long bytes)
    {
        public long Bytes { get; } = bytes;
        public TaskCompletionSource<Lease> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration CancellationRegistration { get; set; }
        public void Cancel(CancellationToken token) => owner.Cancel(this, token);
    }
}
