using LightlessSync.Platform;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace LightlessSync.FileCache;

public sealed partial class CacheMonitor
{
    private void StartLightlessWatcherCore(string? lightlessPath)
    {
        var normalizedPath = NormalizeWatcherPath(lightlessPath);
        if (string.IsNullOrEmpty(normalizedPath) || !Directory.Exists(normalizedPath))
        {
            LightlessWatcher?.Dispose();
            LightlessWatcher = null;
            _lightlessWatcherPath = null;
            UpdateFileWatchPaths();
            ResetWatcherProcessing(_lightlessWatcherTimer, _lightlessChanges, ref _lightlessWatcherProcessingScheduled);
            Logger.LogWarning("Lightless file path is not set, cannot start its file watcher");
            return;
        }

        if (LightlessWatcher is not null
            && string.Equals(_lightlessWatcherPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            LightlessWatcher.EnableRaisingEvents = true;
            UpdateFileWatchPaths();
            return;
        }

        LightlessWatcher?.Dispose();
        LightlessWatcher = null;
        _lightlessWatcherPath = null;
        UpdateFileWatchPaths();
        ResetWatcherProcessing(_lightlessWatcherTimer, _lightlessChanges, ref _lightlessWatcherProcessingScheduled);

        var fileSystem = _fileSystem.GetFilesystemType(normalizedPath);
        StorageIsNTFS = fileSystem == FilesystemType.NTFS && !_dalamudUtil.IsWine;
        StorageIsBtrfs = fileSystem == FilesystemType.Btrfs;
        if (StorageIsNTFS)
        {
            Logger.LogInformation("Lightless storage is on an NTFS drive");
        }

        if (StorageIsBtrfs)
        {
            Logger.LogInformation("Lightless storage is on a BTRFS drive");
            _btrfsCompressionManager.Initialize(normalizedPath);
        }

        Logger.LogDebug("Initializing Lightless file watcher on {Path}", normalizedPath);
        LightlessWatcher = CreateWatcher(normalizedPath, includeSubdirectories: true);
        LightlessWatcher.NotifyFilter |= NotifyFilters.Security;
        LightlessWatcher.Deleted += LightlessWatcherChanged;
        LightlessWatcher.Created += LightlessWatcherChanged;
        LightlessWatcher.Changed += LightlessWatcherChanged;
        LightlessWatcher.Renamed += LightlessWatcherRenamed;
        LightlessWatcher.Error += WatcherError;
        _lightlessWatcherPath = normalizedPath;
        Volatile.Write(ref _monitoringState, 1);
        LightlessWatcher.EnableRaisingEvents = true;
        UpdateFileWatchPaths();
    }

    private void StartPenumbraWatcherCore(string? penumbraPath)
    {
        var normalizedPath = NormalizeWatcherPath(penumbraPath);
        if (string.IsNullOrEmpty(normalizedPath) || !Directory.Exists(normalizedPath))
        {
            PenumbraWatcher?.Dispose();
            PenumbraWatcher = null;
            _penumbraWatcherPath = null;
            UpdateFileWatchPaths();
            lock (_scanLock)
            {
                _startupAuditPath = null;
            }
            ResetPenumbraWatcherProcessing();
            if (!string.IsNullOrWhiteSpace(penumbraPath))
                Logger.LogWarning("Could not start the file watcher for the configured Penumbra mod directory");
            return;
        }

        if (PenumbraWatcher is not null
            && string.Equals(_penumbraWatcherPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            PenumbraWatcher.EnableRaisingEvents = true;
            UpdateFileWatchPaths();
            return;
        }

        PenumbraWatcher?.Dispose();
        PenumbraWatcher = null;
        _penumbraWatcherPath = null;
        UpdateFileWatchPaths();
        ResetPenumbraWatcherProcessing();
        Logger.LogDebug("Initializing Penumbra file watcher on {Path}", normalizedPath);
        PenumbraWatcher = CreateWatcher(normalizedPath, includeSubdirectories: true);
        PenumbraWatcher.NotifyFilter |= NotifyFilters.Security;
        PenumbraWatcher.Deleted += PenumbraWatcherChanged;
        PenumbraWatcher.Created += PenumbraWatcherChanged;
        PenumbraWatcher.Changed += PenumbraWatcherChanged;
        PenumbraWatcher.Renamed += PenumbraWatcherRenamed;
        PenumbraWatcher.Error += WatcherError;
        _penumbraWatcherPath = normalizedPath;
        Volatile.Write(ref _monitoringState, 1);
        PenumbraWatcher.EnableRaisingEvents = true;
        UpdateFileWatchPaths();
    }

    private void UpdateFileWatchPaths()
        => _fileCacheManager.SetFileWatchPaths(_lightlessWatcherPath, _penumbraWatcherPath);

    private void LightlessWatcherChanged(object sender, FileSystemEventArgs eventArgs)
    {
        lock (_watcherLock)
        {
            if (!ReferenceEquals(sender, LightlessWatcher))
            {
                return;
            }

            if (QueueCacheChange(eventArgs.FullPath, eventArgs.ChangeType))
                ScheduleWatcherProcessing(_lightlessWatcherTimer, LightlessWatcherDelay, ref _lightlessWatcherProcessingScheduled);
        }
    }

    private void LightlessWatcherRenamed(object sender, RenamedEventArgs eventArgs)
    {
        lock (_watcherLock)
        {
            if (!ReferenceEquals(sender, LightlessWatcher))
            {
                return;
            }

            var removed = QueueCacheChange(eventArgs.OldFullPath, WatcherChangeTypes.Deleted);
            var changed = QueueCacheChange(eventArgs.FullPath, WatcherChangeTypes.Changed);
            if (removed || changed)
                ScheduleWatcherProcessing(_lightlessWatcherTimer, LightlessWatcherDelay, ref _lightlessWatcherProcessingScheduled);
        }
    }

    private void PenumbraWatcherChanged(object sender, FileSystemEventArgs eventArgs)
    {
        lock (_watcherLock)
        {
            if (!ReferenceEquals(sender, PenumbraWatcher))
            {
                return;
            }

            var isDirectory = Directory.Exists(eventArgs.FullPath);
            var isAllowedFile = !isDirectory && IsAllowedPenumbraFilePath(eventArgs.FullPath);
            if (!isAllowedFile && !isDirectory && eventArgs.ChangeType != WatcherChangeTypes.Deleted)
            {
                return;
            }

            _fileCacheManager.InvalidateFileCachePath(eventArgs.FullPath);

            QueuePenumbraScope(
                eventArgs.FullPath,
                forceRefresh: isAllowedFile && eventArgs.ChangeType != WatcherChangeTypes.Deleted);
        }
    }

    private void PenumbraWatcherRenamed(object sender, RenamedEventArgs eventArgs)
    {
        lock (_watcherLock)
        {
            if (!ReferenceEquals(sender, PenumbraWatcher))
            {
                return;
            }

            _fileCacheManager.InvalidateFileCachePath(eventArgs.OldFullPath);
            _fileCacheManager.InvalidateFileCachePath(eventArgs.FullPath);

            if (Directory.Exists(eventArgs.FullPath))
            {
                QueuePenumbraMove(eventArgs.OldFullPath, eventArgs.FullPath);
                return;
            }

            QueuePenumbraScope(eventArgs.OldFullPath);
            QueuePenumbraScope(eventArgs.FullPath, forceRefresh: true);
        }
    }

    private bool IsAllowedPenumbraFilePath(string path)
    {
        var root = _penumbraWatcherPath ?? _penumbra.ModDirectory;
        return PenumbraScopePath.TryGet(root ?? string.Empty, path, out var scope)
            && FileInventoryPolicy.ForPenumbra(
                    scope,
                    _configService.Current.BlockCharacterLegacyShpk)
                .IncludesPath(path);
    }

    private bool IsCacheFilePath(string path)
    {
        string root = _lightlessWatcherPath ?? _configService.Current.CacheFolder;
        return string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)
            && FileInventoryPolicy.ForCache(root).IncludesPath(path);
    }

    private void QueuePenumbraMove(string previousPath, string currentPath)
    {
        var root = _penumbraWatcherPath ?? _penumbra.ModDirectory;
        if (!PenumbraScopePath.TryGet(root ?? string.Empty, previousPath, out var previousScope)
            || !PenumbraScopePath.TryGet(root ?? string.Empty, currentPath, out var currentScope))
        {
            return;
        }

        if (!string.Equals(previousScope, currentScope, StringComparison.OrdinalIgnoreCase)
            && PenumbraScopePath.IsRoot(root!, previousScope, previousPath)
            && PenumbraScopePath.IsRoot(root!, currentScope, currentPath))
        {
            _penumbraChanges.EnqueueMove(previousScope, currentScope, _timeProvider.GetUtcNow());
        }
        else
        {
            var now = _timeProvider.GetUtcNow();
            _penumbraChanges.AddScope(previousScope, null, now);
            _penumbraChanges.AddScope(currentScope, null, now);
        }

        SchedulePenumbraWatcherProcessing();
    }

    private void QueuePenumbraScope(string path, bool forceRefresh = false)
    {
        var root = _penumbraWatcherPath ?? _penumbra.ModDirectory;
        if (!PenumbraScopePath.TryGet(root ?? string.Empty, path, out var scope))
        {
            return;
        }

        _penumbraChanges.AddScope(scope, forceRefresh ? path : null, _timeProvider.GetUtcNow());
        SchedulePenumbraWatcherProcessing();
    }

    private bool QueueCacheChange(string path, WatcherChangeTypes change)
    {
        var refresh = IsCacheFilePath(path) && !_fileCacheManager.ShouldSuppressManagedCacheWatcherChange(path, change);
        _fileCacheManager.InvalidateFileCachePath(path, refresh);
        if (refresh)
            _lightlessChanges.Set(path, new(change));
        return refresh;
    }

    private void WatcherError(object sender, ErrorEventArgs eventArgs)
    {
        if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _monitoringState) == 0)
        {
            return;
        }

