namespace LightlessSync.WebAPI.Files;

internal sealed class DownloadStateSignal(TimeProvider time)
{
    private readonly Lock _lock = new();
    private long _version;
    private TaskCompletionSource? _waiters;

    public long Version => Volatile.Read(ref _version);

    public Observation Observe() => new(this, Version);

    public void Publish()
    {
        TaskCompletionSource? waiters;
        lock (_lock)
        {
            Volatile.Write(ref _version, _version + 1);
            waiters = _waiters;
            _waiters = null;
        }

        waiters?.SetResult();
    }

    public Task<bool> WaitAsync(long observedVersion, TimeSpan timeout, CancellationToken token)
    {
        if (Version != observedVersion)
            return Task.FromResult(true);
        if (timeout <= TimeSpan.Zero)
            return Task.FromResult(false);

        Task changed;
        lock (_lock)
        {
            if (_version != observedVersion)
                return Task.FromResult(true);

            changed = (_waiters ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        return AwaitChangeAsync(changed, observedVersion, timeout, token);
    }

    private async Task<bool> AwaitChangeAsync(Task changed, long observedVersion, TimeSpan timeout, CancellationToken token)
    {
        try
        {
            await changed.WaitAsync(timeout, time, token).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return Version != observedVersion;
        }
    }

    internal readonly record struct Observation(DownloadStateSignal Signal, long Version)
    {
        public bool HasChanged => Version != Signal.Version;

        public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken token)
            => Signal.WaitAsync(Version, timeout, token);
    }
}
