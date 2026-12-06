using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class AssetProcessingQueue : IDisposable
{
    private const int ForegroundBurstLimit = 8;
    private const int LogThresholdMs = 500;
    private const int WarnThresholdMs = 5000;
    private static readonly TimeSpan WorkerRestartDelay = TimeSpan.FromMilliseconds(500);

    private readonly Queue<WorkItem> _foregroundQueue = [];
    private readonly Queue<WorkItem> _backgroundQueue = [];
    private readonly SemaphoreSlim _workAvailable = new(0);
    private readonly ILogger _logger;
    private readonly string _name;
    private readonly Lock _queueGate = new();
    private readonly Lock _workerGate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<int, WorkerRegistration> _workers = [];
    private Task? _shutdownTask;
    private int _activeWorkers;
    private int _disposeState;
    private int _nextWorkerIndex;

    public AssetProcessingQueue(ILogger logger, string name, int workerCount = 2)
    {
        _logger = logger;
        _name = string.IsNullOrWhiteSpace(name) ? "LightlessSync.AssetProcessing" : name;
        UpdateWorkerCount(workerCount);
    }

    public Task Enqueue(
        Func<CancellationToken, Task> work,
        CancellationToken token = default,
        string? label = null,
        AssetProcessingPriority priority = AssetProcessingPriority.Background)
    {
        var completion = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        if (token.IsCancellationRequested)
        {
            completion.TrySetCanceled(token);
            return completion.Task;
        }

        lock (_queueGate)
        {
            if (Volatile.Read(ref _disposeState) != 0)
            {
                completion.TrySetException(new ObjectDisposedException(nameof(AssetProcessingQueue)));
                return completion.Task;
            }

            var item = new WorkItem(work, token, completion, label ?? "<unnamed>", Stopwatch.GetTimestamp());
            GetQueue(priority).Enqueue(item);
            _workAvailable.Release();
        }

        return completion.Task;
    }

    public AssetProcessingQueueMetrics GetMetrics()
    {
        int pendingCount;
        lock (_queueGate)
            pendingCount = _foregroundQueue.Count + _backgroundQueue.Count;

        return new(pendingCount, Volatile.Read(ref _activeWorkers), GetConfiguredWorkerCount());
    }

    public void UpdateWorkerCount(int workerCount)
    {
        var resolvedWorkerCount = Math.Max(1, workerCount);

        lock (_workerGate)
        {
            if (Volatile.Read(ref _disposeState) != 0)
            {
                return;
            }

            var runningWorkers = _workers.Values
                .Where(static worker => !worker.StopSource.IsCancellationRequested)
                .OrderByDescending(static worker => worker.WorkerIndex)
                .ToList();

            if (resolvedWorkerCount > runningWorkers.Count)
            {
                var toAdd = resolvedWorkerCount - runningWorkers.Count;
                for (var i = 0; i < toAdd; i++)
                {
                    StartWorkerUnsafe();
                }

                return;
            }

            if (resolvedWorkerCount >= runningWorkers.Count)
            {
                return;
            }

            for (int index = 0; index < runningWorkers.Count - resolvedWorkerCount; ++index)
                runningWorkers[index].StopSource.Cancel();
        }
    }

    private int GetConfiguredWorkerCount()
    {
        lock (_workerGate)
        {
            return _workers.Values.Count(static worker => !worker.StopSource.IsCancellationRequested);
        }
    }

    private void StartWorkerUnsafe()
    {
        var workerIndex = ++_nextWorkerIndex;
        var stopSource = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var worker = new Thread(() => RunSupervisedWorker(workerIndex, stopSource.Token))
        {
            IsBackground = true,
            Name = $"{_name}#{workerIndex}"
        };

        _workers[workerIndex] = new WorkerRegistration(workerIndex, worker, stopSource);
        worker.Start();
    }

    private void RunSupervisedWorker(int workerIndex, CancellationToken token)
    {
        try
        {
            QueueWorkerSupervisor.RunSupervisedWorkerAsync(
                    _logger,
                    _name,
                    workerIndex,
                    WorkerRestartDelay,
                    token,
                    (_, workerToken) => RunWorkerAsync(workerToken),
                    () => ShouldStopWorkers() || token.IsCancellationRequested)
                .GetAwaiter()
                .GetResult();
        }
        finally
        {
            lock (_workerGate)
            {
                if (_workers.Remove(workerIndex, out var registration))
                {
                    registration.StopSource.Dispose();
                }
            }
        }
    }

    private Task RunWorkerAsync(CancellationToken token)
    {
        var foregroundBurst = 0;
        try
        {
            while (true)
            {
                _workAvailable.Wait(token);
                if (!TryDequeue(ref foregroundBurst, out var item))
                    continue;

                if (!item.TryStart())
                    continue;

                if (item.Token.IsCancellationRequested)
                {
                    item.Completion.TrySetCanceled(item.Token);
                    continue;
                }

                var queuedMs = Stopwatch.GetElapsedTime(item.EnqueuedAt).TotalMilliseconds;
                if (queuedMs >= WarnThresholdMs)
                {
                    _logger.LogWarning("Asset queue {Queue} waited {QueuedMs:0}ms before running {Label}.", _name, queuedMs, item.Label);
                }
                else if (queuedMs >= LogThresholdMs && _logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Asset queue {Queue} waited {QueuedMs:0}ms before running {Label}.", _name, queuedMs, item.Label);
                }

                var startTimestamp = Stopwatch.GetTimestamp();
                using CancellationTokenSource workCancellation = CancellationTokenSource.CreateLinkedTokenSource(item.Token, _disposeCts.Token);
                Interlocked.Increment(ref _activeWorkers);
                try
                {
                    workCancellation.Token.ThrowIfCancellationRequested();
                    item.Work!(workCancellation.Token).GetAwaiter().GetResult();
                    item.Completion.TrySetResult(null);
                }
                catch (OperationCanceledException ex)
                {
                    var canceledToken = ex.CancellationToken.IsCancellationRequested ? ex.CancellationToken : workCancellation.Token;
                    item.Completion.TrySetCanceled(canceledToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Asset processing job failed.");
                    item.Completion.TrySetException(ex);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeWorkers);
                    var durationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                    if (durationMs >= WarnThresholdMs)
                    {
                        _logger.LogWarning("Asset queue {Queue} job {Label} took {DurationMs:0}ms.", _name, item.Label, durationMs);
                    }
                    else if (durationMs >= LogThresholdMs && _logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Asset queue {Queue} job {Label} took {DurationMs:0}ms.", _name, item.Label, durationMs);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || ShouldStopWorkers())
        {
        }

        return Task.CompletedTask;
    }

    private bool ShouldStopWorkers()
        => Volatile.Read(ref _disposeState) != 0;

    private Queue<WorkItem> GetQueue(AssetProcessingPriority priority)
        => priority == AssetProcessingPriority.Foreground ? _foregroundQueue : _backgroundQueue;

    private bool TryDequeue(ref int foregroundBurst, [NotNullWhen(true)] out WorkItem? item)
    {
        lock (_queueGate)
        {
            if (foregroundBurst >= ForegroundBurstLimit && _backgroundQueue.TryDequeue(out item))
            {
                foregroundBurst = 0;
                return true;
            }

            if (_foregroundQueue.TryDequeue(out item))
            {
                foregroundBurst++;
                return true;
            }

            if (_backgroundQueue.TryDequeue(out item))
            {
                foregroundBurst = 0;
                return true;
            }

            return false;
        }
    }

    public Task ShutdownAsync()
    {
        lock (_queueGate)
        {
            if (_shutdownTask is not null)
                return _shutdownTask;

            Interlocked.Exchange(ref _disposeState, 1);
            List<WorkItem> pending = [.. _foregroundQueue, .. _backgroundQueue];
            _foregroundQueue.Clear();
            _backgroundQueue.Clear();
            return _shutdownTask = Task.Run(() => StopWorkersAsync(pending));
        }
    }

    private async Task StopWorkersAsync(List<WorkItem> pending)
    {
        try
        {
            await ShutdownSequence.RunAsync(_disposeCts.CancelAsync, () =>
            {
                foreach (WorkItem item in pending)
                {
                    item.CancelQueued(_disposeCts.Token);
                    item.DisposeCancellation();
                }

                return Task.CompletedTask;
            }, () =>
            {
                List<Thread> workers;
                lock (_workerGate)
                    workers = _workers.Values.Select(static worker => worker.Thread).ToList();

                foreach (Thread worker in workers)
                    worker.Join();

                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        finally
        {
            _disposeCts.Dispose();
            _workAvailable.Dispose();
        }
    }

    public void Dispose()
        => ShutdownAsync().GetAwaiter().GetResult();

    private readonly record struct WorkerRegistration(
        int WorkerIndex,
        Thread Thread,
        CancellationTokenSource StopSource);

    private sealed class WorkItem
    {
        private readonly CancellationTokenRegistration _cancellation;
        private int _state;

        public Func<CancellationToken, Task>? Work { get; private set; }
        public CancellationToken Token { get; }
        public TaskCompletionSource<object?> Completion { get; }
        public string Label { get; }
        public long EnqueuedAt { get; }

        public WorkItem(Func<CancellationToken, Task> work, CancellationToken token,
            TaskCompletionSource<object?> completion, string label, long enqueuedAt)
        {
            Work = work;
            Token = token;
            Completion = completion;
            Label = label;
            EnqueuedAt = enqueuedAt;
            _cancellation = token.UnsafeRegister(static state =>
            {
                var item = (WorkItem)state!;
                item.CancelQueued(item.Token);
            }, this);
        }

        public bool TryStart()
        {
            var started = Interlocked.CompareExchange(ref _state, 1, 0) == 0;
            DisposeCancellation();
            return started;
        }

        public void CancelQueued(CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0)
                return;

            Work = null;
            Completion.TrySetCanceled(token);
        }

        public void DisposeCancellation() => _cancellation.Dispose();
    }
}

public enum AssetProcessingPriority
{
    Background,
    Foreground,
}

public readonly record struct AssetProcessingQueueMetrics(
    int PendingCount,
    int ActiveCount,
    int WorkerCount);

internal readonly record struct AssetOptimizationJob(string Hash, Task<bool> Completion)
{
    internal bool HasNewOutput => Completion.IsCompletedSuccessfully && Completion.Result;

    internal static Task WaitForPendingAsync(IEnumerable<Task> jobs, CancellationToken token)
        => Task.WhenAll(jobs.Where(static job => !job.IsCompleted)).WaitAsync(token);
}