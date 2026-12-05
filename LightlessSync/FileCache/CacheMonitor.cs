using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Platform;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.FileCache;

public enum CacheScanState
{
    Idle,
    WaitingForInitialization,
    Paused,
    Running,
}

public sealed partial class CacheMonitor : DisposableMediatorSubscriberBase, IHostedService
{
    private const int PenumbraReconciliationWorkerCount = 2;
    private const int WatcherBufferSize = 64 * 1024;

    private static readonly TimeSpan LightlessWatcherDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PenumbraWatcherDelay = TimeSpan.FromSeconds(1);

    private readonly BtrfsCompressionManager _btrfsCompressionManager;
    private readonly IPlatformFileSystem _fileSystem;
    private readonly CacheSizeTracker _cacheSizeTracker;
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCacheManager _fileCacheManager;
    private readonly IpcCallerPenumbra _penumbra;
    private readonly TimeProvider _timeProvider;

    private readonly WatcherChangeQueue _lightlessChanges = new();
    private readonly PenumbraChangeQueue _penumbraChanges = new();
    private readonly Timer _lightlessWatcherTimer;
    private readonly ITimer _penumbraWatcherTimer;
    private readonly Lock _penumbraTimerLock = new();
    private readonly ReconciliationRequestState _reconciliationRequests = new();
    private readonly Lock _scanLock = new();
    private readonly Lock _watcherLock = new();
    private readonly Lock _monitoringLock = new();

    private CancellationTokenSource _scanCancellationTokenSource = new();
    private Task? _scanTask;
    private long _currentFileProgress;
    private long _scanGeneration;
    private string? _lightlessWatcherPath;
    private string? _penumbraWatcherPath;
    private string? _startupAuditPath;
    private bool _scanWorkerRunning;
    private bool _startupInitialized;
    private int _disposeState;
    private int _lightlessWatcherProcessingScheduled;
    private int _monitoringState;
    private int _watcherProcessing;
    private long _totalFiles;
    private long _totalFilesStorage;

