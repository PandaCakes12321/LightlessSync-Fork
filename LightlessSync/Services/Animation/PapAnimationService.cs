using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Diagnostics;
using LightlessSync.LightlessConfiguration;
using LightlessSync.FileCache;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using System.Collections.Concurrent;

namespace LightlessSync.Services.Animation;

/// <summary> owns pap parsing, pap cache access, and skeleton queries for animation filtering </summary>
internal sealed class PapAnimationService : IHostedService, IDisposable
{
    private readonly ILogger<PapAnimationService> _logger;
    private readonly PapHavokRuntimeService _papHavokRuntimeService;
    private readonly AnimationRuntimeCacheManager _animationRuntimeCacheManager;
    private readonly LightlessConfigService _configService;
    private readonly TimeProvider _time;
    private readonly PapHavokBufferPool _buffers;
    private ITimer? _maintenanceTimer;
    private readonly ConcurrentDictionary<string, AnimationInflightOperation<PapMetadataLoadOutcome>> _papMetadataInflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedPapMetadataEntry> _papMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedPapParseArtifactEntry> _papParseArtifactCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _papParseArtifactCacheLock = new();
    private long _papParseArtifactCacheBytes;
    private bool _disposed;

    private static readonly TimeSpan PapMetadataCacheTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan PapParseArtifactCacheTtl = TimeSpan.FromMinutes(2);
    private const int MaxPapMetadataCacheEntries = 1337;
    private const int MaxPapParseArtifactCacheEntries = 64;
    private const long MaxPapParseArtifactCacheBytes = 32L * 1024L * 1024L;

    private readonly record struct CachedPapMetadataEntry(
        PapMetadata? Metadata,
        AnimationRejection? Rejection,
        FileGenerationSnapshot? Generation,
        DateTime LastAccessUtc);

    private readonly record struct CachedPapParseArtifactEntry(
        PapMetadata Metadata,
        PreparedPapHavok Payload,
        PapFileLayout Layout,
        DateTime LastAccessUtc);

    public PapAnimationService(
        ILogger<PapAnimationService> logger,
        PapHavokRuntimeService papHavokRuntimeService,
        AnimationRuntimeCacheManager animationRuntimeCacheManager,
        LightlessConfigService configService)
        : this(logger, papHavokRuntimeService, animationRuntimeCacheManager, configService,
            TimeProvider.System, PapHavokBufferPool.Shared)
    {
    }

