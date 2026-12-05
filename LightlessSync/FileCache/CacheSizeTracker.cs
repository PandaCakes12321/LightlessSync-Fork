using Dalamud.Interface;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.Notifications;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.FileCache;

public sealed class CacheSizeTracker : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly LightlessConfigService _configService;
    private readonly CacheLeaseRegistry _cacheLeaseRegistry;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCacheManager _fileDbManager;
    private readonly FileCompactor _fileCompactor;
    private readonly PairManager _pairManager;
    private readonly StorageCapacityService _storageCapacity;
    private CacheInventory Inventory => _fileDbManager.CacheInventory;
    private readonly ConcurrentDictionary<string, byte> _activeCacheMaintenanceDownloads = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _periodicCalculationTokenSource = new();
    private readonly SemaphoreSlim _cacheSizeAuditSemaphore = new(1, 1);
    private readonly Lock _periodicTaskLock = new();
    private readonly Lock _cacheSizeAuditQueueLock = new();
    private readonly Lock _cacheSizeDirtyAuditLock = new();
    private Task? _periodicCalculationTask;
    private Task? _cacheSizeAuditTask;
    private Task? _cacheSizeDirtyAuditTask;
    private long _lastDownloadActivityUtcTicks = DateTime.UtcNow.Ticks;
    private bool _cacheSizeAuditWorkerRunning;
    private bool _cacheSizeAuditRerunPending;
    private bool _cacheSizeAuditForceFullPending;
    private bool _cacheSizeDirtyAuditWorkerRunning;
    private bool _cacheSizeDirtyAuditRerunPending;
    private bool _cacheSizeMaintenanceReady;
    private bool _periodicCalculationStarted;
    private long _requestedFreeSpaceBytes;
    private static readonly TimeSpan CacheSizeAuditMinInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CacheSizeDirtyAuditDebounce = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CacheMaintenanceDownloadIdleDelay = TimeSpan.FromSeconds(5);
    private const int CacheEvictionDeleteAttempts = 3;
    private const long CacheSizeAuditMutationThresholdBytes = 128L * 1024 * 1024;


    private enum CacheEvictionState
    {
        Deleted,
        AlreadyMissing,
        Locked,
        Failed
    }

    private readonly record struct CacheEvictionOutcome(CacheEvictionState State, Exception? Exception = null);

    public CacheSizeTracker(
        ILogger<CacheSizeTracker> logger,
        LightlessConfigService configService,
        FileCacheManager fileDbManager,
        CacheLeaseRegistry cacheLeaseRegistry,
        LightlessMediator mediator,
        DalamudUtilService dalamudUtil,
        FileCompactor fileCompactor,
        PairManager pairManager,
        StorageCapacityService storageCapacity) : base(logger, mediator)
    {
        _configService = configService;
        _fileDbManager = fileDbManager;
        _cacheLeaseRegistry = cacheLeaseRegistry;
        _dalamudUtil = dalamudUtil;
        _fileCompactor = fileCompactor;
        _pairManager = pairManager;
        _storageCapacity = storageCapacity;

        Mediator.Subscribe<FileCacheInitializedMessage>(this, _ => MarkReadyAndQueueAudit());
        Mediator.Subscribe<DownloadStartedMessage>(this, OnDownloadStarted);
        Mediator.Subscribe<DownloadFinishedMessage>(this, OnDownloadFinished);
        Mediator.Subscribe<DownloadClearedMessage>(this, OnDownloadCleared);
        Mediator.Subscribe<StoragePressureDetectedMessage>(this, OnStoragePressureDetected);
        Mediator.Subscribe<StorageCapacityRecoveredMessage>(this,
            _ => Interlocked.Exchange(ref _requestedFreeSpaceBytes, 0));
        _fileDbManager.CachePathAddedOrUpdated += TrackCacheCandidateAddOrUpdate;
        _fileDbManager.CachePathUsed += TrackCacheCandidateUse;
        _fileDbManager.CachePathRemoved += TrackCacheCandidateRemoval;
        _fileDbManager.CacheInventoryReset += ResetTrackedCacheState;
        _fileDbManager.CacheInventoryDirty += MarkTrackedCacheDirty;
        _fileCompactor.FileSizeOnDiskChanged += OnTrackedFileSizeChanged;
    }

    private int _cacheSizeAuditInProgress;

    public long FileCacheSize
    {
        get
        {
            var state = Inventory.Snapshot;
            return Volatile.Read(ref _cacheSizeAuditInProgress) != 0 || !state.Initialized ? -1 : state.Size;
        }
    }

    public long FileCacheDriveFree => _storageCapacity.Snapshot.AvailableFreeBytes;

    internal StorageCapacitySnapshot StorageCapacity => _storageCapacity.Snapshot;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_periodicTaskLock)
        {
            if (_periodicCalculationStarted)
            {
                return Task.CompletedTask;
            }

            _periodicCalculationStarted = true;
            if (_fileDbManager.IsInitialized)
            {
                MarkReadyAndQueueAudit();
            }

            var token = _periodicCalculationTokenSource.Token;
            _periodicCalculationTask = Task.Run(async () =>
            {
                Logger.LogInformation("Starting Periodic Storage Directory Calculation Task");
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await RunCacheSizeCalculationAsync(token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // ignore
                    }

                    await Task.Delay(TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
                }
            }, token);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        _periodicCalculationTokenSource.Cancel();
        await WaitForWorkersAsync().ConfigureAwait(false);
    }

    public void RecalculateFileCacheSize(CancellationToken token)
    {
        _cacheSizeAuditSemaphore.Wait(token);
        try
        {
            RecalculateFileCacheSizeCore(token, forceFullAudit: false);
        }
        finally
        {
            _cacheSizeAuditSemaphore.Release();
        }
    }

    private void MarkReadyAndQueueAudit()
    {
        _cacheSizeMaintenanceReady = true;
        MarkTrackedCacheDirty();
    }

    private void OnDownloadStarted(DownloadStartedMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.DownloadKey))
        {
            _activeCacheMaintenanceDownloads[message.DownloadKey] = 0;
        }

        Volatile.Write(ref _lastDownloadActivityUtcTicks, DateTime.UtcNow.Ticks);
        MarkTrackedCacheDirty();
    }

    private void OnDownloadFinished(DownloadFinishedMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.DownloadKey))
        {
            _activeCacheMaintenanceDownloads.TryRemove(message.DownloadKey, out _);
        }

        QueuePostDownloadCacheAudit();
    }

    private void OnDownloadCleared(DownloadClearedMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.DownloadKey))
        {
            _activeCacheMaintenanceDownloads.Clear();
        }
        else
        {
            _activeCacheMaintenanceDownloads.TryRemove(message.DownloadKey, out _);
        }

        QueuePostDownloadCacheAudit();
    }

    private void OnStoragePressureDetected(StoragePressureDetectedMessage message)
    {
        var requiredFreeBytes = Math.Max(0, message.RequiredFreeBytes);
        while (true)
        {
            var current = Interlocked.Read(ref _requestedFreeSpaceBytes);
            if (requiredFreeBytes <= current
                || Interlocked.CompareExchange(ref _requestedFreeSpaceBytes, requiredFreeBytes, current) == current)
            {
                break;
            }
        }

        QueueImmediateCacheSizeAudit();
    }

    private void QueuePostDownloadCacheAudit()
    {
        Volatile.Write(ref _lastDownloadActivityUtcTicks, DateTime.UtcNow.Ticks);
        if (Interlocked.Read(ref _requestedFreeSpaceBytes) > 0)
        {
            QueueImmediateCacheSizeAudit(forceFullAudit: true);
        }
        else
        {
            MarkTrackedCacheDirty();
        }
    }

    private bool ShouldDeferCacheMaintenanceForDownloads(bool ignoreIdleDelay = false)
    {
        if (!_activeCacheMaintenanceDownloads.IsEmpty)
        {
            return true;
        }

        if (ignoreIdleDelay)
        {
            return false;
        }

        var lastActivityUtcTicks = Volatile.Read(ref _lastDownloadActivityUtcTicks);
        var lastActivityUtc = new DateTime(lastActivityUtcTicks, DateTimeKind.Utc);
        return DateTime.UtcNow - lastActivityUtc < CacheMaintenanceDownloadIdleDelay;
    }

    private void OnTrackedFileSizeChanged(string filePath, long _, long newSizeOnDisk)
    {
        if (!_cacheSizeMaintenanceReady)
        {
            MarkTrackedCacheDirty();
            return;
        }
        if (!_fileDbManager.CanMutateCacheFilePath(filePath))
            return;
        bool known = Inventory.ChangeSize(filePath, newSizeOnDisk);
        if (!known)
            QueueDebouncedCacheSizeAudit();
    }

    private void TrackCacheCandidateUse(string path)
    {
        if (Inventory.TryGet(path, out var candidate) && candidate.Size >= 0)
            return;
        TrackCacheCandidateAddOrUpdate(path);
    }

    private void TrackCacheCandidateAddOrUpdate(string path)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheSizeTracking);
        if (!_cacheSizeMaintenanceReady)
        {
            MarkTrackedCacheDirty();
            return;
        }

        long rootEpoch = Inventory.RootEpoch;
        if (string.IsNullOrWhiteSpace(path) || !_fileDbManager.CanMutateCacheFilePath(path))
        {
            MarkTrackedCacheDirty();
            return;
        }

        try
        {
            var file = new FileInfo(path);
            if (Inventory.BeginObservation(file.FullName, rootEpoch) is not { } observation)
            {
                MarkTrackedCacheDirty();
                return;
            }
            bool registered = false;
            try
            {
                file.Refresh();
                if (file.Exists)
                {
                    long size = GetFileSizeOnDisk(file, _dalamudUtil?.IsWine ?? false);
                    registered = Inventory.TryRegister(observation, new(file.FullName, size, file.LastAccessTimeUtc));
                    if (registered) return;
                }
            }
            finally
            {
                if (!registered) Inventory.AbandonObservation(file.FullName, observation);
            }
        }
        catch (Exception ex)
        {
            Logger.LogTrace(ex, "Failed building tracked cache candidate for {path}", path);
        }
        MarkTrackedCacheDirty();
    }

    private void TrackCacheCandidateRemoval(string path)
    {
        if (!_cacheSizeMaintenanceReady)
        {
            MarkTrackedCacheDirty();
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        Inventory.Remove(path);
    }

    private void ResetTrackedCacheState()
    {
        ResetTrackedCacheState(queueImmediateAudit: true);
    }

    private void ResetTrackedCacheState(bool queueImmediateAudit)
    {
        Inventory.ResetAudit();
        if (queueImmediateAudit)
            QueueImmediateCacheSizeAudit();
    }

    private void MarkTrackedCacheDirty()
    {
        Inventory.MarkDirty();
        QueueDebouncedCacheSizeAudit();
    }

    private void QueueDebouncedCacheSizeAudit()
    {
        if (!_cacheSizeMaintenanceReady || _periodicCalculationTokenSource.IsCancellationRequested)
        {
            return;
        }

        lock (_cacheSizeDirtyAuditLock)
        {
            if (_periodicCalculationTokenSource.IsCancellationRequested)
            {
                return;
            }

            if (_cacheSizeDirtyAuditWorkerRunning)
            {
                _cacheSizeDirtyAuditRerunPending = true;
                return;
            }

            _cacheSizeDirtyAuditWorkerRunning = true;
            _cacheSizeDirtyAuditRerunPending = false;
            _cacheSizeDirtyAuditTask = Task.Run(RunDebouncedCacheSizeAuditsAsync);
        }
    }

    private async Task RunDebouncedCacheSizeAuditsAsync()
    {
        var token = _periodicCalculationTokenSource.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(CacheSizeDirtyAuditDebounce, token).ConfigureAwait(false);

                while (ShouldDeferCacheMaintenanceForDownloads())
                {
                    await Task.Delay(CacheMaintenanceDownloadIdleDelay, token).ConfigureAwait(false);
                }

                lock (_cacheSizeDirtyAuditLock)
                {
                    if (_cacheSizeDirtyAuditRerunPending)
                    {
                        _cacheSizeDirtyAuditRerunPending = false;
                        continue;
                    }
                }

                QueueImmediateCacheSizeAudit(forceFullAudit: true);

                lock (_cacheSizeDirtyAuditLock)
                {
                    if (!_cacheSizeDirtyAuditRerunPending)
                    {
                        _cacheSizeDirtyAuditWorkerRunning = false;
                        return;
                    }

                    _cacheSizeDirtyAuditRerunPending = false;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // ignore cancellation during dispose
        }
        catch (ObjectDisposedException)
        {
            // ignore disposal during shutdown
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to queue debounced cache size audit");
        }

        lock (_cacheSizeDirtyAuditLock)
        {
            _cacheSizeDirtyAuditWorkerRunning = false;
            _cacheSizeDirtyAuditRerunPending = false;
        }
    }

    private void QueueImmediateCacheSizeAudit(bool forceFullAudit = false)
    {
        if (!_cacheSizeMaintenanceReady || _periodicCalculationTokenSource.IsCancellationRequested)
        {
            return;
        }

        lock (_cacheSizeAuditQueueLock)
        {
            if (_periodicCalculationTokenSource.IsCancellationRequested)
            {
                return;
            }

            if (_cacheSizeAuditWorkerRunning)
            {
                _cacheSizeAuditRerunPending = true;
                _cacheSizeAuditForceFullPending |= forceFullAudit;
                return;
            }

            _cacheSizeAuditWorkerRunning = true;
            _cacheSizeAuditRerunPending = false;
            _cacheSizeAuditForceFullPending = forceFullAudit;
            _cacheSizeAuditTask = Task.Run(RunQueuedCacheSizeAuditsAsync);
        }
    }

    private async Task RunQueuedCacheSizeAuditsAsync()
    {
        var token = _periodicCalculationTokenSource.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool forceFullAudit;
                lock (_cacheSizeAuditQueueLock)
                {
                    forceFullAudit = _cacheSizeAuditForceFullPending;
                    _cacheSizeAuditForceFullPending = false;
                }

                await RunCacheSizeCalculationAsync(token, forceFullAudit).ConfigureAwait(false);

                lock (_cacheSizeAuditQueueLock)
                {
                    if (!_cacheSizeAuditRerunPending)
                    {
                        _cacheSizeAuditWorkerRunning = false;
                        return;
                    }

                    _cacheSizeAuditRerunPending = false;
                    Logger.LogDebug("Running merged cache size audit request");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // ignore cancellation during dispose
        }
        catch (ObjectDisposedException)
        {
            // ignore disposal during shutdown
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to run immediate cache size audit");
        }

        lock (_cacheSizeAuditQueueLock)
        {
            _cacheSizeAuditWorkerRunning = false;
            _cacheSizeAuditRerunPending = false;
            _cacheSizeAuditForceFullPending = false;
        }
    }

    private async Task RunCacheSizeCalculationAsync(CancellationToken token, bool forceFullAudit = false)
    {
        while (_dalamudUtil.IsOnFrameworkThread && !token.IsCancellationRequested)
        {
            await Task.Delay(1, token).ConfigureAwait(false);
        }

        await _cacheSizeAuditSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RecalculateFileCacheSizeCore(token, forceFullAudit);
        }
        finally
        {
            _cacheSizeAuditSemaphore.Release();
        }
    }

    private async Task WaitForWorkersAsync()
    {
        List<Task> tasks = [];
        lock (_periodicTaskLock)
        {
            if (_periodicCalculationTask is not null)
            {
                tasks.Add(_periodicCalculationTask);
            }
        }

        lock (_cacheSizeDirtyAuditLock)
        {
            if (_cacheSizeDirtyAuditTask is not null)
            {
                tasks.Add(_cacheSizeDirtyAuditTask);
            }
        }

        lock (_cacheSizeAuditQueueLock)
        {
            if (_cacheSizeAuditTask is not null)
            {
                tasks.Add(_cacheSizeAuditTask);
            }
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_periodicCalculationTokenSource.IsCancellationRequested)
        {
        }
    }

    private void RecalculateFileCacheSizeCore(CancellationToken token, bool forceFullAudit)
    {
        if (!_cacheSizeMaintenanceReady)
        {
            return;
        }

        long rootEpoch = Inventory.RootEpoch;
        string cacheFolder = Inventory.Snapshot.Root;
        if (cacheFolder.Length == 0 || !Directory.Exists(cacheFolder))
        {
            Inventory.MarkRootUnavailable(rootEpoch);
            return;
        }

        _storageCapacity.Refresh();

        if (ShouldPerformFullCacheSizeAudit(forceFullAudit))
        {
            PerformFullCacheSizeAudit(token);
        }
        RunTrackedCacheEviction(token);
    }

    private bool ShouldPerformFullCacheSizeAudit(bool forceFullAudit)
    {
        var state = Inventory.Snapshot;
        if (!state.HasFullAudit)
            return true;
        if (ShouldDeferCacheMaintenanceForDownloads())
            return false;
        return (forceFullAudit && state.Dirty)
            || ((state.Dirty || state.BytesChanged >= CacheSizeAuditMutationThresholdBytes)
                && DateTime.UtcNow - state.LastAuditUtc >= CacheSizeAuditMinInterval);
    }

    private void PerformFullCacheSizeAudit(CancellationToken token)
    {
        Volatile.Write(ref _cacheSizeAuditInProgress, 1);
        try
        {
            var audit = Inventory.BeginAudit();
            var candidates = BuildFullCacheCandidateSnapshot(audit.Root, token);
            if (Inventory.CompleteAudit(audit, candidates))
            {
                _fileDbManager.RestoreCacheUsage(token);
                return;
            }
            QueueDebouncedCacheSizeAudit();
        }
        finally
        {
            Volatile.Write(ref _cacheSizeAuditInProgress, 0);
        }
    }

    private List<CacheInventoryCandidate> BuildFullCacheCandidateSnapshot(string cacheFolder, CancellationToken token)
    {
        bool isWine = _dalamudUtil?.IsWine ?? false;
        List<CacheInventoryCandidate> candidates = [];
        AddFolderCandidates(cacheFolder, candidates, token, isWine);
        AddFolderCandidates(Path.Combine(cacheFolder, TextureDerivedCacheService.Xubc7FolderName), candidates, token, isWine);
        AddFolderCandidates(Path.Combine(cacheFolder, TextureDownscaleService.FolderName), candidates, token, isWine);
        AddFolderCandidates(Path.Combine(cacheFolder, ModelDecimationCache.FolderName), candidates, token, isWine);
        return candidates;
    }

    private void AddFolderCandidates(string directory, List<CacheInventoryCandidate> candidates, CancellationToken token, bool isWine)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();

            try
            {
                var size = GetFileSizeOnDisk(file, isWine);
                candidates.Add(new CacheInventoryCandidate(file.FullName, size, file.LastAccessTimeUtc));
            }
            catch (Exception ex)
            {
                Logger.LogTrace(ex, "Error getting size for {file}", file.FullName);
            }
        }
    }

    private void RunTrackedCacheEviction(CancellationToken token)
    {
        var maxCacheInBytes = (long)(_configService.Current.MaxLocalCacheInGiB * 1024d * 1024d * 1024d);
        var storage = _storageCapacity.Snapshot;
        var requestedFreeSpaceBytes = Math.Max(
            Interlocked.Read(ref _requestedFreeSpaceBytes),
            storage.RequiredFreeBytes);

        List<CacheInventoryCandidate> candidates;
        long currentSize;
        CacheEvictionPlan evictionPlan;
        var state = Inventory.Snapshot;
        if (!state.HasFullAudit || !state.UsageRestored)
            return;
        currentSize = state.Size;
        evictionPlan = StorageCapacityPolicy.CreateCacheEvictionPlan(
            currentSize, maxCacheInBytes, storage.AvailableFreeBytes, requestedFreeSpaceBytes);
        if (!evictionPlan.IsRequired)
        {
            ResolveCacheStorageLimitAlert();
            return;
        }
        candidates = Inventory.GetEvictionCandidates();
        if (ShouldDeferCacheMaintenanceForDownloads(ignoreIdleDelay: evictionPlan.StoragePressure))
        {
            return;
        }

        var evictionTarget = evictionPlan.TargetCacheSizeBytes;
        candidates.Sort(static (a, b) => a.LastAccessTimeUtc.CompareTo(b.LastAccessTimeUtc));

        var pinnedHashes = CollectPinnedCacheHashes();
        var cacheFolder = _configService.Current.CacheFolder;
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();

            long size = Inventory.Snapshot.Size;
            if (size <= evictionTarget)
            {
                break;
            }
            if (_fileDbManager.IsManagedCacheWriteActive(candidate.FullPath))
            {
                continue;
            }

            var fileHash = Path.GetFileNameWithoutExtension(candidate.FullPath);
            if (pinnedHashes.Contains(fileHash))
            {
                continue;
            }

            using var evictionReservations = _cacheLeaseRegistry.BeginEvictionBatch();
            var canEvict = evictionReservations.TryReserve(fileHash);
            foreach (var indexedHash in _fileDbManager.GetManagedCacheHashesForPath(candidate.FullPath))
            {
                canEvict &= evictionReservations.TryReserve(indexedHash);
            }

            if (!canEvict)
            {
                continue;
            }

            var eviction = EvictCacheCandidate(candidate, cacheFolder, token);
            if (eviction.State is CacheEvictionState.Deleted or CacheEvictionState.AlreadyMissing)
            {
                Inventory.Remove(candidate.FullPath);
            }
            else if (eviction.State == CacheEvictionState.Locked)
            {
                Logger.LogTrace(eviction.Exception, "Deferred cache eviction for locked file {file}", candidate.FullPath);
            }
            else if (eviction.State == CacheEvictionState.Failed)
            {
                Logger.LogTrace(eviction.Exception, "Failed to delete old file {file}", candidate.FullPath);
            }
        }

        long finalSize = Inventory.Snapshot.Size;
        _storageCapacity.Refresh();
        if (evictionPlan.CacheLimitExceeded && finalSize > evictionPlan.CacheLimitTargetBytes)
        {
            ShowCacheFullWarning(finalSize, maxCacheInBytes, pinnedHashes.Count);
            return;
        }

        ResolveCacheStorageLimitAlert();
    }

    private void ShowCacheFullWarning(long currentSizeBytes, long maxCacheInBytes, int pinnedCount)
    {
        var currentLimitGiB = _configService.Current.MaxLocalCacheInGiB;
        Logger.LogWarning(
            "Cache storage limit exceeded after eviction ({currentMB:F0} MB > {limitMB:F0} MB). " +
            "Active cache consumers have {pinnedCount} pinned files that cannot be evicted. " +
            "Consider increasing your cache storage limit.",
            currentSizeBytes / (1024d * 1024d),
            maxCacheInBytes / (1024d * 1024d),
            pinnedCount);

        var newLimitGiB = currentLimitGiB + 10;
        Mediator.Publish(NotificationAlerts.Active(
            NotificationAlertIds.CacheStorageLimit,
            "Cache storage full",
            $"Your cache storage limit ({currentLimitGiB:F0} GB) is too small for active content " +
                $"and the cache is growing beyond the configured maximum.",
            NotificationType.Warning,
            TimeSpan.FromSeconds(30),
            actions:
            [
                new()
                {
                    Label = "Add 10 GB",
                    Icon = FontAwesomeIcon.Plus,
                    Color = UIColors.Get("LightlessGreen"),
                    IsPrimary = true,
                    Tooltip = $"Increase max cache storage from {currentLimitGiB:F0} GB to {newLimitGiB:F0} GB",
                    OnClick = _ =>
                    {
                        _configService.Current.MaxLocalCacheInGiB = newLimitGiB;
                        _configService.Save();
                        ResolveCacheStorageLimitAlert();
                        Logger.LogInformation("Cache storage limit increased from {old} GB to {new} GB",
                            currentLimitGiB, newLimitGiB);
                    },
                },
                new()
                {
                    Label = "Dismiss",
                    Icon = FontAwesomeIcon.Times,
                    Color = UIColors.Get("DimRed"),
                },
            ]));
    }

    private void ResolveCacheStorageLimitAlert()
        => Mediator.Publish(NotificationAlerts.Resolved(NotificationAlertIds.CacheStorageLimit));

    private HashSet<string> CollectPinnedCacheHashes()
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _pairManager.EnumeratePairs())
        {
            var modPaths = pair.LastAppliedModPaths;
            if (modPaths is null)
            {
                continue;
            }

            foreach (var localPath in modPaths.Values)
            {
                var fileName = Path.GetFileNameWithoutExtension(localPath);
                if (IsSupportedCacheHashName(fileName))
                {
                    hashes.Add(fileName);
                }
            }
        }

        hashes.UnionWith(_cacheLeaseRegistry.GetLeasedHashesSnapshot());
        return hashes;
    }

    private long GetFileSizeOnDisk(FileInfo file, bool isWine)
    {
        if (isWine)
        {
            return file.Length;
        }

        try
        {
            return _fileCompactor.GetFileSizeOnDisk(file);
        }
        catch (Exception ex)
        {
            Logger.LogTrace(ex, "GetFileSizeOnDisk failed for {file}, using fallback length", file.FullName);
            return file.Length;
        }
    }

    private CacheEvictionOutcome EvictCacheCandidate(CacheInventoryCandidate candidate, string cacheFolder, CancellationToken token)
    {
        if (!_fileDbManager.CanMutateCacheFilePath(candidate.FullPath))
        {
            return new CacheEvictionOutcome(
                CacheEvictionState.Failed,
                new InvalidOperationException($"Refusing to evict unmanaged cache path: {candidate.FullPath}"));
        }

        var deleteResult = TryDeleteFileWithRetry(candidate.FullPath, token);
        if (deleteResult.State is not (CacheEvictionState.Deleted or CacheEvictionState.AlreadyMissing))
        {
            return deleteResult;
        }

        try
        {
            if (TryGetCacheHashAndPrefixedPath(candidate.FullPath, cacheFolder, out var hash, out var prefixedPath))
            {
                _fileDbManager.RemoveHashedFile(hash, prefixedPath);
            }
        }
        catch (Exception ex)
        {
            Logger.LogTrace(ex, "Failed to remove cache DB entry for evicted file {file}", candidate.FullPath);
        }

        return deleteResult;
    }

    private static CacheEvictionOutcome TryDeleteFileWithRetry(string fullPath, CancellationToken token)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < CacheEvictionDeleteAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();

            try
            {
                if (!File.Exists(fullPath))
                {
                    return new CacheEvictionOutcome(CacheEvictionState.AlreadyMissing);
                }

                var attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(fullPath, attributes & ~FileAttributes.ReadOnly);
                }

                File.Delete(fullPath);
                return new CacheEvictionOutcome(CacheEvictionState.Deleted);
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
            }
            catch (IOException ex)
            {
                lastError = ex;
            }
            catch (Exception ex)
            {
                return new CacheEvictionOutcome(CacheEvictionState.Failed, ex);
            }

            if (attempt < CacheEvictionDeleteAttempts - 1)
            {
                var retryDelay = TimeSpan.FromMilliseconds(75 * (attempt + 1));
                if (token.WaitHandle.WaitOne(retryDelay))
                {
                    token.ThrowIfCancellationRequested();
                }
            }
        }

        return new CacheEvictionOutcome(CacheEvictionState.Locked, lastError);
    }

    private static bool TryGetCacheHashAndPrefixedPath(string filePath, string cacheFolder, out string hash, out string prefixedPath)
    {
        hash = string.Empty;
        prefixedPath = string.Empty;

        if (string.IsNullOrEmpty(cacheFolder))
        {
            return false;
        }

        var fileName = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrEmpty(fileName) || !IsSupportedCacheHashName(fileName))
        {
            return false;
        }

        var relative = Path.GetRelativePath(cacheFolder, filePath)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var sanitizedRelative = relative.TrimStart(Path.DirectorySeparatorChar);
        prefixedPath = Path.Combine(FileCacheManager.CachePrefix, sanitizedRelative);
        hash = fileName;
        return true;
    }

    private static bool IsSupportedCacheHashName(string value)
    {
        if (value.Length is not (40 or 64))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    protected override void Dispose(bool disposing)
    {
        _fileDbManager.CachePathAddedOrUpdated -= TrackCacheCandidateAddOrUpdate;
        _fileDbManager.CachePathUsed -= TrackCacheCandidateUse;
        _fileDbManager.CachePathRemoved -= TrackCacheCandidateRemoval;
        _fileDbManager.CacheInventoryReset -= ResetTrackedCacheState;
        _fileDbManager.CacheInventoryDirty -= MarkTrackedCacheDirty;
        _fileCompactor.FileSizeOnDiskChanged -= OnTrackedFileSizeChanged;
        _periodicCalculationTokenSource.Cancel();
        WaitForWorkersAsync().GetAwaiter().GetResult();
        _periodicCalculationTokenSource.Dispose();
        _cacheSizeAuditSemaphore.Dispose();
        base.Dispose(disposing);
    }
}
