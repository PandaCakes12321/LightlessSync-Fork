using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Platform;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Notifications;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.FileCache;

internal enum StorageCapacityState
{
    Unavailable,
    Ready,
    InsufficientSpace
}

internal readonly record struct StorageCapacitySnapshot(
    StorageCapacityState State,
    string? DirectoryPath,
    long AvailableFreeBytes,
    long TotalSizeBytes,
    long SafetyReserveBytes,
    long ReservedBytes,
    long BlockedRequestBytes,
    long RequiredFreeBytes)
{
    public bool IsReady => State == StorageCapacityState.Ready;
}

public sealed class StorageCapacityService : IHostedService, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly ILogger<StorageCapacityService> _logger;
    private readonly LightlessMediator _mediator;
    private readonly LightlessConfigService _configService;
    private readonly Func<string, StorageVolumeSpace> _readDirectorySpace;
    private readonly CancellationTokenSource _pollCancellationTokenSource = new();
    private readonly Lock _stateLock = new();
    private Task? _pollTask;
    private StorageCapacitySnapshot _snapshot;
    private long _reservedBytes;
    private long _blockedRequestBytes;
    private string _observedCacheFolder;
    private int _volumeReadFailureLogged;
    private int _disposeState;

    public StorageCapacityService(
        ILogger<StorageCapacityService> logger,
        LightlessMediator mediator,
        LightlessConfigService configService,
        IPlatformFileSystem fileSystem)
        : this(logger, mediator, configService, path =>
        {
            PlatformStorageSpace space = fileSystem.GetStorageSpace(path);
            return new StorageVolumeSpace(space.AvailableBytes, space.TotalBytes);
        })
    {
    }

    internal StorageCapacityService(
        ILogger<StorageCapacityService> logger,
        LightlessMediator mediator,
        LightlessConfigService configService,
        Func<string, StorageVolumeSpace> readDirectorySpace)
    {
        _logger = logger;
        _mediator = mediator;
        _configService = configService;
        _readDirectorySpace = readDirectorySpace;
        _observedCacheFolder = _configService.Current.CacheFolder;
        _configService.ConfigSave += OnConfigurationChanged;
        _configService.ConfigReload += OnConfigurationChanged;
    }

    internal StorageCapacitySnapshot Snapshot
    {
        get
        {
            lock (_stateLock)
            {
                return _snapshot;
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        Refresh();
        _pollTask = Task.Run(() => PollAsync(_pollCancellationTokenSource.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        await _pollCancellationTokenSource.CancelAsync().ConfigureAwait(false);
        if (_pollTask is not null)
        {
            try
            {
                await _pollTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_pollCancellationTokenSource.IsCancellationRequested)
            {
            }
        }
    }

    internal bool TryReserve(long requestedBytes, out IDisposable? reservation)
    {
        reservation = null;
        var volume = ReadVolumeSpace();
        CapacityStateChange change;

        lock (_stateLock)
        {
            if (volume is not { } availableVolume)
            {
                change = UpdateUnavailableUnsafe(notify: true);
            }
            else
            {
                var safeRequestedBytes = Math.Max(0, requestedBytes);
                var decision = StorageCapacityPolicy.Evaluate(availableVolume.Space, _reservedBytes,
                    safeRequestedBytes);
                if (decision.CanWrite)
                {
                    _reservedBytes = StorageCapacityPolicy.SaturatingAdd(_reservedBytes, safeRequestedBytes);
                    if (safeRequestedBytes >= _blockedRequestBytes)
                    {
                        _blockedRequestBytes = 0;
                    }

                    change = UpdateAvailableUnsafe(availableVolume, notify: true);
                    reservation = new StorageReservation(this, safeRequestedBytes);
                }
                else
                {
                    _blockedRequestBytes = Math.Max(_blockedRequestBytes, safeRequestedBytes);
                    change = UpdateAvailableUnsafe(availableVolume, notify: true);
                }
            }
        }

        Publish(change);
        return reservation is not null;
    }

    internal void ReportWriteFailure(long requestedBytes, Exception exception)
    {
        if (!StorageFailureClassifier.IsDiskFull(exception))
        {
            return;
        }

        var volume = ReadVolumeSpace();
        CapacityStateChange change;
        lock (_stateLock)
        {
            _blockedRequestBytes = Math.Max(_blockedRequestBytes, Math.Max(0, requestedBytes));
            change = volume is { } availableVolume
                ? UpdateAvailableUnsafe(availableVolume, notify: true, reservationCreditBytes: requestedBytes)
                : UpdateUnavailableUnsafe(notify: true);
        }

        Publish(change);
    }

    internal void Refresh()
    {
        var volume = ReadVolumeSpace();
        CapacityStateChange change;
        lock (_stateLock)
        {
            change = volume is { } availableVolume
                ? UpdateAvailableUnsafe(availableVolume, notify: false)
                : UpdateUnavailableUnsafe(notify: false);
        }

        Publish(change);
    }

    internal Dictionary<string, object?> GetDiagnosticInfo()
    {
        var snapshot = Snapshot;
        return new Dictionary<string, object?>
        {
            ["state"] = snapshot.State.ToString(),
            ["directoryPath"] = snapshot.DirectoryPath,
            ["availableFreeBytes"] = snapshot.AvailableFreeBytes,
            ["totalSizeBytes"] = snapshot.TotalSizeBytes,
            ["safetyReserveBytes"] = snapshot.SafetyReserveBytes,
            ["reservedBytes"] = snapshot.ReservedBytes,
            ["blockedRequestBytes"] = snapshot.BlockedRequestBytes,
            ["requiredFreeBytes"] = snapshot.RequiredFreeBytes,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        _configService.ConfigSave -= OnConfigurationChanged;
        _configService.ConfigReload -= OnConfigurationChanged;
        _pollCancellationTokenSource.Cancel();
        try
        {
            _pollTask?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_pollCancellationTokenSource.IsCancellationRequested)
        {
        }
        _pollCancellationTokenSource.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            Refresh();
        }
    }

    private void OnConfigurationChanged(object? sender, EventArgs args)
    {
        _ = sender;
        _ = args;
        var cacheFolder = _configService.Current.CacheFolder;
        lock (_stateLock)
        {
            if (!string.Equals(_observedCacheFolder, cacheFolder, StringComparison.OrdinalIgnoreCase))
            {
                _observedCacheFolder = cacheFolder;
                _blockedRequestBytes = 0;
            }
        }

        Refresh();
    }

    private void Release(long reservedBytes)
    {
        lock (_stateLock)
        {
            _reservedBytes = Math.Max(0, _reservedBytes - Math.Max(0, reservedBytes));
            if (_snapshot.IsReady && _blockedRequestBytes == 0)
            {
                _snapshot = _snapshot with { ReservedBytes = _reservedBytes };
                return;
            }
        }

        Refresh();
    }

    private CapacityStateChange UpdateAvailableUnsafe(
        AvailableVolume volume,
        bool notify,
        long reservationCreditBytes = 0)
    {
        var reservedForPendingRequest = _blockedRequestBytes > 0
            ? Math.Max(0, _reservedBytes - Math.Max(0, reservationCreditBytes))
            : 0;
        var decision = StorageCapacityPolicy.Evaluate(volume.Space, reservedForPendingRequest,
            _blockedRequestBytes);
        var nextState = decision.CanWrite ? StorageCapacityState.Ready : StorageCapacityState.InsufficientSpace;
        var previousState = _snapshot.State;
        var previousRequiredFreeBytes = _snapshot.RequiredFreeBytes;
        _snapshot = new StorageCapacitySnapshot(
            nextState,
            volume.DirectoryPath,
            volume.Space.AvailableFreeBytes,
            volume.Space.TotalSizeBytes,
            decision.SafetyReserveBytes,
            _reservedBytes,
            _blockedRequestBytes,
            decision.RequiredFreeBytes);

        var pressureStarted = nextState == StorageCapacityState.InsufficientSpace
                              && previousState != StorageCapacityState.InsufficientSpace;
        var pressureIncreased = nextState == StorageCapacityState.InsufficientSpace
                                && decision.RequiredFreeBytes > previousRequiredFreeBytes;
        var recovered = nextState == StorageCapacityState.Ready && previousState != StorageCapacityState.Ready;
        if (recovered)
        {
            _blockedRequestBytes = 0;
            _snapshot = _snapshot with
            {
                BlockedRequestBytes = 0,
                RequiredFreeBytes = decision.SafetyReserveBytes
            };
        }

        return new CapacityStateChange(pressureStarted, pressureIncreased, recovered, notify, _snapshot);
    }

    private CapacityStateChange UpdateUnavailableUnsafe(bool notify)
    {
        _snapshot = new StorageCapacitySnapshot(
            StorageCapacityState.Unavailable,
            null,
            0,
            0,
            StorageCapacityPolicy.MinimumSafetyReserveBytes,
            _reservedBytes,
            _blockedRequestBytes,
            StorageCapacityPolicy.MinimumSafetyReserveBytes);
        return new CapacityStateChange(false, false, false, notify, _snapshot);
    }

    private void Publish(CapacityStateChange change)
    {
        if (change.PressureStarted || change.PressureIncreased)
        {
            _mediator.Publish(new StoragePressureDetectedMessage(change.Snapshot.RequiredFreeBytes));
        }

        if (change.Recovered)
        {
            _logger.LogInformation("Storage capacity recovered with {availableBytes} bytes available",
                change.Snapshot.AvailableFreeBytes);
            _mediator.Publish(new StorageCapacityRecoveredMessage());
            _mediator.Publish(NotificationAlerts.Resolved(NotificationAlertIds.PhysicalStorageUnavailable));
        }

        if (!change.Notify || change.Snapshot.State == StorageCapacityState.Ready)
        {
            return;
        }

        var unavailable = change.Snapshot.State == StorageCapacityState.Unavailable;
        if (unavailable)
        {
            _logger.LogWarning("Storage capacity is unavailable for {folder}", _configService.Current.CacheFolder);
        }
        else
        {
            _logger.LogWarning(
                "Insufficient storage capacity: {availableBytes} bytes available, {requiredBytes} bytes required",
                change.Snapshot.AvailableFreeBytes,
                change.Snapshot.RequiredFreeBytes);
        }

        _mediator.Publish(NotificationAlerts.Active(
            NotificationAlertIds.PhysicalStorageUnavailable,
            unavailable ? "Storage folder is unavailable" : "Not enough storage space",
            unavailable
                ? "Lightless paused downloads because the storage folder cannot be accessed. " +
                  "Restore the drive or move the storage folder. Downloads resume automatically when it is available."
                : $"Lightless paused downloads because only {FormatGiB(change.Snapshot.AvailableFreeBytes)} is free. " +
                  $"Make at least {FormatGiB(change.Snapshot.RequiredFreeBytes)} available or move the storage folder. " +
                  "Downloads resume automatically after space becomes available.",
            NotificationType.Error,
            TimeSpan.FromSeconds(30)));
    }

    private AvailableVolume? ReadVolumeSpace()
    {
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrWhiteSpace(cacheFolder))
        {
            return null;
        }

        try
        {
            string directoryPath = Path.GetFullPath(cacheFolder);
            if (!Path.EndsInDirectorySeparator(directoryPath))
            {
                directoryPath += Path.DirectorySeparatorChar;
            }

            StorageVolumeSpace space = _readDirectorySpace(directoryPath);

            Interlocked.Exchange(ref _volumeReadFailureLogged, 0);
            return new AvailableVolume(directoryPath, space);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _volumeReadFailureLogged, 1) == 0)
            {
                _logger.LogWarning(ex, "Could not determine storage capacity for {folder}", cacheFolder);
            }
            else
            {
                _logger.LogDebug(ex, "Storage capacity remains unavailable for {folder}", cacheFolder);
            }

            return null;
        }
    }

    private static string FormatGiB(long bytes)
        => $"{Math.Max(0, bytes) / (1024d * 1024d * 1024d):F1} GiB";

    private readonly record struct AvailableVolume(string DirectoryPath, StorageVolumeSpace Space);

    private readonly record struct CapacityStateChange(
        bool PressureStarted,
        bool PressureIncreased,
        bool Recovered,
        bool Notify,
        StorageCapacitySnapshot Snapshot);

    private sealed class StorageReservation(StorageCapacityService owner, long bytes) : IDisposable
    {
        private StorageCapacityService? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(bytes);
        }
    }
}
