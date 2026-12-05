using LightlessSync.Services.Diagnostics;
using System.Diagnostics;
using System.Threading.Channels;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> bounds asset resolution work across all active pairs </summary>
internal sealed class PairAssetResolutionScheduler : IAsyncDisposable
{
    private const int MaximumWorkers = 8;
    private const int HashLockCount = 64;
    private const int WorkQuantum = 8;

    private readonly Channel<WorkSlice> _queue;
    private readonly Lock[] _hashLocks = Enumerable.Range(0, HashLockCount).Select(static _ => new Lock()).ToArray();
    private readonly Task[] _workers;

    public PairAssetResolutionScheduler()
        : this(Math.Clamp(Environment.ProcessorCount, 2, MaximumWorkers))
    {
    }

    internal PairAssetResolutionScheduler(int workerCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        _queue = Channel.CreateUnbounded<WorkSlice>(new UnboundedChannelOptions
        {
            AllowSynchronousContinuations = false,
            SingleReader = false,
            SingleWriter = false,
        });
        _workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(ProcessQueueAsync))
            .ToArray();
    }

    public Task RunAsync<T>(
        IReadOnlyList<T> items,
        Func<T, string> getKey,
        Action<T> action,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(getKey);
        ArgumentNullException.ThrowIfNull(action);
        if (items.Count == 0)
        {
            return Task.CompletedTask;
        }

        var laneCount = Math.Min(items.Count, _workers.Length);
        var batch = new WorkBatch<T>(items, getKey, action, token, laneCount);
        for (var lane = 0; lane < laneCount; lane++)
        {
            if (_queue.Writer.TryWrite(new WorkSlice(batch, lane)))
            {
                continue;
            }

            batch.Fail(new ObjectDisposedException(nameof(PairAssetResolutionScheduler)));
            batch.CompleteLanes(laneCount - lane);
            break;
        }

        return batch.Completion;
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await Task.WhenAll(_workers).ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var slice in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var work = slice.Batch;
            var next = work.Process(slice.FirstIndex, _hashLocks);
            if (next < 0)
            {
                work.CompleteLanes(1);
                continue;
            }

            if (!_queue.Writer.TryWrite(new WorkSlice(work, next)))
            {
                work.Fail(new ObjectDisposedException(nameof(PairAssetResolutionScheduler)));
                work.CompleteLanes(1);
            }
        }
    }

    private readonly record struct WorkSlice(IWorkBatch Batch, int FirstIndex);

    /// <summary> non-generic work batch consumed by the shared worker queue </summary>
    private interface IWorkBatch
    {
        /// <summary> Processes one slice and returns its next reserved index, or -1 when finished. </summary>
        int Process(int firstIndex, Lock[] hashLocks);

        /// <summary> records the first batch failure </summary>
        void Fail(Exception exception);

        /// <summary> releases scheduled lanes that will perform no more work </summary>
        void CompleteLanes(int count);
    }

    private sealed class WorkBatch<T>(
        IReadOnlyList<T> items,
        Func<T, string> getKey,
        Action<T> action,
        CancellationToken token,
        int laneCount) : IWorkBatch
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly BatchTiming? _timing = OperationTimingProfile.Current is { } profile ? new(profile) : null;
        private Exception? _failure;
        private int _lastReservedIndex = laneCount - 1;
        private int _remainingLanes = laneCount;

        public Task Completion => _completion.Task;

        public int Process(int firstIndex, Lock[] hashLocks)
        {
            if (_timing is null)
                return ProcessSlice(firstIndex, hashLocks);

            _timing.Transition(1, 0);
            try
            {
                using var scope = _timing.Activate();
                return ProcessSlice(firstIndex, hashLocks);
            }
            finally
            {
                _timing.Transition(-1, 0);
            }
        }

        private int ProcessSlice(int index, Lock[] hashLocks)
        {
            for (var count = 0; count < WorkQuantum; count++)
            {
                if (Volatile.Read(ref _failure) is not null)
                {
                    return -1;
                }

                try
                {
                    token.ThrowIfCancellationRequested();
                    var item = items[index];
                    var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(getKey(item) ?? string.Empty);
                    lock (hashLocks[(int)((uint)hash % HashLockCount)])
                    {
                        token.ThrowIfCancellationRequested();
                        if (_timing is null)
                        {
                            action(item);
                        }
                        else
                        {
                            _timing.RunLookup(action, item);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Fail(ex);
                    return -1;
                }

                index = Interlocked.Increment(ref _lastReservedIndex);
                if (index >= items.Count)
                    return -1;
            }

            return index;
        }

        public void Fail(Exception exception)
            => Interlocked.CompareExchange(ref _failure, exception, null);

        public void CompleteLanes(int count)
        {
            if (Interlocked.Add(ref _remainingLanes, -count) != 0)
            {
                return;
            }

            var failure = Volatile.Read(ref _failure);
            _timing?.Finish();
            if (failure is OperationCanceledException && token.IsCancellationRequested)
            {
                _completion.TrySetCanceled(token);
            }
            else if (failure is not null)
            {
                _completion.TrySetException(failure);
            }
            else
            {
                _completion.TrySetResult();
            }
        }
    }

    private sealed class BatchTiming(OperationTimingProfile profile)
    {
        private readonly Lock _lock = new();
        private long _last = Stopwatch.GetTimestamp();
        private long _queueTicks, _dispatchTicks, _lookupTicks;
        private int _workers, _lookups;

        public IDisposable Activate() => OperationTimingProfile.Activate(profile);

        public void RunLookup<T>(Action<T> action, T item)
        {
            Transition(0, 1);
            try
            {
                action(item);
            }
            finally
            {
                Transition(0, -1);
            }
        }

        public void Transition(int workers, int lookups)
        {
            lock (_lock)
            {
                var now = Stopwatch.GetTimestamp();
                var elapsed = now - _last;
                if (_lookups > 0)
                    _lookupTicks += elapsed;
                else if (_workers > 0)
                    _dispatchTicks += elapsed;
                else
                    _queueTicks += elapsed;
                _last = now;
                _workers += workers;
                _lookups += lookups;
            }
        }

        public void Finish()
        {
            Transition(0, 0);
            profile.RecordTicks("resolve.queue", _queueTicks);
            profile.RecordTicks("resolve.dispatch", _dispatchTicks);
            profile.RecordTicks("resolve.lookup", _lookupTicks);
        }
    }
}