    internal PapAnimationService(ILogger<PapAnimationService> logger, PapHavokRuntimeService papHavokRuntimeService,
        AnimationRuntimeCacheManager animationRuntimeCacheManager, LightlessConfigService configService,
        TimeProvider time, PapHavokBufferPool buffers)
    {
        _logger                       = logger;
        _papHavokRuntimeService       = papHavokRuntimeService;
        _animationRuntimeCacheManager = animationRuntimeCacheManager;
        _configService                = configService;
        _time                         = time;
        _buffers                      = buffers;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_papParseArtifactCacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _maintenanceTimer ??= _time.CreateTimer(static state => ((PapAnimationService)state!).TrimIdleBuffers(),
                this, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        _buffers.Clear();
        return Task.CompletedTask;
    }

    private void TrimIdleBuffers()
    {
        lock (_papParseArtifactCacheLock)
        {
            if (_disposed)
                return;
            TrimPapParseArtifactCacheNoLock(_time.GetUtcNow().UtcDateTime);
        }
        _buffers.TrimExpired();
    }

    public IReadOnlyList<SkeletonDefinition>? GetActiveSkeletonDefinitions(GameObjectHandler handler)
        => AnimationSkeletonUtility.GetActiveSkeletonDefinitions(handler, _logger, _configService.Current.VerboseDiagnosticLogging);

    public void DumpLocalSkeletonIndices(GameObjectHandler handler, string? filter = null)
        => AnimationSkeletonUtility.DumpLocalSkeletonIndices(handler, _logger, filter);

    public Task<string?> ResolveFaceTargetSkeletonGamePathAsync(string? glamourerState, string familyCode,
        CancellationToken cancellationToken)
        => _papHavokRuntimeService.ResolveFaceTargetSkeletonGamePathAsync(glamourerState, familyCode, cancellationToken);

    public Task<PapHavokParseResult> ParseHavokBytesAsync(
        byte[] havokData,
        string hash,
        CancellationToken cancellationToken)
        => _papHavokRuntimeService.ParseHavokBytesAsync(havokData, hash, cancellationToken);

    public Task<PapHavokRebuildResult> TryRebuildPapHavokForIncomingSkeletonAsync(
        PreparedPapHavok payload,
        PapMetadata papMetadata,
        PapTargetFitResult targetFit,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        string hash,
        bool allowInterleavedTrackStrip,
        CancellationToken cancellationToken)
    {
        if (targetFit.Fits)
            return payload.CompleteRebuildAsync(new(true, false, null, targetFit.Reason), cancellationToken);

        return _papHavokRuntimeService.TryRebuildPapHavokForIncomingSkeletonAsync(
            payload,
            papMetadata,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            hash,
            allowInterleavedTrackStrip,
            cancellationToken);
    }

    public Task<PapValidationResult> ValidatePapAgainstTargetSkeletonsAsync(
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        AnimationValidationMode mode,
        CancellationToken cancellationToken)
        => _papHavokRuntimeService.ValidatePapAgainstTargetSkeletonsAsync(
            papMetadata,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            mode,
            cancellationToken);

    public Task<IReadOnlyList<PapValidationResult>> ValidatePapsAgainstTargetSkeletonsAsync(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        AnimationValidationMode mode,
        CancellationToken cancellationToken)
        => _papHavokRuntimeService.ValidatePapsAgainstTargetSkeletonsAsync(
            papMetadataEntries,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            mode,
            cancellationToken);

    public Task<ushort[]?> GetIncomingSkeletonReportBoneIndicesAsync(
        AnimationSkeletonSourceFile source,
        CancellationToken cancellationToken)
        => _papHavokRuntimeService.GetIncomingSkeletonReportBoneIndicesAsync(source, cancellationToken);

    public Task<IReadOnlyList<PapTargetFitResult>> CheckPapsFitTargetSkeletonsAsync(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        CancellationToken cancellationToken)
        => _papHavokRuntimeService.CheckPapsFitTargetSkeletonsAsync(
            papMetadataEntries,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            targetSkeletonSignature,
            cancellationToken);

    public static bool IsPapCompatibleWithTargetSkeletons(
        PapMetadata metadata,
        TargetSkeletonDefinitionSet targetSkeletons,
        AnimationValidationMode mode,
        out string reason)
        => PapValidationUtility.IsPapCompatibleWithTargetSkeletons(
            metadata,
            targetSkeletons,
            mode,
            out reason);

    public static bool TryReadHavokBytesFromPap(string papPath, out byte[]? havokBytes, out string failureReason)
        => PapFileUtility.TryReadHavokBytesFromPap(papPath, out havokBytes, out failureReason);

    public static bool TryReadHavokBytesFromPap(string papPath, out byte[]? havokBytes, out PapFileLayout? papFileLayout, out string failureReason)
        => PapFileUtility.TryReadHavokBytesFromPap(papPath, out havokBytes, out papFileLayout, out failureReason);

    public static bool TryReadPapLayout(string papPath, out PapFileLayout papLayout, out string failureReason)
        => PapFileUtility.TryReadPapLayout(papPath, out papLayout, out failureReason);

    public static bool TryRewritePapWithHavokPayload(
        PapFileLayout sourcePapLayout,
        byte[] havokBytes,
        string outputPapPath,
        out string failureReason)
        => PapFileUtility.TryRewritePapWithHavokPayload(sourcePapLayout, havokBytes, outputPapPath, out failureReason);

    public Task<PapMetadataLoadOutcome> GetOrParsePapMetadataAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken)
        => GetOrParsePapMetadataCoreAsync(hash, papPath, cancellationToken, includeParseArtifacts: false);

