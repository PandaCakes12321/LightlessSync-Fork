using LightlessSync.Services.Diagnostics;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> bounds asset resolution work across all active pairs </summary>
internal sealed class PairAssetResolutionScheduler : IAsyncDisposable
{
    private const int MaximumWorkers = 8;
    private const int HashStripeCount = 64;
    private const int WorkQuantum = 8;

    private readonly Channel<WorkSlice> _queue;
    private readonly HashStripe[] _stripes = Enumerable.Range(0, HashStripeCount).Select(static _ => new HashStripe()).ToArray();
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
            if (!TryEnqueue(new WorkSlice(batch, lane), laneCount - lane))
                break;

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
            var next = work.Process(slice, this);
            if (next.Index < 0)
                work.CompleteLanes(1);
            else if (next.WaitingOn.Stripe is { } stripe)
                stripe.Park(new WorkSlice(work, next.Index, next.WaitingOn), this);
            else
                TryEnqueue(new WorkSlice(work, next.Index));
        }
    }

    private bool TryEnqueue(WorkSlice slice, int lanesOnFailure = 1)
    {
        if (_queue.Writer.TryWrite(slice))
            return true;

        slice.Batch.Fail(new ObjectDisposedException(nameof(PairAssetResolutionScheduler)));
        slice.Batch.CompleteLanes(lanesOnFailure);
        return false;
    }

    private HashStripe GetStripe(string key)
        => _stripes[(int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % HashStripeCount)];

    private readonly record struct HashReservation(string Key, HashStripe? Stripe);
    private readonly record struct WorkSlice(IWorkBatch Batch, int FirstIndex, HashReservation Reservation = default);
    private readonly record struct WorkContinuation(int Index, HashReservation WaitingOn = default)
    {
        public static readonly WorkContinuation Finished = new(-1);
    }

    private struct ParkedLane(WorkSlice slice)
    {
        public readonly WorkSlice Slice = slice;
        public CancellationTokenRegistration Registration;
    }

    private sealed class HashStripe
    {
        private readonly Lock _sync = new();
        private readonly List<ActiveHash> _active = [];
        private LinkedList<ParkedLane>? _idleWaiters;

        private struct ActiveHash(string key)
        {
            public readonly string Key = key;
            public LinkedList<ParkedLane>? Waiting;
        }

        public bool TryEnter(string key)
        {
            lock (_sync)
            {
                if (FindActiveHash(key) >= 0)
                    return false;
                _active.Add(new ActiveHash(key));
                return true;
            }
        }

        public void Park(WorkSlice slice, PairAssetResolutionScheduler scheduler)
        {
            var token = slice.Batch.CancellationToken;
            if (token.IsCancellationRequested)
            {
                slice.Batch.CompleteStoppedLane();
                return;
            }

            lock (_sync)
            {
                var key = slice.Reservation.Key;
                var index = FindActiveHash(key);
                if (index >= 0)
                {
                    var node = new LinkedListNode<ParkedLane>(new(slice));
                    if (!slice.Batch.TryTrackParkedLane(node))
                    {
                        slice.Batch.CompleteStoppedLane();
                        return;
                    }

                    ref var active = ref CollectionsMarshal.AsSpan(_active)[index];
                    if (active.Waiting is null)
                    {
                        active.Waiting = _idleWaiters ?? new LinkedList<ParkedLane>();
                        _idleWaiters = null;
                    }
                    active.Waiting.AddLast(node);
                    node.ValueRef.Registration = token.UnsafeRegister(static state =>
                    {
                        var waiter = (LinkedListNode<ParkedLane>)state!;
                        waiter.ValueRef.Slice.Reservation.Stripe!.Retire(waiter);
                    }, node);
                    return;
                }

                _active.Add(new ActiveHash(key));
            }

            if (!scheduler.TryEnqueue(slice))
                Release(slice.Reservation.Key, scheduler);
        }

        public void Release(string key, PairAssetResolutionScheduler scheduler)
        {
            while (true)
            {
                LinkedListNode<ParkedLane> next;
                lock (_sync)
                {
                    var index = FindActiveHash(key);
                    var waiting = _active[index].Waiting;
                    if (waiting?.First is not { } node)
                    {
                        if (waiting is not null)
                            _idleWaiters ??= waiting;
                        _active.RemoveAt(index);
                        return;
                    }
                    next = node;
                    waiting.RemoveFirst();
                }

                if (scheduler.TryEnqueue(Untrack(next)))
                    return;
            }
        }

        public void Retire(LinkedListNode<ParkedLane> waiter)
        {
            lock (_sync)
            {
                if (waiter.List is not { } waiting)
                    return;
                waiting.Remove(waiter);
            }

            Untrack(waiter).Batch.CompleteStoppedLane();
        }

        private static WorkSlice Untrack(LinkedListNode<ParkedLane> waiter)
        {
            var lane = waiter.Value;
            lane.Slice.Batch.UntrackParkedLane(waiter);
            lane.Registration.Unregister();
            return lane.Slice;
        }

        private int FindActiveHash(string key)
        {
            var active = CollectionsMarshal.AsSpan(_active);
            for (var index = 0; index < active.Length; index++)
                if (string.Equals(active[index].Key, key, StringComparison.OrdinalIgnoreCase))
                    return index;
            return -1;
        }
    }

    /// <summary> non-generic work batch consumed by the shared worker queue </summary>
    private interface IWorkBatch
    {
        /// <summary> Cancellation shared by all lanes in this batch. </summary>
        CancellationToken CancellationToken { get; }

        /// <summary> Processes a slice and returns its next index or whether the lane finished or is waiting for a hash. </summary>
        WorkContinuation Process(WorkSlice slice, PairAssetResolutionScheduler scheduler);

        /// <summary> records the first batch failure </summary>
        void Fail(Exception exception);

        /// <summary> Tracks a lane while it waits for another batch to release a hash. </summary>
        bool TryTrackParkedLane(LinkedListNode<ParkedLane> waiter);

        /// <summary> Stops tracking a lane after the stripe takes it or removes it. </summary>
        void UntrackParkedLane(LinkedListNode<ParkedLane> waiter);

        /// <summary> Completes a lane dropped after cancellation or batch failure. </summary>
        void CompleteStoppedLane();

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
        private List<LinkedListNode<ParkedLane>>? _parkedLanes;
        private int _lastReservedIndex = laneCount - 1;
        private int _remainingLanes = laneCount;

        public Task Completion => _completion.Task;
        public CancellationToken CancellationToken => token;

        public WorkContinuation Process(WorkSlice slice, PairAssetResolutionScheduler scheduler)
        {
            if (_timing is null)
                return ProcessSlice(slice, scheduler);

            _timing.Transition(1, 0);
            try
            {
                using var scope = _timing.Activate();
                return ProcessSlice(slice, scheduler);
            }
            finally
            {
                _timing.Transition(-1, 0);
            }
        }

        private WorkContinuation ProcessSlice(WorkSlice slice, PairAssetResolutionScheduler scheduler)
        {
            int index = slice.FirstIndex;
            HashReservation reservation = slice.Reservation;
            for (var count = 0; count < WorkQuantum; count++)
            {
                try
                {
                    if (Volatile.Read(ref _failure) is not null)
                        return WorkContinuation.Finished;
                    token.ThrowIfCancellationRequested();
                    var item = items[index];
                    if (reservation.Stripe is null)
                    {
                        var key = getKey(item) ?? string.Empty;
                        var stripe = scheduler.GetStripe(key);
                        var candidate = new HashReservation(key, stripe);
                        if (!stripe.TryEnter(key))
                            return new WorkContinuation(index, candidate);
                        reservation = candidate;
                    }

                    token.ThrowIfCancellationRequested();
                    if (_timing is null)
                        action(item);
                    else
                        _timing.RunLookup(action, item);
                }
                catch (Exception ex)
                {
                    Fail(ex);
                    return WorkContinuation.Finished;
                }
                finally
                {
                    reservation.Stripe?.Release(reservation.Key, scheduler);
                    reservation = default;
                }

                index = Interlocked.Increment(ref _lastReservedIndex);
                if (index >= items.Count)
                    return WorkContinuation.Finished;
            }

            return new WorkContinuation(index);
        }

        public void Fail(Exception exception)
        {
            if (Interlocked.CompareExchange(ref _failure, exception, null) is not null
                || Volatile.Read(ref _parkedLanes) is not { } lanes)
                return;

            while (true)
            {
                LinkedListNode<ParkedLane> waiter;
                lock (lanes)
                {
                    if (lanes.Count == 0)
                        return;
                    waiter = lanes[^1];
                    lanes.RemoveAt(lanes.Count - 1);
                }

                waiter.ValueRef.Slice.Reservation.Stripe!.Retire(waiter);
            }
        }

        public bool TryTrackParkedLane(LinkedListNode<ParkedLane> waiter)
        {
            var lanes = LazyInitializer.EnsureInitialized(ref _parkedLanes);
            lock (lanes)
            {
                if (Volatile.Read(ref _failure) is not null)
                    return false;
                lanes.Add(waiter);
                return true;
            }
        }

        public void UntrackParkedLane(LinkedListNode<ParkedLane> waiter)
        {
            var lanes = _parkedLanes!;
            lock (lanes)
                lanes.Remove(waiter);
        }

        public void CompleteStoppedLane()
        {
            if (token.IsCancellationRequested)
                Interlocked.CompareExchange(ref _failure, new OperationCanceledException(token), null);
            CompleteLanes(1);
        }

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
