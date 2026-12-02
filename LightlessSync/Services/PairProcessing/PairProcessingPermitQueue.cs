using System.Runtime.CompilerServices;

namespace LightlessSync.Services.PairProcessing;

internal interface IPairProcessingLease : IAsyncDisposable
{
    bool OverlapsSettlement { get; }

    void BeginSettlement();
}

internal sealed class PairProcessingPermitQueue : IDisposable
{
    private const int ApplicationGrantBurst = 2;

    private readonly Lock _lock = new();
    private readonly WaitQueue _downloads = new();
    private readonly WaitQueue _shortDownloads = new();
    private readonly WaitQueue _applications = new();
    private long _waiterOrder;
    private int _downloadLimit;
    private int _applicationLimit;
    private int _combinedLimit;
    private int _activeDownloads;
    private int _activeApplications;
    private int _settlingApplications;
    private int _applicationGrantsSinceDownload;
    private bool _downloadHeadOwed;
    private bool _overlapInUse;
    private bool _enabled;
    private bool _disposed;

    public PairProcessingPermitQueue(int laneLimit, int combinedLimit, bool enabled = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(laneLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(combinedLimit, 1);
        _downloadLimit = laneLimit;
        _applicationLimit = laneLimit;
        _combinedLimit = combinedLimit;
        _enabled = enabled;
    }

    public ValueTask<IPairProcessingLease> AcquireAsync(PairProcessingWorkKind kind, CancellationToken token,
        bool shortDownload = false)
    {
        Waiter waiter;
        GrantBatch grants;
        lock (_lock)
        {
            if (_disposed || !_enabled)
                return ValueTask.FromResult<IPairProcessingLease>(Lease.Bypass);
            if (token.IsCancellationRequested)
                return ValueTask.FromCanceled<IPairProcessingLease>(token);

            if (!HasWaitingDownloads && _applications.Count == 0 && HasLaneCapacity(kind)
                && (HasSharedCapacity || (kind == PairProcessingWorkKind.Application && CanOverlapSettlement)))
            {
                return ValueTask.FromResult<IPairProcessingLease>(ReserveUnsafe(kind));
            }

            var queue = kind != PairProcessingWorkKind.Download ? _applications
                : shortDownload ? _shortDownloads : _downloads;
            waiter = new Waiter(this, ++_waiterOrder);
            queue.Enqueue(waiter);
            waiter.Registration = token.UnsafeRegister(static (state, canceledToken) => ((Waiter)state!).Cancel(canceledToken), waiter);
            grants = GrantAvailableUnsafe();
        }

        grants.Complete();
        return new ValueTask<IPairProcessingLease>(waiter.Task);
    }

    public PairProcessingLimiterSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new PairProcessingLimiterSnapshot(
                _enabled,
                _downloadLimit,
                _applicationLimit,
                _combinedLimit,
                _activeDownloads,
                _activeApplications,
                _downloads.Count + _shortDownloads.Count,
                _applications.Count)
            {
                SettlingApplications = _settlingApplications,
            };
        }
    }

    public void Configure(int downloadLimit, int applicationLimit, int combinedLimit, bool enabled)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(downloadLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(applicationLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(combinedLimit, 1);

        GrantBatch grants = default;
        List<Waiter>? bypassed = null;
        lock (_lock)
        {
            if (_disposed)
                return;

            _downloadLimit = downloadLimit;
            _applicationLimit = applicationLimit;
            _combinedLimit = combinedLimit;
            _enabled = enabled;
            if (enabled)
                grants = GrantAvailableUnsafe();
            else
                bypassed = DrainWaitersUnsafe();
        }

        grants.Complete();
        if (bypassed is not null)
        {
            foreach (var waiter in bypassed)
                waiter.Complete(Lease.Bypass);
        }
    }

    public void Dispose()
    {
        List<Waiter>? waiters;
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _enabled = false;
            waiters = DrainWaitersUnsafe();
        }

        if (waiters is not null)
            foreach (var waiter in waiters)
                waiter.CompleteDisposed();
    }

    private void BeginSettlement(Lease lease)
    {
        GrantBatch grants;
        lock (_lock)
        {
            if (lease.Kind != PairProcessingWorkKind.Application || lease.IsReleased || lease.IsSettling)
                return;

            lease.IsSettling = true;
            _activeApplications--;
            _settlingApplications++;
            grants = _applications.Count == 0 ? default : GrantAvailableUnsafe();
        }

        grants.Complete();
    }

    private void Release(Lease lease)
    {
        GrantBatch grants;
        lock (_lock)
        {
            if (lease.IsReleased)
                return;

            lease.MarkReleased();
            if (lease.OverlapsSettlement)
                _overlapInUse = false;

            if (lease.Kind == PairProcessingWorkKind.Download)
                _activeDownloads--;
            else if (lease.IsSettling)
                _settlingApplications--;
            else
                _activeApplications--;

            grants = GrantAvailableUnsafe();
        }

        grants.Complete();
    }

    private GrantBatch GrantAvailableUnsafe()
    {
        Grant? first = null;
        List<Grant>? remaining = null;
        while (SelectNextKindUnsafe() is { } kind)
        {
            var bypassedHead = false;
            var queue = kind == PairProcessingWorkKind.Download ? SelectDownloadQueueUnsafe(out bypassedHead) : _applications;
            var waiter = queue.First!;
            queue.Remove(waiter);
            var grant = new Grant(waiter, ReserveUnsafe(kind, bypassedHead));
            if (first is null)
                first = grant;
            else
                (remaining ??= []).Add(grant);
        }

        return new GrantBatch(first, remaining);
    }

    private Lease ReserveUnsafe(PairProcessingWorkKind kind, bool bypassedDownloadHead = false)
    {
        var overlapsSettlement = !HasSharedCapacity;
        _overlapInUse |= overlapsSettlement;
        if (kind == PairProcessingWorkKind.Download)
        {
            _activeDownloads++;
            _applicationGrantsSinceDownload = 0;
            _downloadHeadOwed = bypassedDownloadHead;
        }
        else
        {
            _activeApplications++;
            _applicationGrantsSinceDownload = Math.Min(_applicationGrantsSinceDownload + 1, ApplicationGrantBurst);
        }

        return new Lease(this, kind, overlapsSettlement);
    }

    private bool HasSharedCapacity
        => _activeDownloads + _activeApplications + _settlingApplications
            - (_overlapInUse && _applicationLimit > 1 ? 1 : 0) < _combinedLimit;

    private bool CanOverlapSettlement
        => !_overlapInUse && _applicationLimit > 1 && _activeDownloads == 0 && _activeApplications == 0
            && _settlingApplications == _combinedLimit;

    private bool HasWaitingDownloads => _downloads.Count != 0 || _shortDownloads.Count != 0;

    private bool HasLaneCapacity(PairProcessingWorkKind kind)
        => kind == PairProcessingWorkKind.Download
            ? _activeDownloads < _downloadLimit
            : _activeApplications < _applicationLimit;

    private PairProcessingWorkKind? SelectNextKindUnsafe()
    {
        if (!_enabled || _disposed || (!HasWaitingDownloads && _applications.Count == 0))
            return null;

        if (!HasSharedCapacity)
        {
            return CanOverlapSettlement && !HasWaitingDownloads && _applications.Count != 0
                ? PairProcessingWorkKind.Application
                : null;
        }

        var canDownload = HasWaitingDownloads && HasLaneCapacity(PairProcessingWorkKind.Download);
        var canApply = _applications.Count != 0 && HasLaneCapacity(PairProcessingWorkKind.Application);
        if (canDownload && canApply)
        {
            return _applicationGrantsSinceDownload < ApplicationGrantBurst
                ? PairProcessingWorkKind.Application
                : PairProcessingWorkKind.Download;
        }

        if (canApply)
            return PairProcessingWorkKind.Application;

        return canDownload ? PairProcessingWorkKind.Download : null;
    }

    private void CancelWaiter(Waiter waiter, CancellationToken token)
    {
        GrantBatch grants = default;
        lock (_lock)
        {
            if (waiter.Queue is not { } queue)
                return;

            queue.Remove(waiter);
            if (queue != _applications && CanOverlapSettlement && _applications.Count != 0)
                grants = GrantAvailableUnsafe();
        }

        waiter.TrySetCanceled(token);
        grants.Complete();
    }

    private WaitQueue SelectDownloadQueueUnsafe(out bool bypassedHead)
    {
        bypassedHead = false;
        if (_shortDownloads.First is not { } shortDownload)
            return _downloads;
        if (_downloads.First is not { } oldest || shortDownload.Order < oldest.Order)
            return _shortDownloads;

        bypassedHead = !_downloadHeadOwed;
        return bypassedHead ? _shortDownloads : _downloads;
    }

    private List<Waiter>? DrainWaitersUnsafe()
    {
        _downloadHeadOwed = false;
        int count = _downloads.Count + _shortDownloads.Count + _applications.Count;
        if (count == 0)
            return null;

        List<Waiter> waiters = new(count);
        Drain(_downloads);
        Drain(_shortDownloads);
        Drain(_applications);
        return waiters;

        void Drain(WaitQueue queue)
        {
            while (queue.First is { } waiter)
            {
                queue.Remove(waiter);
                waiters.Add(waiter);
            }
        }
    }

    private readonly record struct GrantBatch(Grant? First, List<Grant>? Remaining)
    {
        public void Complete()
        {
            First?.Complete();
            if (Remaining is null)
                return;

            foreach (var grant in Remaining)
                grant.Complete();
        }
    }

    private readonly record struct Grant(Waiter Waiter, Lease Lease)
    {
        public void Complete() => Waiter.Complete(Lease);
    }

    private sealed class WaitQueue
    {
        private Waiter? _last;

        public Waiter? First { get; private set; }
        public int Count { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Enqueue(Waiter waiter)
        {
            waiter.Queue = this;
            waiter.Previous = _last;
            if (_last is { } last)
                last.Next = waiter;
            else
                First = waiter;
            _last = waiter;
            ++Count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Remove(Waiter waiter)
        {
            if (waiter.Previous is { } previous)
                previous.Next = waiter.Next;
            else
                First = waiter.Next;
            if (waiter.Next is { } next)
                next.Previous = waiter.Previous;
            else
                _last = waiter.Previous;
            waiter.Queue = null;
            waiter.Previous = null;
            waiter.Next = null;
            --Count;
        }
    }

    private sealed class Waiter(PairProcessingPermitQueue owner, long order)
        : TaskCompletionSource<IPairProcessingLease>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public readonly long Order = order;
        public CancellationTokenRegistration Registration;
        public WaitQueue? Queue;
        public Waiter? Previous;
        public Waiter? Next;

        public void Cancel(CancellationToken token) => owner.CancelWaiter(this, token);

        public void Complete(Lease lease)
        {
            Registration.Unregister();
            TrySetResult(lease);
        }

        public void CompleteDisposed()
        {
            Registration.Unregister();
            TrySetException(new ObjectDisposedException(nameof(PairProcessingPermitQueue)));
        }
    }

    private sealed class Lease(
        PairProcessingPermitQueue? owner,
        PairProcessingWorkKind kind,
        bool overlapsSettlement = false) : IPairProcessingLease
    {
        public static readonly Lease Bypass = new(null, PairProcessingWorkKind.Download);
        private PairProcessingPermitQueue? _owner = owner;
        public PairProcessingWorkKind Kind { get; } = kind;
        public bool OverlapsSettlement { get; } = overlapsSettlement;
        public bool IsSettling { get; set; }
        public bool IsReleased => _owner is null;

        public void BeginSettlement() => Volatile.Read(ref _owner)?.BeginSettlement(this);

        public void MarkReleased() => Volatile.Write(ref _owner, null);

        public ValueTask DisposeAsync()
        {
            Volatile.Read(ref _owner)?.Release(this);
            return ValueTask.CompletedTask;
        }
    }
}
