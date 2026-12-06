using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Threading.Channels;

namespace LightlessSync.Services;

public sealed class PenumbraTempCollectionJanitor : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly IpcManager _ipc;
    private readonly TempCollectionConfigService _config;
    private readonly LightlessConfigService _cacheConfig;
    private readonly CancellationTokenSource _cleanupCts = new();
    private readonly Lock _stateLock = new();
    private readonly Lock _lifecycleLock = new();
    private readonly HashSet<Guid> _activeCollections = [];
    private readonly Dictionary<Guid, PairPenumbraSessionSnapshot?> _inactiveCollections = [];
    private readonly Dictionary<Guid, string> _mcdfExtractionPaths = [];
    private readonly SemaphoreSlim _cleanupLock = new(1, 1);
    private readonly Channel<byte> _inactiveCleanupSignal = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    private Task? _cleanupTask;
    private Task? _stopTask;
    private readonly HostProcessIdentity _host = HostProcessIdentity.Current;
    private int _cleanupStarted;
    private int _cleanupResourcesDisposed;
    private const int CleanupBatchSize = 5;
    private static readonly TimeSpan StartupPruneDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupDelay = TimeSpan.FromHours(12);
    private static readonly TimeSpan InactiveCleanupRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IpcRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CleanupBatchDelay = TimeSpan.FromSeconds(2);

    public PenumbraTempCollectionJanitor(
        ILogger<PenumbraTempCollectionJanitor> logger,
        LightlessMediator mediator,
        IpcManager ipc,
        TempCollectionConfigService config, LightlessConfigService cacheConfig) : base(logger, mediator)
    {
        _ipc = ipc;
        _config = config;
        _cacheConfig = cacheConfig;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _cleanupStarted, 1) == 0)
        {
            _cleanupTask = Task.WhenAll(
                RunPeriodicCleanupLoopAsync(_cleanupCts.Token),
                RunInactiveCleanupLoopAsync(_cleanupCts.Token));
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => EnsureCleanupStopped().WaitAsync(cancellationToken);

    private Task EnsureCleanupStopped()
    {
        lock (_lifecycleLock)
        {
            return _stopTask ??= StopCleanupCoreAsync(_cleanupTask);
        }
    }

    private async Task StopCleanupCoreAsync(Task? cleanupTask)
    {
        try
        {
            TouchActiveCurrentProcessEntries();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed updating active temp collection records during shutdown");
        }

        _inactiveCleanupSignal.Writer.TryComplete();
        await _cleanupCts.CancelAsync().ConfigureAwait(false);
        if (cleanupTask is not null)
        {
            await cleanupTask.ConfigureAwait(false);
        }
    }

    public void Register(Guid id)
        => Register(id, null);

    internal void Register(Guid id, string? mcdfExtractionPath)
    {
        if (id == Guid.Empty) return;
        lock (_stateLock)
        {
            _activeCollections.Add(id);
            ReleaseInactiveCollection(id);
            if (mcdfExtractionPath is not null)
                _mcdfExtractionPaths[id] = mcdfExtractionPath;

            var changed = false;
            var config = _config.Current;
            var entries = EnsureEntriesList(config, ref changed);

            var now = DateTime.UtcNow;
            var existing = entries.FirstOrDefault(entry => entry.Id == id);
            if (existing is null)
            {
                entries.Add(new OrphanableTempCollectionEntry
                {
                    Id = id,
                    McdfExtractionPath = mcdfExtractionPath,
                    RegisteredAtUtc = now,
                    LastSeenAtUtc = now,
                    HostProcessId = _host.Id,
                    HostProcessStartedAtUtc = _host.StartedAtUtc
                });
                changed = true;
            }
            else
            {
                changed |= MarkEntryCurrent(existing, now, refreshRegisteredAt: true);
                if (mcdfExtractionPath is not null && !string.Equals(existing.McdfExtractionPath, mcdfExtractionPath, StringComparison.Ordinal))
                {
                    existing.McdfExtractionPath = mcdfExtractionPath;
                    changed = true;
                }
            }

            if (changed)
            {
                _config.Save();
            }
        }
    }

    private void ReleaseInactiveCollection(Guid id)
    {
        if (_inactiveCollections.Remove(id, out var collection))
        {
            collection?.DisposeSources();
        }
    }

    private void ForgetCollectionArtifacts(Guid id)
    {
        ReleaseInactiveCollection(id);
        _mcdfExtractionPaths.Remove(id);
    }

    public void Unregister(Guid id)
    {
        if (id == Guid.Empty) return;
        lock (_stateLock)
        {
            _activeCollections.Remove(id);
            ForgetCollectionArtifacts(id);

            var changed = false;
            var config = _config.Current;
            var entries = EnsureEntriesList(config, ref changed);
            changed |= entries.Update(items => items.RemoveAll(entry => entry.Id == id));
            if (changed)
            {
                _config.Save();
            }
        }
    }

    internal async Task UnregisterCharaCollectionAsync(Guid id)
    {
        string? extractionPath = FindMcdfExtractionPath(id);
        if (extractionPath is not null
            && !await Task.Run(() => McdfExtractionDirectory.TryDelete(extractionPath, Logger), CancellationToken.None)
                .ConfigureAwait(false))
        {
            RelinquishCollectionForCleanupRetry(id);
            return;
        }

        Unregister(id);
    }

    private string? FindMcdfExtractionPath(Guid id)
    {
        lock (_stateLock)
        {
            if (_mcdfExtractionPaths.TryGetValue(id, out string? path))
                return path;

            return _config.ReadCurrent().OrphanableTempCollectionEntries?
                .FirstOrDefault(entry => entry?.Id == id)?.McdfExtractionPath;
        }
    }

    /// <summary>
    /// Takes ownership of a collection and its installed mod state until background deletion succeeds.
    /// Its saved record is kept for retries.
    /// </summary>
    internal void RelinquishCollectionForCleanupRetry(PairPenumbraSessionSnapshot collection)
        => RelinquishCollectionForCleanupRetry(collection.CollectionId, collection);

    internal void RelinquishCollectionForCleanupRetry(Guid id)
        => RelinquishCollectionForCleanupRetry(id, null);

    private void RelinquishCollectionForCleanupRetry(Guid id, PairPenumbraSessionSnapshot? collection)
    {
        if (id == Guid.Empty)
        {
            collection?.DisposeSources();
            return;
        }

        lock (_stateLock)
        {
            if (Volatile.Read(ref _cleanupResourcesDisposed) != 0)
            {
                collection?.DisposeSources();
                return;
            }

            _activeCollections.Remove(id);
            if (_inactiveCollections.TryGetValue(id, out var previous))
            {
                previous?.DisposeSources(collection);
            }
            _inactiveCollections[id] = collection;
        }

        _inactiveCleanupSignal.Writer.TryWrite(0);
    }

    private async Task RunPeriodicCleanupLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(StartupPruneDelay, token).ConfigureAwait(false);
            PrepareEligibleCleanupRetries(DateTime.UtcNow, token);

            while (!token.IsCancellationRequested)
            {
                await Task.Delay(CleanupDelay, token).ConfigureAwait(false);
                var expired = PrepareEligibleCleanupRetries(DateTime.UtcNow, token);
                if (expired.Count != 0)
                    await RunCleanupPassAsync(expired, token, "orphaned").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error cleaning orphaned temp collections");
        }
    }

    private async Task RunInactiveCleanupLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await _inactiveCleanupSignal.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    return;
                }

                while (_inactiveCleanupSignal.Reader.TryRead(out _))
                {
                }

                await Task.Delay(InactiveCleanupRetryDelay, token).ConfigureAwait(false);
                while (!token.IsCancellationRequested)
                {
                    Guid[] inactive = SnapshotInactiveCollections();
                    if (inactive.Length == 0)
                    {
                        break;
                    }

                    await RunCleanupPassAsync(inactive, token, "inactive").ConfigureAwait(false);
                    if (HasInactiveCollections())
                    {
                        await Task.Delay(InactiveCleanupRetryDelay, token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error cleaning inactive temp collections");
        }
    }

    internal IReadOnlyList<Guid> PrepareEligibleCleanupRetries(DateTime utcNow, CancellationToken token = default)
    {
        McdfExtractionDirectory.ReclaimAbandoned(_cacheConfig.ReadCurrent().CacheFolder, Logger, token);
        lock (_stateLock)
        {
            var config = _config.Current;
            var changed = false;
            var entries = EnsureEntriesList(config, ref changed);
            if (entries.Count == 0)
            {
                if (changed)
                {
                    _config.Save();
                }
                return [];
            }

            var now = ToUtc(utcNow);
            changed |= EnsureEntryTimes(entries, now);
            changed |= RemovePreviousHostEntries(entries);

            var cutoff = now - CleanupDelay;
            var eligible = entries
                .Where(entry => !_activeCollections.Contains(entry.Id) &&
                                (entry.McdfExtractionPath is null || !IsPreviousHostEntry(entry)) &&
                                (_inactiveCollections.ContainsKey(entry.Id) ||
                                 (entry.LastSeenAtUtc != DateTime.MinValue && ToUtc(entry.LastSeenAtUtc) <= cutoff)))
                .Select(entry => entry.Id)
                .Distinct()
                .ToList();

            if (changed)
            {
                _config.Save();
            }

            return eligible;
        }
    }

    private async Task RunCleanupPassAsync(
        IReadOnlyList<Guid> collectionIds,
        CancellationToken token,
        string reason)
    {
        while (!_ipc.Penumbra.APIAvailable)
            await Task.Delay(IpcRetryDelay, token).ConfigureAwait(false);

        await _cleanupLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await CleanupCollectionsAsync(collectionIds, token, reason).ConfigureAwait(false);
        }
        finally
        {
            _cleanupLock.Release();
        }
    }

    private async Task CleanupCollectionsAsync(
        IReadOnlyList<Guid> collectionIds,
        CancellationToken token,
        string reason)
    {
        var appId = Guid.NewGuid();
        Logger.Log(
            string.Equals(reason, "inactive", StringComparison.Ordinal) ? LogLevel.Debug : LogLevel.Information,
            "Cleaning up {count} {reason} Lightless temp collections",
            collectionIds.Count,
            reason);

        HashSet<Guid> removedIds = [];
        foreach (var id in collectionIds)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            if (IsActiveCollection(id))
            {
                continue;
            }

            try
            {
                // Orphan records survive a Lightless reload and identify collections
                // only by Penumbra's randomly generated GUID. This delete-only path
                // may therefore remove a collection from an older Penumbra session.
                // The checks above exclude collections owned by this Lightless run.
                var result = await _ipc.Penumbra.RemoveTemporaryCollectionAsync(Logger, appId, id).ConfigureAwait(false);
                if (!PenumbraCollections.IsRemovalAcknowledged(result))
                {
                    Logger.LogDebug("Keeping {reason} temp collection {id} after cleanup returned {result}", reason, id, result);
                    continue;
                }

                if (FindMcdfExtractionPath(id) is { } path && !McdfExtractionDirectory.TryDelete(path, Logger))
                    continue;

                removedIds.Add(id);
                if (removedIds.Count % CleanupBatchSize == 0)
                {
                    try
                    {
                        await Task.Delay(CleanupBatchDelay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed removing {reason} temp collection {id}", reason, id);
            }
        }

        if (removedIds.Count == 0)
        {
            return;
        }

        lock (_stateLock)
        {
            var config = _config.Current;
            var changed = false;
            var entries = EnsureEntriesList(config, ref changed);
            removedIds.RemoveWhere(_activeCollections.Contains);
            foreach (var id in removedIds)
                ForgetCollectionArtifacts(id);

            if (removedIds.Count != 0)
                changed |= entries.Update(items => items.RemoveAll(entry => removedIds.Contains(entry.Id)));
            if (changed)
            {
                _config.Save();
            }
        }
    }

    private Guid[] SnapshotInactiveCollections()
    {
        lock (_stateLock)
        {
            return [.. _inactiveCollections.Keys];
        }
    }

    private bool HasInactiveCollections()
    {
        lock (_stateLock)
        {
            return _inactiveCollections.Count != 0;
        }
    }

    private bool RemovePreviousHostEntries(SnapshotList<OrphanableTempCollectionEntry> entries)
    {
        var previousHostEntries = entries
            .Where(IsPreviousHostEntry)
            .Where(entry => !_activeCollections.Contains(entry.Id))
            .Where(entry => entry.McdfExtractionPath is not { } path
                || McdfExtractionDirectory.TryDelete(path, Logger, abandonedOnly: true))
            .Select(entry => entry.Id)
            .ToHashSet();
        if (previousHostEntries.Count == 0)
        {
            return false;
        }

        Logger.LogInformation("Dropping {count} stale Lightless temp collection records from a previous game process", previousHostEntries.Count);
        return entries.Update(items => items.RemoveAll(entry => previousHostEntries.Contains(entry.Id)));
    }

    private bool IsPreviousHostEntry(OrphanableTempCollectionEntry entry)
    {
        if (entry.HostProcessStartedAtUtc != DateTime.MinValue)
        {
            return !_host.Matches(new(entry.HostProcessId, entry.HostProcessStartedAtUtc));
        }

        return entry.RegisteredAtUtc != DateTime.MinValue && _host.StartedAtUtc != DateTime.MinValue
            && ToUtc(entry.RegisteredAtUtc) < _host.StartedAtUtc - HostProcessIdentity.StartTimeTolerance;
    }

    private bool IsActiveCollection(Guid id)
    {
        lock (_stateLock)
        {
            return _activeCollections.Contains(id);
        }
    }

    private static DateTime ToUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        Task stopTask = EnsureCleanupStopped();
        if (stopTask.IsCompleted)
        {
            DisposeCleanupResources();
        }
        else
        {
            _ = stopTask.ContinueWith(
                static (_, state) => ((PenumbraTempCollectionJanitor)state!).DisposeCleanupResources(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        base.Dispose(disposing);
    }

    private void DisposeCleanupResources()
    {
        if (Interlocked.Exchange(ref _cleanupResourcesDisposed, 1) != 0)
        {
            return;
        }

        lock (_stateLock)
        {
            foreach (PairPenumbraSessionSnapshot? collection in _inactiveCollections.Values)
            {
                collection?.DisposeSources();
            }
            _inactiveCollections.Clear();
            _mcdfExtractionPaths.Clear();
        }

        _cleanupLock.Dispose();
        _cleanupCts.Dispose();
    }

    private void TouchActiveCurrentProcessEntries()
    {
        lock (_stateLock)
        {
            if (_activeCollections.Count == 0)
            {
                return;
            }

            var changed = false;
            var now = DateTime.UtcNow;
            var config = _config.Current;
            var entries = EnsureEntriesList(config, ref changed);
            foreach (var entry in entries)
            {
                if (_activeCollections.Contains(entry.Id))
                {
                    changed |= MarkEntryCurrent(entry, now, refreshRegisteredAt: false);
                }
            }

            if (changed)
            {
                _config.Save();
            }
        }
    }

    private bool MarkEntryCurrent(OrphanableTempCollectionEntry entry, DateTime now, bool refreshRegisteredAt)
    {
        var changed = false;
        if ((refreshRegisteredAt || entry.RegisteredAtUtc == DateTime.MinValue) && entry.RegisteredAtUtc != now)
        {
            entry.RegisteredAtUtc = now;
            changed = true;
        }

        if (entry.LastSeenAtUtc != now)
        {
            entry.LastSeenAtUtc = now;
            changed = true;
        }

        if (entry.HostProcessId != _host.Id)
        {
            entry.HostProcessId = _host.Id;
            changed = true;
        }

        if (!HostProcessIdentity.IsSameStartTime(entry.HostProcessStartedAtUtc, _host.StartedAtUtc))
        {
            entry.HostProcessStartedAtUtc = _host.StartedAtUtc;
            changed = true;
        }

        return changed;
    }

    private static bool EnsureEntryTimes(SnapshotList<OrphanableTempCollectionEntry> entries, DateTime now)
    {
        var changed = false;
        foreach (var entry in entries)
        {
            if (entry.RegisteredAtUtc == DateTime.MinValue)
            {
                entry.RegisteredAtUtc = now;
                changed = true;
            }

            if (entry.LastSeenAtUtc == DateTime.MinValue)
            {
                entry.LastSeenAtUtc = entry.RegisteredAtUtc;
                changed = true;
            }
        }

        return changed;
    }

    private static SnapshotList<OrphanableTempCollectionEntry> EnsureEntriesList(TempCollectionConfig config, ref bool changed)
    {
        var entries = config.OrphanableTempCollectionEntries;
        if (entries is null)
        {
            entries = [];
            config.OrphanableTempCollectionEntries = entries;
            changed = true;
            return entries;
        }

        changed |= entries.Update(static items => items.RemoveAll(static entry => entry is null || entry.Id == Guid.Empty));
        return entries;
    }
}
