using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace LightlessSync.FileCache;

public sealed partial class CacheMonitor
{
    private void RequestReconciliation(ReconciliationTarget target, ReconciliationReason reason)
    {
        lock (_scanLock)
        {
            if (_disposeState != 0)
            {
                return;
            }

            _reconciliationRequests.Add(target, reason);
            StartReconciliationWorkerLocked();
        }
    }

    private void StartReconciliationWorkerLocked()
    {
        if (_scanWorkerRunning
            || !_fileCacheManager.IsInitialized
            || !_reconciliationRequests.HasPending)
        {
            return;
        }

        _scanWorkerRunning = true;
        var generation = ++_scanGeneration;
        _scanCancellationTokenSource = _scanCancellationTokenSource.CancelRecreate();
        var cancellationToken = _scanCancellationTokenSource.Token;
        _scanTask = Task.Factory.StartNew(
            () => RunReconciliationWorker(generation, cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void RunReconciliationWorker(long generation, CancellationToken cancellationToken)
    {
        var previousPriority = Thread.CurrentThread.Priority;
        var restartPendingWork = false;
        Thread.CurrentThread.Priority = ThreadPriority.Lowest;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ReconciliationRequest request;
                lock (_scanLock)
                {
                    if (!_reconciliationRequests.TryBegin(
                            NormalizeWatcherPath(_penumbra.ModDirectory),
                            out request))
                    {
                        break;
                    }
                }

                try
                {
                    WaitForScanResume(cancellationToken);
                    if (RunReconciliation(request, cancellationToken))
                    {
                        StartWatchersIfReady();
                    }
                }
                finally
                {
                    lock (_scanLock)
                    {
                        _reconciliationRequests.Complete();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // stopping cache reconciliation
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "File cache reconciliation failed");
        }
        finally
        {
            Thread.CurrentThread.Priority = previousPriority;
            lock (_scanLock)
            {
                if (_scanGeneration == generation)
                {
                    _scanWorkerRunning = false;
                    _scanTask = null;
                    Interlocked.Exchange(ref _totalFiles, 0);
                    Interlocked.Exchange(ref _totalFilesStorage, 0);
                    Interlocked.Exchange(ref _currentFileProgress, 0);
                    restartPendingWork = _disposeState == 0
                        && _fileCacheManager.IsInitialized
                        && _reconciliationRequests.HasPending;
                }
            }
        }

        if (restartPendingWork)
        {
            lock (_scanLock)
            {
                StartReconciliationWorkerLocked();
            }
        }
    }

    private bool RunReconciliation(ReconciliationRequest request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        Logger.LogDebug(
            "Starting file cache reconciliation for {Target} ({Reasons})",
            request.Target,
            request.Reasons);
        Interlocked.Exchange(ref _totalFiles, 0);
        Interlocked.Exchange(ref _totalFilesStorage, _fileCacheManager.FileCacheEntryCount);
        Interlocked.Exchange(ref _currentFileProgress, 0);

        ReconciliationRunResult result = ReconciliationRunResult.Empty;
        if (request.Target.HasFlag(ReconciliationTarget.Penumbra))
        {
            result = result.Combine(ReconcilePenumbra(cancellationToken, request.Reasons == ReconciliationReason.Retry));
        }

        if (request.Target.HasFlag(ReconciliationTarget.Cache))
        {
            result = result.Combine(ReconcileCache(cancellationToken));
        }

        var initialScanCompleted = result.Completed
            && request.Target == ReconciliationTarget.All
            && !_configService.Current.InitialScanComplete;
        if (initialScanCompleted)
        {
            _configService.Current.InitialScanComplete = true;
            _configService.Save();
            lock (_scanLock)
            {
                _startupAuditPath = NormalizeWatcherPath(_penumbra.ModDirectory);
            }
        }

        LogReconciliationSummary(
            "File cache reconciliation",
            request.Target.ToString(),
            request.Reasons.ToString(),
            started,
            result);
        return initialScanCompleted;
    }

    private ReconciliationRunResult ReconcilePenumbra(CancellationToken cancellationToken, bool isRetry)
    {
        var root = _penumbra.ModDirectory;
        var version = _penumbraChanges.BeginReconciliation(isRetry);
        string[] diskScopes;
        try
        {
            if (string.IsNullOrEmpty(root))
            {
                throw new DirectoryNotFoundException("Penumbra directory is not set");
            }

            diskScopes = [.. Directory.EnumerateDirectories(root)];
        }
        catch (Exception exception)
        {
            var status = _penumbraChanges.CompleteReconciliation(version, exception, _timeProvider.GetUtcNow());
            LogPenumbraFailures(root ?? "(not configured)", [new(root ?? "(not configured)", exception)], status);
            SchedulePenumbraWatcherProcessing();
            return ReconciliationRunResult.Failed;
        }

        _penumbraChanges.CompleteReconciliation(version, null, _timeProvider.GetUtcNow());
        var plan = PenumbraScopeReconciliationPlan.Create(diskScopes, _fileCacheManager.GetIndexedPenumbraScopePaths());
        Logger.LogDebug(
            "Reconciling {ScopeCount} Penumbra mod directories: {RemovedCount} removed, {AddedCount} added, {ExistingCount} existing",
            plan.Count,
            plan.RemovedScopes.Count,
            plan.AddedScopes.Count,
            plan.ExistingScopes.Count);

        return ReconcilePenumbraScopes(
            [.. plan.RemovedScopes, .. plan.AddedScopes, .. plan.ExistingScopes],
            cancellationToken);
    }

    private ReconciliationRunResult ReconcilePenumbraScopes(
        IReadOnlyList<string> scopes,
        CancellationToken cancellationToken)
    {
        if (scopes.Count == 0)
        {
            return ReconciliationRunResult.Empty;
        }

        ReconciliationRunResult[] results = new ReconciliationRunResult[scopes.Count];
        var nextScope = -1;
        var workerCount = Math.Min(PenumbraReconciliationWorkerCount, scopes.Count);

        void ReconcileScopes()
        {
            var previousPriority = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = ThreadPriority.Lowest;
            try
            {
                int index;
                while ((index = Interlocked.Increment(ref nextScope)) < scopes.Count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WaitForScanResume(cancellationToken);
                    var work = _penumbraChanges.BeginScope(scopes[index]);
                    results[index] = ReconcilePenumbraScope(work, cancellationToken);
                    Interlocked.Add(ref _totalFiles, results[index].FileCount);
                    Interlocked.Add(ref _currentFileProgress, results[index].FileCount);
                }
            }
            finally
            {
                Thread.CurrentThread.Priority = previousPriority;
            }
        }

        Task[] workers = new Task[workerCount];
        for (var index = 0; index < workers.Length; index++)
        {
            workers[index] = Task.Factory.StartNew(
                ReconcileScopes,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        Task.WhenAll(workers).GetAwaiter().GetResult();

        ReconciliationRunResult summary = ReconciliationRunResult.Empty;
        for (var index = 0; index < results.Length; index++)
        {
            summary = summary.Combine(results[index]);
        }

        SchedulePenumbraWatcherProcessing();
        return summary;
    }

    private ReconciliationRunResult ReconcilePenumbraScope(
        PenumbraScopeWork work,
        CancellationToken cancellationToken)
    {
        if (!_penumbraChanges.IsCurrent(work))
        {
            return ReconciliationRunResult.Empty;
        }

        try
        {
            var policy = FileInventoryPolicy.ForPenumbra(
                work.Path,
                _configService.Current.BlockCharacterLegacyShpk);
            var inventory = FileInventoryScanner.Scan(policy, cancellationToken);
            if (!inventory.Completed)
            {
                CompletePenumbraScope(work, [new(work.Path, inventory.Error)]);
                return ReconciliationRunResult.Failed;
            }

            lock (_monitoringLock)
            {
                if (!_penumbraChanges.IsCurrent(work))
                {
                    return ReconciliationRunResult.Empty;
                }

                var result = _fileCacheManager.ReconcilePenumbraScope(
                    policy, inventory.Entries, work.RefreshPaths, cancellationToken);
                CompletePenumbraScope(work, result.DeferredFiles);
                return ReconciliationRunResult.ForScope(inventory.Entries.Count, result);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            CompletePenumbraScope(work, [new(work.Path, exception)]);
            return ReconciliationRunResult.Failed;
        }
    }

    private void CompletePenumbraScope(PenumbraScopeWork work, IReadOnlyList<FileInventoryFailure> failures)
    {
        var status = _penumbraChanges.CompleteScope(work, failures, _timeProvider.GetUtcNow());
        LogPenumbraFailures(work.Path, failures, status);
    }

    private void LogPenumbraFailures(string scope, IReadOnlyList<FileInventoryFailure> failures, PenumbraRetryStatus status)
    {
        if (status is not (PenumbraRetryStatus.Scheduled or PenumbraRetryStatus.Stopped))
        {
            return;
        }

        var first = failures[0];
        if (status == PenumbraRetryStatus.Stopped)
        {
            Logger.LogWarning(first.Error,
                "Stopped retrying Penumbra mod directory {Scope}: {Count} unavailable paths, first path {Path}; waiting for filesystem changes or a manual scan",
                scope, failures.Count, first.Path);
        }
        else
        {
            Logger.LogDebug(first.Error,
                "Deferring Penumbra mod directory {Scope}: {Count} unavailable paths, first path {Path}; retry scheduled",
                scope, failures.Count, first.Path);
        }
    }

    private ReconciliationRunResult ReconcileCache(CancellationToken cancellationToken)
    {
        var policy = FileInventoryPolicy.ForCache(_configService.Current.CacheFolder);
        lock (_monitoringLock)
        {
            var inventory = FileInventoryScanner.Scan(policy, cancellationToken);
            if (!inventory.Completed)
            {
                Logger.LogWarning(inventory.Error, "Could not enumerate Lightless cache directory {Path}", policy.RootPath);
                return ReconciliationRunResult.Failed;
            }

            Interlocked.Add(ref _totalFiles, inventory.Entries.Count);
            var result = _fileCacheManager.ReconcileCacheDirectory(policy, inventory.Entries, cancellationToken);
            Interlocked.Add(ref _currentFileProgress, inventory.Entries.Count);
            if (result.HasDeferredFiles)
            {
                FileInventoryFailure first = result.DeferredFiles[0];
                Logger.LogWarning(first.Error, "Cache reconciliation could not index {Count} files; first path {Path}",
                    result.Deferred, first.Path);
            }
            return ReconciliationRunResult.ForScope(inventory.Entries.Count, result);
        }
    }

    private void LogReconciliationSummary(
        string operation,
        string target,
        string reason,
        long started,
        ReconciliationRunResult result)
        => Logger.LogDebug(
            "{Operation} {Status} for {Target} ({Reason}) in {ElapsedMilliseconds:F0} ms: {ScopeCount} scopes, {FileCount} files, {AddedCount} added, {RefreshedCount} refreshed, {RemovedCount} removed, {DeferredCount} deferred",
            operation,
            result.Completed ? "completed" : "incomplete",
            target,
            reason,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            result.ScopeCount,
            result.FileCount,
            result.Added,
            result.Refreshed,
            result.Removed,
            result.Deferred);

    private void WaitForScanResume(CancellationToken cancellationToken)
    {
        while (HasActiveScanHalt())
        {
            cancellationToken.ThrowIfCancellationRequested();
            cancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(250));
        }
    }

    [Flags]
    internal enum ReconciliationTarget
    {
        None = 0,
        Penumbra = 1 << 0,
        Cache = 1 << 1,
        All = Penumbra | Cache,
    }

    [Flags]
    internal enum ReconciliationReason
    {
        None = 0,
        InitialIndex = 1 << 0,
        StartupAudit = 1 << 1,
        DirectoryChange = 1 << 2,
        WatcherRecovery = 1 << 3,
        Manual = 1 << 4,
        Retry = 1 << 5,
    }

    internal readonly record struct ReconciliationRequest(
        ReconciliationTarget Target,
        ReconciliationReason Reasons)
    {
        public bool IsEmpty => Target == ReconciliationTarget.None;

        public ReconciliationRequest Merge(ReconciliationTarget target, ReconciliationReason reason)
            => new(Target | target, Reasons | reason);
    }

    internal sealed class ReconciliationRequestState
    {
        private ReconciliationRequest _active;
        private ReconciliationRequest _pending;
        private string? _activePenumbraPath;

        public bool HasPending => !_pending.IsEmpty;

        public Dictionary<string, object?> GetDiagnosticInfo()
        {
            return new()
            {
                ["activeTarget"] = _active.Target.ToString(),
                ["activeReasons"] = _active.Reasons.ToString(),
                ["activePenumbraPath"] = _activePenumbraPath,
                ["pendingTarget"] = _pending.Target.ToString(),
                ["pendingReasons"] = _pending.Reasons.ToString(),
            };
        }

        public void Add(ReconciliationTarget target, ReconciliationReason reason)
            => _pending = _pending.Merge(target, reason);

        public void Clear()
        {
            _active = default;
            _pending = default;
            _activePenumbraPath = null;
        }

        public void Complete()
        {
            _active = default;
            _activePenumbraPath = null;
        }

        public bool IsPenumbraCovered(string path)
            => _pending.Target.HasFlag(ReconciliationTarget.Penumbra)
                || (_active.Target.HasFlag(ReconciliationTarget.Penumbra)
                    && string.Equals(_activePenumbraPath, path, StringComparison.OrdinalIgnoreCase));

        public bool TryBegin(string? penumbraPath, out ReconciliationRequest request)
        {
            request = _pending;
            if (request.IsEmpty)
            {
                return false;
            }

            _pending = default;
            _active = request;
            _activePenumbraPath = request.Target.HasFlag(ReconciliationTarget.Penumbra)
                ? penumbraPath
                : null;
            return true;
        }
    }

    private readonly record struct ReconciliationRunResult(
        bool Completed,
        int ScopeCount = 0,
        long FileCount = 0,
        int Added = 0,
        int Refreshed = 0,
        int Removed = 0,
        int Deferred = 0)
    {
        public static ReconciliationRunResult Empty => new(true);
        public static ReconciliationRunResult Failed => new(false, 1);

        public static ReconciliationRunResult ForScope(int fileCount, FileInventoryReconciliationResult changes)
            => new(!changes.HasDeferredFiles, 1, fileCount, changes.Added, changes.Refreshed, changes.Removed, changes.Deferred);

        public ReconciliationRunResult Combine(ReconciliationRunResult other)
            => new(
                Completed && other.Completed,
                ScopeCount + other.ScopeCount,
                FileCount + other.FileCount,
                Added + other.Added,
                Refreshed + other.Refreshed,
                Removed + other.Removed,
                Deferred + other.Deferred);
    }
}