    public async Task<PapMetadataLoadOutcome> GetOrParsePapMetadataForRebuildAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken)
    {
        PapMetadataLoadOutcome outcome = await GetOrParsePapMetadataCoreAsync(hash, papPath, cancellationToken,
            includeParseArtifacts: true).ConfigureAwait(false);
        PapMetadataLoadResult? result = outcome.Result;
        if (result?.Layout is not { } layout || string.Equals(layout.SourcePath, papPath, StringComparison.Ordinal))
            return outcome;

        return outcome with { Result = result with { Layout = string.IsNullOrWhiteSpace(papPath) ? null : layout with { SourcePath = papPath } } };
    }

    private async Task<PapMetadataLoadOutcome> GetOrParsePapMetadataCoreAsync(
        string hash,
        string? papPath,
        CancellationToken cancellationToken,
        bool includeParseArtifacts)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(hash))
            return new(null, Error: "PAP content hash is missing");

        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
            return new(null, Error: "PAP content hash is missing");

        if (TryGetCachedPapMetadataLoadResult(normalizedHash, papPath, includeParseArtifacts, out var cachedResult))
            return cachedResult;

        if (TryGetPersistedPapMetadata(normalizedHash, out var storedMetadata))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.persisted_hit");
            StorePapMetadataInMemory(normalizedHash, storedMetadata);
            return new(new(storedMetadata, null, null));
        }

        Func<PapMetadataLoadOutcome, PapMetadataLoadOutcome> retainResult = includeParseArtifacts
            ? RetainLoadOutcome : MetadataOnlyLoadOutcome;
        var inflightResult = await AnimationInflightUtility.TryJoinAsync(_papMetadataInflight, normalizedHash,
            cancellationToken, retainResult).ConfigureAwait(false);
        if (inflightResult.Joined)
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.inflight_join");
            return inflightResult.Result;
        }

        if (TryGetCachedPapMetadataLoadResult(normalizedHash, papPath, includeParseArtifacts, out cachedResult))
            return cachedResult;

        if (TryGetPersistedPapMetadata(normalizedHash, out storedMetadata))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.persisted_hit");
            StorePapMetadataInMemory(normalizedHash, storedMetadata);
            return new(new(storedMetadata, null, null));
        }

        if (string.IsNullOrWhiteSpace(papPath) || !File.Exists(papPath))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.missing_file");
            return new(null, Error: "PAP file missing on disk");
        }

        OperationTimingProfile.CountCurrent("penumbra.pap_metadata.fresh_parse");
        var parsedMetadata = await AnimationInflightUtility.GetOrStartAsync(_papMetadataInflight, normalizedHash,
            operationToken => ParsePapMetadataWithHavokAsync(normalizedHash, papPath, operationToken),
            cancellationToken, retainResult, static outcome => outcome.Result?.Payload?.Dispose()).ConfigureAwait(false);
        return parsedMetadata;
    }

    private static PapMetadataLoadOutcome RetainLoadOutcome(PapMetadataLoadOutcome outcome)
        => outcome.Result is not { Payload: { } payload } result
            ? outcome : outcome with { Result = result with { Payload = payload.Retain() } };

    private static PapMetadataLoadOutcome MetadataOnlyLoadOutcome(PapMetadataLoadOutcome outcome)
        => ToLoadOutcome(outcome, includeParseArtifacts: false);

    private static PapMetadataLoadOutcome ToLoadOutcome(PapMetadataLoadOutcome outcome, bool includeParseArtifacts)
        => includeParseArtifacts || outcome.Result is not { } result
            ? outcome
            : outcome with { Result = result with { Payload = null, Layout = null } };

    private async Task<PapMetadataLoadOutcome> ParsePapMetadataWithHavokAsync(
        string normalizedHash,
        string papPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetCachedPapMetadataLoadResult(normalizedHash, papPath, true, out var cachedResult))
            return cachedResult;

        (bool Success, PapHavokBuffer? Buffer, PapFileLayout? Layout, string Reason, FileGenerationSnapshot? Generation) readSuccess;
        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_file_read"))
        {
            readSuccess = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileGenerationSnapshot? generation = FileGenerationIdentityReader.TryRead(papPath, out var snapshot) ? snapshot : null;
                var success = PapFileUtility.TryReadHavokBufferFromPap(papPath, out var buffer, out var layout, out var failureReason);
                return (Success: success, Buffer: buffer, Layout: layout, Reason: failureReason, Generation: generation);
            }, cancellationToken).ConfigureAwait(false);
        }

        using PapHavokBuffer? readBuffer = readSuccess.Buffer;
        if (!readSuccess.Success || readBuffer is null || readBuffer.Memory.Length <= 8 || readSuccess.Layout is null)
        {
            var reason = string.IsNullOrWhiteSpace(readSuccess.Reason) ? "unknown parse failure" : readSuccess.Reason;
            _logger.LogWarning("Could not parse PAP hash={hash}, path={path}: {reason}", normalizedHash, papPath, reason);
            return new(null, Error: reason);
        }

        cancellationToken.ThrowIfCancellationRequested();

        PapHavokParseResult parseResult;
        PreparedPapHavok? prepared;
        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_hkx_prepare"))
        {
            AnimationRejection? rejection;
            (prepared, rejection) = await PreparedPapHavok.CreateOwnedAsync(
                readBuffer, cancellationToken, readSuccess.Layout.MaxHavokBindingIndex).ConfigureAwait(false);
            if (rejection != null)
            {
                if (readSuccess.Generation is { } generation
                    && FileGenerationIdentityReader.TryRead(papPath, out var current) && generation == current)
                {
                    _papMetadataCache[normalizedHash] = new(null, rejection, generation, DateTime.UtcNow);
                    TrimPapMetadataCache();
                }

                _logger.LogWarning("Could not build PAP metadata hash={hash}, path={path}: {reason}", normalizedHash, papPath, rejection.Reason);
                return new(null, rejection);
            }
        }
        using PreparedPapHavok? payload = prepared;
        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_hkx_parse"))
            parseResult = await _papHavokRuntimeService.ParsePreparedHavokAsync(payload!, normalizedHash,
                cancellationToken).ConfigureAwait(false);
        if (!parseResult.Success || parseResult.Metadata is null)
        {
            var reason = string.IsNullOrWhiteSpace(parseResult.Reason) ? "unknown havok parse failure" : parseResult.Reason;
            _logger.LogWarning("Could not build PAP metadata hash={hash}, path={path}: {reason}", normalizedHash, papPath, reason);
            return new(null, Error: reason);
        }

        PapMetadata storedMetadata;
        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_metadata_store"))
        {
            storedMetadata = StoreOwnedPapMetadata(normalizedHash,
                parseResult.Metadata with { SkeletonId = readSuccess.Layout.SkeletonId }, saveToDisk: true);
            StorePapParseArtifact(normalizedHash, storedMetadata, payload!, readSuccess.Layout);
        }
        return new(new(storedMetadata, payload!.Retain(), readSuccess.Layout));
    }

    private bool TryGetCachedPapMetadataLoadResult(
        string normalizedHash,
        string? papPath,
        bool includeParseArtifacts,
        out PapMetadataLoadOutcome result)
    {
        if (includeParseArtifacts && TryGetCachedPapParseArtifact(normalizedHash, out var artifact))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.artifact_hit");
            result = new(artifact);
            return true;
        }

        if (TryGetCachedPapMetadata(normalizedHash, papPath, out result))
        {
            OperationTimingProfile.CountCurrent("penumbra.pap_metadata.memory_hit");
            return true;
        }

        result = null!;
        return false;
    }

    private bool TryGetCachedPapMetadata(string normalizedHash, string? papPath, out PapMetadataLoadOutcome result)
    {
        result = null!;

        if (!_papMetadataCache.TryGetValue(normalizedHash, out var cached))
            return false;

        var now = DateTime.UtcNow;
        if ((now - cached.LastAccessUtc) > PapMetadataCacheTtl
            || cached.Metadata == null && (string.IsNullOrWhiteSpace(papPath)
                || !FileGenerationIdentityReader.TryRead(papPath, out var generation) || cached.Generation != generation))
        {
            _papMetadataCache.TryRemove(new KeyValuePair<string, CachedPapMetadataEntry>(normalizedHash, cached));
            return false;
        }

        var refreshed = cached with { LastAccessUtc = now };
        _papMetadataCache.TryUpdate(normalizedHash, refreshed, cached);
        result = cached.Metadata is { } metadata ? new(new(metadata, null, null)) : new(null, cached.Rejection);
        return true;
    }

    private bool TryGetPersistedPapMetadata(string normalizedHash, out PapMetadata metadata)
    {
        metadata = null!;
        return _animationRuntimeCacheManager.TryGetPapMetadata(normalizedHash, out metadata);
    }

    internal bool TryGetCachedPapParseArtifact(string normalizedHash, out PapMetadataLoadResult result)
    {
        result = null!;
        var now = _time.GetUtcNow().UtcDateTime;

        lock (_papParseArtifactCacheLock)
        {
            if (!_papParseArtifactCache.TryGetValue(normalizedHash, out var cached))
                return false;

            if ((now - cached.LastAccessUtc) > PapParseArtifactCacheTtl)
            {
                RemovePapParseArtifactNoLock(normalizedHash);
                return false;
            }

            var refreshed = cached with { LastAccessUtc = now };
            _papParseArtifactCache[normalizedHash] = refreshed;
            result = new PapMetadataLoadResult(refreshed.Metadata, refreshed.Payload.Retain(), refreshed.Layout);
            return true;
        }
    }

    private PapMetadata StoreOwnedPapMetadata(string normalizedHash, PapMetadata papMetadata, bool saveToDisk)
    {
        StorePapMetadataInMemory(normalizedHash, papMetadata);
        _animationRuntimeCacheManager.UpsertPapMetadata(normalizedHash, CachedPapMetadataCacheEntry.FromMetadata(papMetadata), persistMutation: saveToDisk);
        return papMetadata;
    }

    private void StorePapMetadataInMemory(string normalizedHash, PapMetadata papMetadata)
    {
        _papMetadataCache[normalizedHash] = new CachedPapMetadataEntry(papMetadata, null, null, DateTime.UtcNow);
        TrimPapMetadataCache();
    }

    internal void StorePapParseArtifact(
        string normalizedHash,
        PapMetadata papMetadata,
        PreparedPapHavok payload,
        PapFileLayout layout)
    {
        if (payload.Capacity > MaxPapParseArtifactCacheBytes)
            return;

        var now = _time.GetUtcNow().UtcDateTime;
        lock (_papParseArtifactCacheLock)
        {
            if (_disposed)
                return;
            RemovePapParseArtifactNoLock(normalizedHash);
            _papParseArtifactCache[normalizedHash] = new(papMetadata, payload.Retain(), layout, now);
            _papParseArtifactCacheBytes += payload.Capacity;
            TrimPapParseArtifactCacheNoLock(now);
        }
    }

    private void TrimPapMetadataCache()
    {
        var excess = _papMetadataCache.Count - MaxPapMetadataCacheEntries;
        if (excess <= 0)
            return;

        if (excess == 1)
        {
            KeyValuePair<string, CachedPapMetadataEntry> oldest = default;
            foreach (var entry in _papMetadataCache)
            {
                if (oldest.Key == null || entry.Value.LastAccessUtc < oldest.Value.LastAccessUtc)
                    oldest = entry;
            }

            if (oldest.Key != null)
                _papMetadataCache.TryRemove(oldest);
            return;
        }

        TrimPapMetadataEntries(excess);
    }

    private void TrimPapMetadataEntries(int excess)
    {
        PriorityQueue<KeyValuePair<string, CachedPapMetadataEntry>, (DateTime Access, int Order)> oldestEntries = new(
            excess, Comparer<(DateTime Access, int Order)>.Create(static (left, right) => right.CompareTo(left)));
        var order = 0;
        foreach (var entry in _papMetadataCache)
        {
            var priority = (entry.Value.LastAccessUtc, order++);
            if (oldestEntries.Count < excess)
                oldestEntries.Enqueue(entry, priority);
            else if (oldestEntries.TryPeek(out _, out var newest) && priority.CompareTo(newest) < 0)
                oldestEntries.DequeueEnqueue(entry, priority);
        }

        foreach (var entry in oldestEntries.UnorderedItems)
            _papMetadataCache.TryRemove(entry.Element);
    }

    private void TrimPapParseArtifactCacheNoLock(DateTime now)
    {
        while (TryGetPapParseArtifactToRemoveNoLock(now, out var key))
            RemovePapParseArtifactNoLock(key);
    }

    private bool TryGetPapParseArtifactToRemoveNoLock(DateTime now, out string keyToRemove)
    {
        keyToRemove = string.Empty;
        var trimForSize = _papParseArtifactCache.Count > MaxPapParseArtifactCacheEntries
            || _papParseArtifactCacheBytes > MaxPapParseArtifactCacheBytes;
        var oldestAccessUtc = DateTime.MaxValue;

        foreach (var (key, entry) in _papParseArtifactCache)
        {
            if ((now - entry.LastAccessUtc) > PapParseArtifactCacheTtl)
            {
                keyToRemove = key;
                return true;
            }

            if (trimForSize && entry.LastAccessUtc < oldestAccessUtc)
            {
                keyToRemove = key;
                oldestAccessUtc = entry.LastAccessUtc;
            }
        }

        return trimForSize && keyToRemove.Length > 0;
    }

    private void RemovePapParseArtifactNoLock(string normalizedHash)
    {
        if (_papParseArtifactCache.Remove(normalizedHash, out var entry))
        {
            _papParseArtifactCacheBytes = Math.Max(0, _papParseArtifactCacheBytes - entry.Payload.Capacity);
            entry.Payload.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_papParseArtifactCacheLock)
        {
            _disposed = true;
            _maintenanceTimer?.Dispose();
            _maintenanceTimer = null;
            foreach (var entry in _papParseArtifactCache.Values)
                entry.Payload.Dispose();
            _papParseArtifactCache.Clear();
            _papParseArtifactCacheBytes = 0;
        }
    }
}