        var isPenumbra = ReferenceEquals(sender, PenumbraWatcher);
        var isLightless = ReferenceEquals(sender, LightlessWatcher);
        if (!isPenumbra && !isLightless)
        {
            return;
        }

        _fileCacheManager.ReportCacheInventoryDirty();

        var watcherName = isPenumbra ? "Penumbra" : "Lightless";
        var requestReconciliation = false;
        if (isLightless && IsScanHaltedBy(nameof(FileCacheManager.ClearLocalCacheStorageAsync)))
        {
            Logger.LogDebug("Lightless file watcher overflowed during the planned storage clear; rebuilding its state afterward");
        }
        else
        {
            Logger.LogWarning(eventArgs.GetException(), "{Watcher} file watcher lost filesystem events; rebuilding its state", watcherName);
        }

        try
        {
            lock (_monitoringLock)
            {
                lock (_watcherLock)
                {
                    if (isPenumbra && ReferenceEquals(sender, PenumbraWatcher))
                    {
                        var path = _penumbraWatcherPath;
                        PenumbraWatcher.Dispose();
                        PenumbraWatcher = null;
                        _penumbraWatcherPath = null;
                        ResetPenumbraWatcherProcessing();
                        StartPenumbraWatcherCore(path);
                        requestReconciliation = true;
                    }
                    else if (isLightless && ReferenceEquals(sender, LightlessWatcher))
                    {
                        var path = _lightlessWatcherPath;
                        LightlessWatcher.Dispose();
                        LightlessWatcher = null;
                        _lightlessWatcherPath = null;
                        ResetWatcherProcessing(_lightlessWatcherTimer, _lightlessChanges, ref _lightlessWatcherProcessingScheduled);
                        StartLightlessWatcherCore(path);
                        requestReconciliation = true;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Could not restart the {Watcher} file watcher", watcherName);
        }

        if (requestReconciliation)
        {
            RequestReconciliation(
                isPenumbra ? ReconciliationTarget.Penumbra : ReconciliationTarget.Cache,
                ReconciliationReason.WatcherRecovery);
        }
    }

    private void ProcessLightlessWatcherChanges(object? state)
    {
        _ = state;
        Volatile.Write(ref _lightlessWatcherProcessingScheduled, 0);
        lock (_monitoringLock)
        {
            if (!CanProcessWatcherChanges())
            {
                ScheduleWatcherProcessing(_lightlessWatcherTimer, LightlessWatcherDelay, ref _lightlessWatcherProcessingScheduled);
                return;
            }

            var changes = _lightlessChanges.Drain();
            if (changes.Count == 0)
            {
                return;
            }

            Interlocked.Increment(ref _watcherProcessing);
            try
            {
                var started = Stopwatch.GetTimestamp();
                List<string> deleted = [];
                List<string> changed = [];
                foreach (var change in changes)
                {
                    (change.Value.ChangeType == WatcherChangeTypes.Deleted ? deleted : changed).Add(change.Key);
                }

                if (deleted.Count > 0)
                {
                    _ = _fileCacheManager.SyncFileCachesByPaths([.. deleted]);
                }

                if (changed.Count > 0)
                {
                    _ = _fileCacheManager.RefreshFileCachesByPaths([.. changed]);
                }

                _fileCacheManager.RequestCheckpoint();
                Logger.LogDebug(
                    "Lightless watcher reconciliation completed in {ElapsedMilliseconds:F0} ms: {ChangedCount} changed, {DeletedCount} deleted",
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    changed.Count,
                    deleted.Count);
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "Failed processing Lightless filesystem changes; requesting cache reconciliation");
                RequestReconciliation(ReconciliationTarget.Cache, ReconciliationReason.WatcherRecovery);
            }
            finally
            {
                Interlocked.Decrement(ref _watcherProcessing);
            }
        }
    }

    private void ProcessPenumbraWatcherChanges(object? state)
    {
        _ = state;
        lock (_monitoringLock)
        {
            if (!CanProcessWatcherChanges())
            {
                SchedulePenumbraWatcherProcessing(PenumbraWatcherDelay);
                return;
            }

            var changes = _penumbraChanges.Drain(_timeProvider.GetUtcNow());
            if (changes.IsEmpty)
            {
                SchedulePenumbraWatcherProcessing();
                return;
            }

            if (changes.RequiresReconciliation)
            {
                RequestReconciliation(ReconciliationTarget.Penumbra, ReconciliationReason.Retry);
                SchedulePenumbraWatcherProcessing();
                return;
            }

            var started = Stopwatch.GetTimestamp();
            ReconciliationRunResult summary = ReconciliationRunResult.Empty;
            Interlocked.Increment(ref _watcherProcessing);
            try
            {
                foreach (var move in changes.Moves)
                {
                    _ = _fileCacheManager.MovePenumbraScope(move.PreviousPath, move.CurrentPath);
                }

                foreach (var work in changes.Scopes)
                {
                    summary = summary.Combine(ReconcilePenumbraScope(work, CancellationToken.None));
                }
            }
            catch (Exception exception)
            {
                foreach (var work in changes.Scopes)
                {
                    CompletePenumbraScope(work, [new(work.Path, exception)]);
                }
                return;
            }
            finally
            {
                Interlocked.Decrement(ref _watcherProcessing);
                SchedulePenumbraWatcherProcessing();
            }

            LogReconciliationSummary(
                "Penumbra watcher reconciliation",
                "Penumbra",
                "FilesystemEvents",
                started,
                summary);
        }
    }

    private void SchedulePenumbraWatcherProcessing(TimeSpan minimumDelay = default)
    {
        lock (_penumbraTimerLock)
        {
            if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _monitoringState) == 0)
            {
                return;
            }

            var delay = _penumbraChanges.GetDelay(_timeProvider.GetUtcNow());
            _penumbraWatcherTimer.Change(delay is { } pending
                ? (pending < minimumDelay ? minimumDelay : pending)
                : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private bool CanProcessWatcherChanges()
        => Volatile.Read(ref _disposeState) == 0
            && Volatile.Read(ref _monitoringState) != 0
            && !HasActiveScanHalt();

    private void ScheduleWatcherProcessing(Timer timer, TimeSpan delay, ref int scheduled)
    {
        if (Volatile.Read(ref _disposeState) != 0
            || Volatile.Read(ref _monitoringState) == 0
            || Interlocked.CompareExchange(ref scheduled, 1, 0) != 0)
        {
            return;
        }

        try
        {
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposeState) != 0)
        {
            Volatile.Write(ref scheduled, 0);
        }
    }

    private static void ResetWatcherProcessing(Timer timer, WatcherChangeQueue queue, ref int scheduled)
    {
        Volatile.Write(ref scheduled, 0);
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        queue.Clear();
    }

    private void ResetPenumbraWatcherProcessing()
    {
        lock (_penumbraTimerLock)
        {
            _penumbraWatcherTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _penumbraChanges.Clear();
        }
    }

    internal readonly record struct WatcherChange(WatcherChangeTypes ChangeType);

    internal sealed class WatcherChangeQueue
    {
        private readonly Lock _lock = new();
        private Dictionary<string, WatcherChange> _changes = new(StringComparer.OrdinalIgnoreCase);

        public void Set(string path, WatcherChange change)
        {
            lock (_lock)
            {
                _changes[path] = change;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _changes.Clear();
            }
        }

        public Dictionary<string, WatcherChange> Drain()
        {
            lock (_lock)
            {
                var changes = _changes;
                _changes = new(StringComparer.OrdinalIgnoreCase);
                return changes;
            }
        }
    }
}