    public CacheMonitor(
        ILogger<CacheMonitor> logger,
        IpcCallerPenumbra penumbra,
        LightlessConfigService configService,
        FileCacheManager fileCacheManager,
        CacheSizeTracker cacheSizeTracker,
        LightlessMediator mediator,
        DalamudUtilService dalamudUtil,
        BtrfsCompressionManager btrfsCompressionManager,
        IPlatformFileSystem fileSystem,
        TimeProvider? timeProvider = null)
        : base(logger, mediator)
    {
        _penumbra = penumbra;
        _configService = configService;
        _fileCacheManager = fileCacheManager;
        _cacheSizeTracker = cacheSizeTracker;
        _dalamudUtil = dalamudUtil;
        _btrfsCompressionManager = btrfsCompressionManager;
        _fileSystem = fileSystem;
        _timeProvider = timeProvider ?? TimeProvider.System;

        _lightlessWatcherTimer = new(ProcessLightlessWatcherChanges);
        _penumbraWatcherTimer = _timeProvider.CreateTimer(ProcessPenumbraWatcherChanges, null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        Mediator.Subscribe<FileCacheInitializedMessage>(this, _ => HandleFileCacheInitialized());
        Mediator.Subscribe<PenumbraInitializedMessage>(this, _ => StartWatchersIfReady());
        Mediator.Subscribe<PenumbraModAddedMessage>(this, message => QueuePenumbraScope(message.ModDirectory));
        Mediator.Subscribe<PenumbraModDeletedMessage>(this, message => QueuePenumbraScope(message.ModDirectory));
        Mediator.Subscribe<PenumbraModMovedMessage>(this, message => QueuePenumbraMove(message.PreviousModDirectory, message.CurrentModDirectory));
        Mediator.Subscribe<HaltScanMessage>(this, message => HaltScan(message.Source));
        Mediator.Subscribe<ResumeScanMessage>(this, message => ResumeScan(message.Source));
        Mediator.Subscribe<DalamudLoginMessage>(this, _ => StartWatchersIfReady());
        Mediator.Subscribe<PenumbraDirectoryChangedMessage>(this, message => HandlePenumbraDirectoryChanged(message.ModDirectory));
    }

    public bool HasPendingScan => ScanState != CacheScanState.Idle;

    public CacheScanState ScanState
    {
        get
        {
            lock (_scanLock)
            {
                if (!_scanWorkerRunning && !_reconciliationRequests.HasPending)
                    return CacheScanState.Idle;
                if (!_fileCacheManager.IsInitialized)
                    return CacheScanState.WaitingForInitialization;
                return HasActiveScanHalt() ? CacheScanState.Paused : CacheScanState.Running;
            }
        }
    }

    public long CurrentFileProgress => Interlocked.Read(ref _currentFileProgress);
    public long FileCacheDriveFree => _cacheSizeTracker.FileCacheDriveFree;
    public long FileCacheSize => _cacheSizeTracker.FileCacheSize;
    internal StorageCapacitySnapshot StorageCapacity => _cacheSizeTracker.StorageCapacity;
    public ConcurrentDictionary<string, int> HaltScanLocks { get; set; } = new(StringComparer.Ordinal);
    public bool IsScanRunning => Volatile.Read(ref _scanWorkerRunning) || Volatile.Read(ref _watcherProcessing) != 0
        || CurrentFileProgress > 0 || TotalFiles > 0;
    public FileSystemWatcher? LightlessWatcher { get; private set; }
    public FileSystemWatcher? PenumbraWatcher { get; private set; }
    public bool StorageIsBtrfs { get; private set; }
    public bool StorageIsNTFS { get; private set; }
    public long TotalFiles => Interlocked.Read(ref _totalFiles);
    public long TotalFilesStorage => Interlocked.Read(ref _totalFilesStorage);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (!_startupInitialized)
        {
            _startupInitialized = true;
            StartWatchersIfReady();
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        await StopScanAsync().ConfigureAwait(false);
        StopMonitoring();
    }

    public void InvokeScan()
        => RequestReconciliation(ReconciliationTarget.All, ReconciliationReason.Manual);

    public bool TryChangeCacheFolder(string folder, out string? error)
    {
        error = "Wait for the current file scan to finish before changing the cache folder.";
        if (!_monitoringLock.TryEnter()) return false;
        try
        {
            lock (_watcherLock)
            lock (_scanLock)
            {
                if (_disposeState != 0 || _scanWorkerRunning || _reconciliationRequests.HasPending)
                    return false;
                if (LightlessWatcher is not null && Directory.Exists(_lightlessWatcherPath))
                {
                    error = "Stop monitoring before changing the cache folder.";
                    return false;
                }
                if (!Directory.Exists(folder))
                {
                    error = "The selected folder is no longer available. Choose another folder.";
                    return false;
                }

                StopMonitoring();
                _configService.Current.CacheFolder = folder;
                _configService.CacheDirectory.Record(folder, true);
                _configService.Current.InitialScanComplete = false;
                _configService.Save();
                error = null;
                return true;
            }
        }
        finally
        {
            _monitoringLock.Exit();
        }
    }

    public void RecalculateFileCacheSize(CancellationToken token)
        => _cacheSizeTracker.RecalculateFileCacheSize(token);

    public void ResetLocks()
        => HaltScanLocks.Clear();

    public void StartLightlessWatcher(string? lightlessPath)
    {
        lock (_monitoringLock)
        {
            lock (_watcherLock)
            {
                StartLightlessWatcherCore(lightlessPath);
            }
        }
    }

    public void StartPenumbraWatcher(string? penumbraPath)
    {
        lock (_monitoringLock)
        {
            lock (_watcherLock)
            {
                StartPenumbraWatcherCore(penumbraPath);
            }
        }
    }

    public void StopMonitoring()
    {
        Logger.LogInformation("Stopping monitoring of Penumbra and Lightless storage folders");
        Volatile.Write(ref _monitoringState, 0);
        lock (_monitoringLock)
        {
            lock (_watcherLock)
            {
                LightlessWatcher?.Dispose();
                PenumbraWatcher?.Dispose();
                LightlessWatcher = null;
                PenumbraWatcher = null;
                _lightlessWatcherPath = null;
                _penumbraWatcherPath = null;
                UpdateFileWatchPaths();
                lock (_scanLock)
                {
                    _startupAuditPath = null;
                }
                ResetWatcherProcessing(_lightlessWatcherTimer, _lightlessChanges, ref _lightlessWatcherProcessingScheduled);
                ResetPenumbraWatcherProcessing();
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            base.Dispose(disposing);
            return;
        }

        base.Dispose(disposing);
        StopScanAsync().GetAwaiter().GetResult();
        StopMonitoring();
        _penumbraWatcherTimer.Dispose();
        _lightlessWatcherTimer.Dispose();
        _scanCancellationTokenSource.Dispose();
    }

    private void HandleFileCacheInitialized()
    {
        StartWatchersIfReady();
        lock (_scanLock)
        {
            if (!_configService.Current.InitialScanComplete
                && !string.IsNullOrWhiteSpace(_configService.Current.CacheFolder))
            {
                _reconciliationRequests.Add(
                    ReconciliationTarget.All,
                    ReconciliationReason.InitialIndex);
            }

            StartReconciliationWorkerLocked();
        }
    }

    private void HandlePenumbraDirectoryChanged(string? modDirectory)
    {
        var previousPath = _penumbraWatcherPath;
        StartWatchersIfReady(modDirectory);
        if (!string.IsNullOrEmpty(_penumbraWatcherPath)
            && !string.Equals(previousPath, _penumbraWatcherPath, StringComparison.OrdinalIgnoreCase)
            && !_configService.Current.InitialScanComplete)
        {
            RequestReconciliation(ReconciliationTarget.All, ReconciliationReason.DirectoryChange);
        }
    }

    private void StartWatchersIfReady(string? penumbraPath = null)
    {
        lock (_monitoringLock)
        {
            if (_disposeState != 0 || !_fileCacheManager.IsInitialized || !_configService.Current.HasValidStorage())
            {
                return;
            }

            StartLightlessWatcher(_configService.Current.CacheFolder);
            var resolvedPenumbraPath = penumbraPath ?? _penumbra.ModDirectory;
            if (_penumbra.APIAvailable && !string.IsNullOrEmpty(resolvedPenumbraPath))
            {
                StartPenumbraWatcher(resolvedPenumbraPath);
                RequestStartupAudit();
                return;
            }

            if (penumbraPath is not null || PenumbraWatcher is not null)
            {
                StartPenumbraWatcher(null);
            }
        }
    }

    private void RequestStartupAudit()
    {
        var path = _penumbraWatcherPath;
        if (!_configService.Current.InitialScanComplete || string.IsNullOrEmpty(path))
        {
            return;
        }

        lock (_scanLock)
        {
            if (string.Equals(_startupAuditPath, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _startupAuditPath = path;
            if (_reconciliationRequests.IsPenumbraCovered(path))
            {
                return;
            }

            _reconciliationRequests.Add(ReconciliationTarget.Penumbra, ReconciliationReason.StartupAudit);
            StartReconciliationWorkerLocked();
        }
    }

    private void HaltScan(string source)
        => HaltScanLocks.AddOrUpdate(source, 1, static (_, count) => count + 1);

    private void ResumeScan(string source)
        => HaltScanLocks.AddOrUpdate(source, 0, static (_, count) => Math.Max(0, count - 1));

    private bool HasActiveScanHalt()
        => HaltScanLocks.Any(static entry => entry.Value > 0);

    private bool IsScanHaltedBy(string source)
        => HaltScanLocks.TryGetValue(source, out var count) && count > 0;

    private static FileSystemWatcher CreateWatcher(string path, bool includeSubdirectories)
        => new()
        {
            Path = path,
            InternalBufferSize = WatcherBufferSize,
            NotifyFilter = NotifyFilters.CreationTime
                | NotifyFilters.LastWrite
                | NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.Size,
            Filter = "*",
            IncludeSubdirectories = includeSubdirectories,
        };

    private static string? NormalizeWatcherPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception)
        {
            return Path.TrimEndingDirectorySeparator(path.Trim());
        }
    }

    private async Task StopScanAsync()
    {
        Task? scanTask;
        lock (_scanLock)
        {
            _reconciliationRequests.Clear();
            _scanCancellationTokenSource.Cancel();
            scanTask = _scanTask;
        }

        if (scanTask is null)
        {
            return;
        }

        try
        {
            await scanTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopping cache reconciliation
        }
    }
}
