using LightlessSync.Services.Diagnostics;
using LightlessSync.WebAPI.Files.Models;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LightlessSync.WebAPI.Files;

/// <summary> limits concurrent transfers and schedules waiting sessions fairly within each priority </summary>
/// <param name="getMaxSlots"> reads the current configured limit without changing it. </param>
internal sealed class DownloadTransferScheduler(Func<int> getMaxSlots) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly SessionWaitQueue _highPriority = new();
    private readonly SessionWaitQueue _normalPriority = new();
    private readonly ConcurrencyMetrics _metrics = new();
    private int _maxSlots = Math.Max(1, getMaxSlots());
    private int _activeTransfers;
    private bool _disposed;

    public int UsedSlots
    {
        get { lock (_lock) return _activeTransfers; }
    }

    public ConcurrencyLimiterSnapshot GetMetrics()
    {
        lock (_lock) return _metrics.Snapshot(_maxSlots);
    }

    public void ResetMetrics()
    {
        lock (_lock) _metrics.Reset();
    }

    public Task WaitAsync(Guid sessionId, DownloadPriority priority, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Task.FromCanceled(token);

        long waitStarted = Stopwatch.GetTimestamp();
        List<Waiter>? grants;
        Task wait;
        lock (_lock)
        {
            if (_disposed)
                return Task.FromException(new ObjectDisposedException(nameof(DownloadTransferScheduler)));

            grants = RefreshLimitLocked();
            if (_activeTransfers < _maxSlots && !HasWaiters)
            {
                AcquireLocked(waitStarted);
                wait = Task.CompletedTask;
            }
            else
            {
                var waiter = new Waiter(this, token, waitStarted);
                var queue = priority == DownloadPriority.High ? _highPriority : _normalPriority;
                queue.Enqueue(sessionId, waiter);
                _metrics.EnterQueue();
                waiter.Registration = token.UnsafeRegister(static state => ((Waiter)state!).Cancel(), waiter);
                wait = waiter.Task;
            }
        }
        Complete(grants);
        return wait;
    }

    public void Release()
    {
        Waiter? grant;
        lock (_lock)
        {
            if (_disposed)
                return;

            if (_activeTransfers > 0)
            {
                _activeTransfers--;
                _metrics.Released();
            }
            grant = GrantNextLocked();
        }

        Complete(grant);
    }

    public void RefreshLimit()
    {
        List<Waiter>? grants;
        lock (_lock)
        {
            if (_disposed)
                return;

            grants = RefreshLimitLocked();
        }

        Complete(grants);
    }

    private List<Waiter>? RefreshLimitLocked()
    {
        int desired = Math.Max(1, getMaxSlots());
        if (_maxSlots == desired)
            return null;

        _maxSlots = desired;
        List<Waiter>? grants = null;
        while (GrantNextLocked() is { } grant)
            (grants ??= []).Add(grant);
        return grants;
    }

    public void Dispose()
    {
        List<Waiter> pending = [];
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            while (TakeNextLocked() is { } waiter)
                pending.Add(waiter);
        }

        foreach (var waiter in pending)
        {
            waiter.CompleteCancellation();
            waiter.Registration.Dispose();
        }
    }

    private void CancelWaiter(Waiter waiter)
    {
        lock (_lock)
        {
            if (waiter.Session is not { } session)
                return;
            session.Queue.Remove(waiter);
            _metrics.LeaveQueue();
        }
        waiter.CompleteCancellation();
    }

    private bool HasWaiters
        => _highPriority.HasWaiters || _normalPriority.HasWaiters;

    private void AcquireLocked(long waitStarted)
    {
        _activeTransfers++;
        _metrics.Acquired(waitStarted);
    }

    private Waiter? GrantNextLocked()
    {
        if (_activeTransfers >= _maxSlots)
            return null;

        var waiter = TakeNextLocked();
        if (waiter is not null)
            AcquireLocked(waiter.WaitStarted);
        return waiter;
    }

    private Waiter? TakeNextLocked()
    {
        var waiter = _highPriority.TryDequeue() ?? _normalPriority.TryDequeue();
        if (waiter is not null)
            _metrics.LeaveQueue();
        return waiter;
    }

    private static void Complete(Waiter? waiter)
    {
        if (waiter is null)
            return;

        waiter.Registration.Unregister();
        waiter.TrySetResult();
    }

    private static void Complete(List<Waiter>? grants)
    {
        if (grants is null)
            return;

        foreach (var waiter in grants)
            Complete(waiter);
    }

    private sealed class SessionWaitQueue
    {
        private readonly Dictionary<Guid, Session> _sessions = [];
        private Session? _nextSession;

        public bool HasWaiters => _nextSession is not null;

        public void Enqueue(Guid sessionId, Waiter waiter)
        {
            ref var session = ref CollectionsMarshal.GetValueRefOrAddDefault(_sessions, sessionId, out _);
            if (session is null)
            {
                session = new(this, sessionId);
                if (_nextSession is { } first)
                {
                    session.Next = first;
                    session.Previous = first.Previous;
                    first.Previous.Next = session;
                    first.Previous = session;
                }
                else
                {
                    _nextSession = session;
                }
            }

            waiter.Session = session;
            waiter.Previous = session.Last;
            if (session.Last is { } last)
                last.Next = waiter;
            else
                session.First = waiter;
            session.Last = waiter;
        }

        public Waiter? TryDequeue()
        {
            if (_nextSession is not { } session)
                return null;

            Waiter waiter = session.First!;
            Remove(waiter);
            if (session.First is not null)
                _nextSession = session.Next;
            return waiter;
        }

        public void Remove(Waiter waiter)
        {
            var session = waiter.Session!;
            if (waiter.Previous is { } previous)
                previous.Next = waiter.Next;
            else
                session.First = waiter.Next;
            if (waiter.Next is { } next)
                next.Previous = waiter.Previous;
            else
                session.Last = waiter.Previous;
            waiter.Session = null;
            waiter.Previous = null;
            waiter.Next = null;

            if (session.First is null)
            {
                _sessions.Remove(session.Id);
                if (ReferenceEquals(session, session.Next))
                {
                    _nextSession = null;
                }
                else
                {
                    if (ReferenceEquals(_nextSession, session))
                        _nextSession = session.Next;
                    session.Previous.Next = session.Next;
                    session.Next.Previous = session.Previous;
                }
            }
        }
    }

    private sealed class Session
    {
        public readonly SessionWaitQueue Queue;
        public readonly Guid Id;
        public Session Previous;
        public Session Next;
        public Waiter? First;
        public Waiter? Last;

        public Session(SessionWaitQueue queue, Guid id)
        {
            Queue = queue;
            Id = id;
            Previous = Next = this;
        }
    }

    private sealed class Waiter(DownloadTransferScheduler owner, CancellationToken token, long waitStarted)
        : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public long WaitStarted { get; } = waitStarted;
        public CancellationTokenRegistration Registration { get; set; }
        public Session? Session;
        public Waiter? Previous;
        public Waiter? Next;
        public void Cancel() => owner.CancelWaiter(this);
        public void CompleteCancellation() => TrySetCanceled(token);
    }
}
