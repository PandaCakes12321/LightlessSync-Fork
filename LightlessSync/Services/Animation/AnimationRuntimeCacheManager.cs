using System.Collections.Concurrent;
using System.Text.Json;
using LightlessSync.LightlessConfiguration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Task = System.Threading.Tasks.Task;

namespace LightlessSync.Services.Animation;

internal sealed class AnimationRuntimeCacheManager : IHostedService, IDisposable
{
    private const int SnapshotVersion = 1;
    private const int CheckpointIntervalMs = 5000;
    private const int CheckpointMutationThreshold = 64;
    private static readonly TimeSpan CheckpointAttemptInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckpointStaleness = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PapEntryMaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan SkeletonEntryMaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan PapValidationEntryMaxAge = TimeSpan.FromMinutes(60);
    private const int MaxPapEntries = 2000;
    private const int MaxSkeletonEntries = 500;
    private const int MaxPapValidationEntries = 1337;

    private readonly ILogger<AnimationRuntimeCacheManager> _logger;
    private readonly AnimationCacheMutationService _mutationService;
    private readonly string _snapshotPath;
    private readonly string _snapshotBakPath;
    private readonly string _currentGameDataVersion;
    private readonly Lock _mutationLock = new();
    private readonly Lock _snapshotLock = new();
    private readonly Timer _checkpointTimer;
    private readonly ConcurrentDictionary<string, CachedPapMetadataCacheEntry> _papMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedSkeletonCapabilityCacheEntry> _skeletonCapabilities = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PapValidationRuntimeCacheEntry> _papValidationResults = new(StringComparer.Ordinal);
    private long _mutationCountSinceCheckpoint;
    private long _mutationVersion;
    private DateTime _lastCheckpointUtc = DateTime.UtcNow;
    private DateTime _lastCheckpointAttemptUtc = DateTime.MinValue;
    private volatile bool _checkpointDirty;
    private bool _disposed;

    private readonly record struct PapValidationRuntimeCacheEntry(bool IsCompatible, string Reason, DateTime CreatedUtc);

    public AnimationRuntimeCacheManager(
        ILogger<AnimationRuntimeCacheManager> logger,
        LightlessConfigService configService,
        AnimationCacheMutationService mutationService)
        : this(logger, configService.ConfigurationDirectory, mutationService, AnimationCacheUtility.ResolveGameDataVersion())
    {
    }

    internal AnimationRuntimeCacheManager(
        ILogger<AnimationRuntimeCacheManager> logger,
        string configurationDirectory,
        AnimationCacheMutationService mutationService,
        string currentGameDataVersion)
    {
        _logger = logger;
        _mutationService = mutationService;
        _currentGameDataVersion = AnimationCacheUtility.NormalizeGameDataVersion(currentGameDataVersion);
        _snapshotPath = Path.Combine(configurationDirectory, "AnimationRuntimeCache.json");
        _snapshotBakPath = _snapshotPath + ".bak";
        _checkpointTimer = new Timer(CheckpointTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
    }

    public bool TryGetPapMetadata(string hash, out PapMetadata metadata)
    {
        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (_papMetadata.TryGetValue(normalizedHash, out var cachedEntry))
        {
            TouchPapMetadataOnRead(normalizedHash, cachedEntry);
            metadata = cachedEntry.ToMetadata();
            return true;
        }

        metadata = null!;
        return false;
    }

    public void UpsertPapMetadata(string hash, CachedPapMetadataCacheEntry entry, bool persistMutation = true)
    {
        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash) || entry.Revision != CachedPapMetadataCacheEntry.CurrentRevision)
            return;

        var clonedEntry = entry.Copy();
        clonedEntry.LastSeenUtc = DateTime.UtcNow;
        lock (_mutationLock)
        {
            _papMetadata[normalizedHash] = clonedEntry;
            if (persistMutation)
                _mutationService.AppendUpsertPapMetadata(normalizedHash, clonedEntry);

            MarkMutationPersisted();
        }
    }

    public void DeletePapMetadata(string hash, bool persistMutation = true)
    {
        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
            return;

        lock (_mutationLock)
        {
            _papMetadata.TryRemove(normalizedHash, out _);
            if (persistMutation)
                _mutationService.AppendDeletePapMetadata(normalizedHash);

            MarkMutationPersisted();
        }
    }

    public bool TryGetSkeletonCapability(string identity, out SkeletonDefinition definition)
    {
        var normalizedIdentity = AnimationCacheUtility.NormalizeCacheKey(identity);
        if (_skeletonCapabilities.TryGetValue(normalizedIdentity, out var cachedEntry) && cachedEntry.Revision == CachedSkeletonCapabilityCacheEntry.CurrentRevision)
        {
            TouchSkeletonCapabilityOnRead(normalizedIdentity, cachedEntry);
            definition = cachedEntry.ToDefinition();
            return true;
        }

        definition = null!;
        return false;
    }

    public bool TryGetPapValidationResult(string cacheKey, out bool isCompatible, out string reason)
    {
        isCompatible = default;
        reason = string.Empty;

        var normalizedKey = AnimationCacheUtility.NormalizeCacheKey(cacheKey);
        if (string.IsNullOrWhiteSpace(normalizedKey))
            return false;

        if (!_papValidationResults.TryGetValue(normalizedKey, out var entry))
            return false;

        if ((DateTime.UtcNow - entry.CreatedUtc) > PapValidationEntryMaxAge)
        {
            _papValidationResults.TryRemove(new KeyValuePair<string, PapValidationRuntimeCacheEntry>(normalizedKey, entry));
            return false;
        }

        isCompatible = entry.IsCompatible;
        reason = entry.Reason;
        return true;
    }

    public void UpsertPapValidationResult(string cacheKey, bool isCompatible, string reason)
    {
        var normalizedKey = AnimationCacheUtility.NormalizeCacheKey(cacheKey);
        if (string.IsNullOrWhiteSpace(normalizedKey))
            return;

        _papValidationResults[normalizedKey] = new PapValidationRuntimeCacheEntry(isCompatible, reason, DateTime.UtcNow);
        PruneValidationResults();
    }

    public void UpsertSkeletonCapability(SkeletonDefinition definition, bool persistMutation = true)
    {
        var normalizedIdentity = AnimationCacheUtility.NormalizeCacheKey(definition.Identity);
        if (string.IsNullOrWhiteSpace(normalizedIdentity))
            return;

        var ownedEntry = CachedSkeletonCapabilityCacheEntry.FromDefinition(definition);
        ownedEntry.LastSeenUtc = DateTime.UtcNow;
        lock (_mutationLock)
        {
            _skeletonCapabilities[normalizedIdentity] = ownedEntry;
            if (persistMutation)
                _mutationService.AppendUpsertSkeletonCapability(normalizedIdentity, ownedEntry, _currentGameDataVersion);

            MarkMutationPersisted();
        }
    }

    public void DeleteSkeletonCapability(string identity, bool persistMutation = true)
    {
        var normalizedIdentity = AnimationCacheUtility.NormalizeCacheKey(identity);
        if (string.IsNullOrWhiteSpace(normalizedIdentity))
            return;

        lock (_mutationLock)
        {
            _skeletonCapabilities.TryRemove(normalizedIdentity, out _);
            if (persistMutation)
                _mutationService.AppendDeleteSkeletonCapability(normalizedIdentity, _currentGameDataVersion);

            MarkMutationPersisted();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
        => Task.Run(LoadStartupSnapshot, cancellationToken);

    private void LoadStartupSnapshot()
    {
        lock (_snapshotLock)
        {
            if (_disposed)
                return;

            LoadSnapshotAndReplayMutations();
            _checkpointTimer.Change(CheckpointIntervalMs, CheckpointIntervalMs);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_snapshotLock)
        {
            if (_disposed)
                return Task.CompletedTask;

            _checkpointTimer.Change(Timeout.Infinite, Timeout.Infinite);
            TryCheckpoint(cancellationToken, force: true);
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_snapshotLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _checkpointTimer.Dispose();
        }
    }

    private void LoadSnapshotAndReplayMutations()
    {
        var staleVanillaSkeletonsSkipped = false;
        var loadedSnapshot = TryLoadSnapshot();
        var ignorePersistedVanillaSkeletons = loadedSnapshot != null
            && ShouldIgnorePersistedVanillaSkeletons(loadedSnapshot.GameDataVersion);
        if (loadedSnapshot != null)
        {
            foreach (var (hash, entry) in loadedSnapshot.PapMetadata)
            {
                var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
                if (string.IsNullOrWhiteSpace(normalizedHash) || entry is null || entry.Revision != CachedPapMetadataCacheEntry.CurrentRevision)
                    continue;

                _papMetadata[normalizedHash] = NormalizePapMetadataEntry(entry);
            }

            foreach (var (identity, entry) in loadedSnapshot.SkeletonCapabilities)
            {
                var normalizedIdentity = AnimationCacheUtility.NormalizeCacheKey(identity);
                if (string.IsNullOrWhiteSpace(normalizedIdentity) || entry is null || entry.Revision != CachedSkeletonCapabilityCacheEntry.CurrentRevision)
                    continue;

                if (ignorePersistedVanillaSkeletons && AnimationSkeletonUtility.IsVanillaSkeletonIdentity(normalizedIdentity))
                {
                    staleVanillaSkeletonsSkipped = true;
                    continue;
                }

                _skeletonCapabilities[normalizedIdentity] = NormalizeSkeletonCapabilityEntry(entry);
            }
        }

        foreach (var mutation in _mutationService.ReadAll())
        {
            if (ShouldSkipMutationForCurrentGameDataVersion(mutation))
            {
                staleVanillaSkeletonsSkipped = true;
                continue;
            }

            ApplyMutation(mutation);
        }

        var prunedPersistedEntries = PruneCaches();
        if (staleVanillaSkeletonsSkipped)
        {
            _logger.LogInformation(
                "Ignored stale vanilla skeleton animation cache entries for game data version '{GameDataVersion}'",
                string.IsNullOrWhiteSpace(_currentGameDataVersion) ? "<unknown>" : _currentGameDataVersion);
        }

        var checkpointRequired = staleVanillaSkeletonsSkipped || prunedPersistedEntries;
        _lastCheckpointUtc = checkpointRequired ? DateTime.MinValue : DateTime.UtcNow;
        _checkpointDirty = checkpointRequired;
        Interlocked.Exchange(ref _mutationCountSinceCheckpoint, checkpointRequired ? CheckpointMutationThreshold : 0);
    }

    private AnimationRuntimeCacheSnapshot? TryLoadSnapshot()
    {
        lock (_snapshotLock)
        {
            if (!File.Exists(_snapshotPath))
                return null;

            try
            {
                using var stream = OpenSnapshotReadStream(_snapshotPath);
                var snapshot = JsonSerializer.Deserialize<AnimationRuntimeCacheSnapshot>(
                    stream,
                    AnimationCacheUtility.ReadJsonSerializerOptions);
                if (snapshot != null && snapshot.Version == SnapshotVersion)
                    return AnimationCacheUtility.NormalizeSnapshot(snapshot);

                _logger.LogWarning("Unsupported animation runtime cache snapshot version in {Path}", _snapshotPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read animation runtime cache snapshot {Path}", _snapshotPath);
            }

            if (!File.Exists(_snapshotBakPath))
                return null;

            try
            {
                using var stream = OpenSnapshotReadStream(_snapshotBakPath);
                var backupSnapshot = JsonSerializer.Deserialize<AnimationRuntimeCacheSnapshot>(
                    stream,
                    AnimationCacheUtility.ReadJsonSerializerOptions);
                if (backupSnapshot != null && backupSnapshot.Version == SnapshotVersion)
                    return AnimationCacheUtility.NormalizeSnapshot(backupSnapshot);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read animation runtime cache snapshot backup {Path}", _snapshotBakPath);
            }

            return null;
        }
    }

    private void ApplyMutation(AnimationCacheMutationRecord mutation)
    {
        var normalizedKey = AnimationCacheUtility.NormalizeCacheKey(mutation.Key);
        if (string.IsNullOrWhiteSpace(normalizedKey))
            return;

        switch (mutation.Type)
        {
            case AnimationCacheMutationType.UpsertPapMetadata when mutation.PapMetadata != null:
                if (mutation.PapMetadata.Revision == CachedPapMetadataCacheEntry.CurrentRevision)
                    _papMetadata[normalizedKey] = NormalizePapMetadataEntry(mutation.PapMetadata);
                else
                    _papMetadata.TryRemove(normalizedKey, out _);
                break;
            case AnimationCacheMutationType.DeletePapMetadata:
                _papMetadata.TryRemove(normalizedKey, out _);
                break;
            case AnimationCacheMutationType.UpsertSkeletonCapability when mutation.SkeletonCapability != null:
                if (mutation.SkeletonCapability.Revision == CachedSkeletonCapabilityCacheEntry.CurrentRevision)
                    _skeletonCapabilities[normalizedKey] = NormalizeSkeletonCapabilityEntry(mutation.SkeletonCapability);
                else
                    _skeletonCapabilities.TryRemove(normalizedKey, out _);
                break;
            case AnimationCacheMutationType.DeleteSkeletonCapability:
                _skeletonCapabilities.TryRemove(normalizedKey, out _);
                break;
        }
    }

    private void CheckpointTimerCallback(object? state)
    {
        if (!_snapshotLock.TryEnter())
            return;

        try
        {
            TryCheckpoint(CancellationToken.None, force: false);
        }
        finally
        {
            _snapshotLock.Exit();
        }
    }

    private void MarkMutationPersisted()
    {
        _mutationVersion++;
        Interlocked.Increment(ref _mutationCountSinceCheckpoint);
        _checkpointDirty = true;
    }

    private void TouchPapMetadataOnRead(string normalizedHash, CachedPapMetadataCacheEntry entry)
    {
        lock (_mutationLock)
        {
            if (_papMetadata.TryGetValue(normalizedHash, out var current) && ReferenceEquals(current, entry))
                current.LastSeenUtc = DateTime.UtcNow;
        }
    }

    private void TouchSkeletonCapabilityOnRead(string normalizedIdentity, CachedSkeletonCapabilityCacheEntry entry)
    {
        lock (_mutationLock)
        {
            if (_skeletonCapabilities.TryGetValue(normalizedIdentity, out var current) && ReferenceEquals(current, entry))
                current.LastSeenUtc = DateTime.UtcNow;
        }
    }

    private void TryCheckpoint(CancellationToken cancellationToken, bool force)
    {
        lock (_snapshotLock)
        {
            if (_disposed || (!_checkpointDirty && !force))
                return;

            cancellationToken.ThrowIfCancellationRequested();
            if (!force)
            {
                var now = DateTime.UtcNow;
                var mutationCount = Interlocked.Read(ref _mutationCountSinceCheckpoint);
                var enoughMutations = mutationCount >= CheckpointMutationThreshold;
                var staleCheckpoint = (now - _lastCheckpointUtc) >= CheckpointStaleness;
                var canAttempt = (now - _lastCheckpointAttemptUtc) >= CheckpointAttemptInterval;
                if (!canAttempt || (!enoughMutations && !staleCheckpoint))
                    return;
            }

            _lastCheckpointAttemptUtc = DateTime.UtcNow;
            try
            {
                var (snapshot, snapshotMutationVersion) = CaptureCheckpoint();
                var directory = Path.GetDirectoryName(_snapshotPath);
                if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);

                var tempPath = _snapshotPath + ".tmp";
                using (var stream = new FileStream(
                           tempPath,
                           FileMode.Create,
                           FileAccess.Write,
                           FileShare.None,
                           64 * 1024,
                           FileOptions.SequentialScan))
                {
                    JsonSerializer.Serialize(
                        stream,
                        snapshot,
                        AnimationCacheUtility.SnapshotWriteJsonSerializerOptions);
                }

                if (File.Exists(_snapshotPath))
                    File.Copy(_snapshotPath, _snapshotBakPath, overwrite: true);

                File.Move(tempPath, _snapshotPath, overwrite: true);
                TryFinalizeCheckpoint(snapshotMutationVersion);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to checkpoint animation runtime cache");
            }
        }
    }

    private (AnimationRuntimeCacheSnapshot Snapshot, long MutationVersion) CaptureCheckpoint()
    {
        lock (_mutationLock)
        {
            PruneCaches();
            return (new AnimationRuntimeCacheSnapshot
            {
                Version = SnapshotVersion,
                GameDataVersion = _currentGameDataVersion,
                PapMetadata = _papMetadata.ToDictionary(
                    static kvp => kvp.Key,
                    static kvp => kvp.Value.Copy(),
                    StringComparer.OrdinalIgnoreCase),
                SkeletonCapabilities = _skeletonCapabilities.ToDictionary(
                    static kvp => kvp.Key,
                    static kvp => kvp.Value.Copy(),
                    StringComparer.OrdinalIgnoreCase),
            }, _mutationVersion);
        }
    }

    private void TryFinalizeCheckpoint(long snapshotMutationVersion)
    {
        lock (_mutationLock)
        {
            if (_mutationVersion != snapshotMutationVersion)
            {
                _checkpointDirty = true;
                return;
            }

            if (!_mutationService.Clear())
            {
                _checkpointDirty = true;
                return;
            }

            Interlocked.Exchange(ref _mutationCountSinceCheckpoint, 0);
            _checkpointDirty = false;
            _lastCheckpointUtc = DateTime.UtcNow;
        }
    }

    private bool PruneCaches()
    {
        var now = DateTime.UtcNow;
        var prunedPapMetadata = PruneDictionary(
            _papMetadata,
            now - PapEntryMaxAge,
            MaxPapEntries,
            static entry => entry.LastSeenUtc,
            _mutationService.AppendDeletePapMetadata);
        var prunedSkeletonCapabilities = PruneDictionary(
            _skeletonCapabilities,
            now - SkeletonEntryMaxAge,
            MaxSkeletonEntries,
            static entry => entry.LastSeenUtc,
            key => _mutationService.AppendDeleteSkeletonCapability(key, _currentGameDataVersion));

        PruneValidationResults();
        return prunedPapMetadata || prunedSkeletonCapabilities;
    }

    private void PruneValidationResults()
    {
        var cutoffUtc = DateTime.UtcNow - PapValidationEntryMaxAge;

        foreach (var (key, entry) in _papValidationResults)
        {
            if (entry.CreatedUtc < cutoffUtc)
                _papValidationResults.TryRemove(new KeyValuePair<string, PapValidationRuntimeCacheEntry>(key, entry));
        }

        if (_papValidationResults.Count <= MaxPapValidationEntries)
            return;

        var entriesToRemove = _papValidationResults
            .OrderBy(static pair => pair.Value.CreatedUtc)
            .Take(Math.Max(0, _papValidationResults.Count - MaxPapValidationEntries))
            .ToList();

        foreach (var entry in entriesToRemove)
            _papValidationResults.TryRemove(entry);
    }

    private static bool PruneDictionary<TEntry>(
        ConcurrentDictionary<string, TEntry> dictionary,
        DateTime cutoffUtc,
        int maxEntries,
        Func<TEntry, DateTime> getLastSeenUtc,
        Action<string> onRemoved)
        where TEntry : class
    {
        var removed = false;
        foreach (var (key, entry) in dictionary)
        {
            if (getLastSeenUtc(entry) < cutoffUtc
                && dictionary.TryRemove(new KeyValuePair<string, TEntry>(key, entry)))
            {
                onRemoved(key);
                removed = true;
            }
        }

        if (dictionary.Count <= maxEntries)
            return removed;

        var entriesToRemove = dictionary
            .OrderBy(kvp => getLastSeenUtc(kvp.Value))
            .Take(Math.Max(0, dictionary.Count - maxEntries))
            .ToList();

        foreach (var entry in entriesToRemove)
        {
            if (dictionary.TryRemove(entry))
            {
                onRemoved(entry.Key);
                removed = true;
            }
        }

        return removed;
    }

    private static CachedPapMetadataCacheEntry NormalizePapMetadataEntry(CachedPapMetadataCacheEntry entry)
    {
        if (entry.LastSeenUtc == default)
            entry.LastSeenUtc = DateTime.UtcNow;

        return entry;
    }

    private static CachedSkeletonCapabilityCacheEntry NormalizeSkeletonCapabilityEntry(CachedSkeletonCapabilityCacheEntry entry)
    {
        if (entry.LastSeenUtc == default)
            entry.LastSeenUtc = DateTime.UtcNow;

        return entry;
    }

    private static FileStream OpenSnapshotReadStream(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);

    private bool ShouldIgnorePersistedVanillaSkeletons(string normalizedCachedGameDataVersion)
        => !string.IsNullOrWhiteSpace(_currentGameDataVersion)
           && !string.Equals(_currentGameDataVersion, normalizedCachedGameDataVersion, StringComparison.OrdinalIgnoreCase);

    private bool ShouldSkipMutationForCurrentGameDataVersion(AnimationCacheMutationRecord mutation)
    {
        if (mutation.Type is not AnimationCacheMutationType.UpsertSkeletonCapability
            and not AnimationCacheMutationType.DeleteSkeletonCapability)
            return false;

        var normalizedKey = AnimationCacheUtility.NormalizeCacheKey(mutation.Key);
        if (!AnimationSkeletonUtility.IsVanillaSkeletonIdentity(normalizedKey))
            return false;

        return ShouldIgnorePersistedVanillaSkeletons(mutation.GameDataVersion);
    }

}
