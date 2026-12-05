using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.ModelDecimation;

public sealed class ModelDecimationService
{
    private const double MinTargetRatio = 0.01;
    private const double MaxTargetRatio = 0.99;

    private readonly ILogger<ModelDecimationService>   _logger;
    private readonly LightlessConfigService            _configService;
    private readonly FileCacheManager                  _fileCacheManager;
    private readonly PlayerPerformanceConfigService    _performanceConfigService;
    private readonly XivDataAnalyzer                   _xivDataAnalyzer;
    private readonly LightlessMediator                 _mediator;
    private readonly MdlDecimationPipeline             _pipeline;
    private readonly ModelProcessingQueue              _processingQueue;
    private readonly AssetReadinessService             _assetReadinessService;
    private readonly MdlCachedOutputValidator          _cachedOutputValidator;
    private readonly Func<string, bool>                _isUsableCachedOutput;

    private readonly TaskRegistry<string> _decimationDeduplicator = new();
    private readonly ProcessedAssetPathTracker _decimatedPaths;
    private readonly ConcurrentDictionary<string, byte> _failedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _outputVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _suppressedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MdlDecimationSupport> _decimationSupportByHash = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _unsafeOutputCleanupHashes = new(StringComparer.OrdinalIgnoreCase);

    public ModelDecimationService(
        ILogger<ModelDecimationService> logger,
        LightlessConfigService configService,
        FileCacheManager fileCacheManager,
        PlayerPerformanceConfigService performanceConfigService,
        XivDataAnalyzer xivDataAnalyzer,
        LightlessMediator mediator,
        MdlDecimationPipeline pipeline,
        ModelProcessingQueue processingQueue,
        AssetReadinessService assetReadinessService)
    {
        _logger                            = logger;
        _configService                     = configService;
        _decimatedPaths                    = new(path => ModelDecimationCache.IsCachedOutput(path, configService.Current.CacheFolder));
        _fileCacheManager                  = fileCacheManager;
        _performanceConfigService          = performanceConfigService;
        _xivDataAnalyzer                   = xivDataAnalyzer;
        _mediator                          = mediator;
        _pipeline                          = pipeline;
        _processingQueue                   = processingQueue;
        _assetReadinessService             = assetReadinessService;
        _cachedOutputValidator             = new MdlCachedOutputValidator(logger);
        _isUsableCachedOutput              = _cachedOutputValidator.IsUsable;
    }

    public bool TryScheduleDecimation(
        string hash,
        string filePath,
        string? gamePath = null,
        CancellationToken cancellationToken = default,
        AssetProcessingPriority priority = AssetProcessingPriority.Background)
        => ScheduleDecimationInternal(
            hash,
            filePath,
            gamePath,
            preserveOriginal: _performanceConfigService.Current.KeepOriginalModelFiles,
            priority,
            cancellationToken);

    public bool TryScheduleDecimationPreserveOriginal(
        string hash,
        string filePath,
        string? gamePath = null,
        CancellationToken cancellationToken = default,
        AssetProcessingPriority priority = AssetProcessingPriority.Background)
        => ScheduleDecimationInternal(hash, filePath, gamePath, preserveOriginal: true, priority, cancellationToken);

    private bool ScheduleDecimationInternal(
        string hash,
        string filePath,
        string? gamePath,
        bool preserveOriginal,
        AssetProcessingPriority priority,
        CancellationToken cancellationToken)
    {
        if (!ManagedAssetPathUtils.IsCacheManagedAssetPath(filePath, _configService.Current.CacheFolder, "mdl"))
        {
            _logger.LogDebug("Skipping model decimation for {Hash}, source path is outside cache folder: {Path}", hash, filePath);
            return false;
        }

        if (_suppressedHashes.ContainsKey(hash) || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (_decimationDeduplicator.TryGetExisting(hash, out _))
        {
            return true;
        }

        if (_decimatedPaths.TryGetLiveTrackedPath(hash, out _, _isUsableCachedOutput) || _failedHashes.ContainsKey(hash))
        {
            return false;
        }

        if (!ShouldScheduleDecimationCore(hash, filePath, gamePath))
        {
            return false;
        }

        _logger.LogDebug("Queued model decimation for {Hash}", hash);

        _decimationDeduplicator.GetOrStart(hash, () => StartScheduledDecimationAsync(
            hash,
            "Model decimation",
            ct => DecimateInternalAsync(hash, filePath, preserveOriginal: preserveOriginal, cancellationToken: ct),
            cancellationToken,
            $"Decimate {hash}",
            priority));
        return true;
    }

    public void ScheduleBatchDecimation(
        string hash,
        string filePath,
        ModelDecimationSettings settings,
        bool allowPenumbraMutation = false,
        CancellationToken cancellationToken = default)
    {
        if (!ShouldScheduleBatchDecimation(hash, filePath, settings, allowPenumbraMutation))
        {
            return;
        }

        if (_decimationDeduplicator.TryGetExisting(hash, out _))
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _failedHashes.TryRemove(hash, out _);
        _decimatedPaths.Remove(hash);

        _logger.LogInformation("Queued batch model decimation for {Hash}", hash);

        _decimationDeduplicator.GetOrStart(hash, () => StartScheduledDecimationAsync(
            hash,
            "Batch model decimation",
            ct => DecimateInternalAsync(
                hash,
                filePath,
                settings,
                allowExisting: false,
                preserveOriginal: false,
                destinationOverride: filePath,
                registerDecimatedPath: false,
                allowPenumbraMutation: allowPenumbraMutation,
                cancellationToken: ct),
            cancellationToken,
            $"BatchDecimate {hash}",
            AssetProcessingPriority.Background));
    }

    private async Task StartScheduledDecimationAsync(
        string hash,
        string operation,
        Func<CancellationToken, Task> work,
        CancellationToken token,
        string queueLabel,
        AssetProcessingPriority priority)
    {
        token.ThrowIfCancellationRequested();
        var readinessResult = await _assetReadinessService.WaitForReadyAsync(hash, "mdl", token).ConfigureAwait(false);
        if (!readinessResult)
        {
            _logger.LogDebug("{Operation} readiness completed with failed ownership for {Hash}; continuing with current file state.", operation, hash);
        }

        await _processingQueue.Enqueue(
            queuedToken => ExecuteScheduledDecimationAsync(hash, operation, work, queuedToken),
            token,
            queueLabel,
            priority).ConfigureAwait(false);
    }

    private async Task ExecuteScheduledDecimationAsync(
        string hash,
        string operation,
        Func<CancellationToken, Task> work,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            await using var mutationLease = await _assetReadinessService
                .AcquireMutationLeaseAsync(hash, "mdl", token)
                .ConfigureAwait(false);
            await work(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _failedHashes[hash] = 1;
            _logger.LogWarning(ex, "{Operation} failed for {Hash}", operation, hash);
        }
    }

    private bool ShouldScheduleDecimationCore(string hash, string filePath, string? gamePath)
    {
        var threshold = Math.Max(0, _performanceConfigService.Current.ModelDecimationTriangleThreshold);
        return IsDecimationEnabled()
            && !ModelDecimationCache.IsCachedOutput(filePath, _configService.Current.CacheFolder)
            && IsDecimationAllowed(gamePath)
            && GetDecimationSupport(hash, filePath) == MdlDecimationSupport.Supported
            && !ShouldSkipByTriangleCache(hash, threshold);
    }

    public void SetDecimationSuppressed(IEnumerable<string> hashes, bool suppressed)
    {
        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                continue;
            }

            if (suppressed)
            {
                _suppressedHashes[hash] = 1;
            }
            else
            {
                _suppressedHashes.TryRemove(hash, out _);
            }
        }
    }

    public string GetPreferredPath(string hash, string originalPath)
        => GetPreferredPathCore(hash, originalPath, null);

    private string GetPreferredPathCore(string hash, string originalPath, string? gamePath)
    {
        if (ModelDecimationCache.IsCachedOutput(originalPath, _configService.Current.CacheFolder) && !_cachedOutputValidator.IsUsable(originalPath))
        {
            _decimatedPaths.Remove(hash);
            return string.Empty;
        }

        // force original path when pair requested original assets
        if (_suppressedHashes.ContainsKey(hash))
        {
            return originalPath;
        }

        if (!IsDecimationEnabled() || !IsDecimationAllowed(gamePath))
        {
            return originalPath;
        }

        var support = GetDecimationSupport(hash, originalPath);
        if (support != MdlDecimationSupport.Supported)
        {
            if (support == MdlDecimationSupport.Unsupported)
            {
                ClearUnsafeDecimatedModel(hash);
            }
            return originalPath;
        }

        if (_decimatedPaths.TryGetLiveTrackedPath(hash, out string tracked, _isUsableCachedOutput))
            return tracked;

        string? discovered = GetExistingDecimatedPath(hash);
        if (discovered is null)
            return originalPath;

        _decimatedPaths.Track(hash, discovered);
        return discovered;
    }

    public string GetPreferredPath(string hash, string originalPath, string? gamePath)
        => GetPreferredPathCore(hash, originalPath, gamePath);

    internal long GetOutputVersion(string hash)
        => _outputVersions.TryGetValue(hash, out var version) ? version : 0;

    public bool IsDecimationAllowedForPath(string? gamePath)
        => IsDecimationAllowed(gamePath);

    public bool TryClearDecimatedModel(string hash, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        _failedHashes.TryRemove(hash, out _);
        string candidate = ModelDecimationCache.GetPath(_configService.Current.CacheFolder, hash);
        return _decimatedPaths.TryClear(hash, deleteFile, path =>
        {
            _fileCacheManager.TryDeleteCacheFile(path);
            _cachedOutputValidator.Forget(path);
        }, () => File.Exists(candidate) ? candidate : null);
    }

    public Task WaitForPendingJobsAsync(IEnumerable<string>? hashes, CancellationToken token)
    {
        if (hashes is null)
        {
            return Task.CompletedTask;
        }

        var pending = new List<Task>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hash in hashes)
        {
            if (string.IsNullOrEmpty(hash) || !seen.Add(hash))
            {
                continue;
            }

            if (_decimationDeduplicator.TryGetExisting(hash, out var job))
            {
                pending.Add(job);
            }
        }

        if (pending.Count == 0)
        {
            return Task.CompletedTask;
        }

        return Task.WhenAll(pending).WaitAsync(token);
    }

    public bool HasFailed(string hash)
        => !string.IsNullOrWhiteSpace(hash) && _failedHashes.ContainsKey(hash);

    private MdlDecimationSupport GetDecimationSupport(string hash, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return MdlCompatibilityInspector.Inspect(sourcePath, _logger);
        }

        if (_decimationSupportByHash.TryGetValue(hash, out var cached))
        {
            return cached;
        }

        var support = MdlCompatibilityInspector.Inspect(sourcePath, _logger);
        if (support != MdlDecimationSupport.Unknown)
        {
            _decimationSupportByHash[hash] = support;
        }

        if (support == MdlDecimationSupport.Unsupported)
        {
            _logger.LogDebug("Skipping model decimation for {Hash}; source model uses neck morph data not preserved by the current writer.", hash);
        }

        return support;
    }

    private void ClearUnsafeDecimatedModel(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || !_unsafeOutputCleanupHashes.TryAdd(hash, 1))
        {
            return;
        }

        TryClearDecimatedModel(hash);
    }

    private async Task DecimateInternalAsync(
        string hash,
        string sourcePath,
        bool preserveOriginal,
        bool allowPenumbraMutation = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryGetDecimationSettings(out var settings))
        {
            _logger.LogDebug("Model decimation disabled or invalid settings for {Hash}", hash);
            return;
        }

        await DecimateInternalAsync(
                hash,
                sourcePath,
                settings,
                allowExisting: true,
                preserveOriginal: preserveOriginal,
                allowPenumbraMutation: allowPenumbraMutation,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task DecimateInternalAsync(
        string hash,
        string sourcePath,
        ModelDecimationSettings settings,
        bool allowExisting,
        bool preserveOriginal,
        string? destinationOverride = null,
        bool registerDecimatedPath = true,
        bool allowPenumbraMutation = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var mutableSourcePath = await ManagedAssetPathUtils.ResolveMutableManagedPathAsync(
                _fileCacheManager,
                hash,
                sourcePath,
                "mdl",
                cancellationToken,
                allowPenumbraMutation: allowPenumbraMutation,
                attempts: 1)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(mutableSourcePath))
        {
            if (!File.Exists(sourcePath))
            {
                _failedHashes[hash] = 1;
                _logger.LogWarning("Cannot decimate model {Hash}; source path missing: {Path}", hash, sourcePath);
                return;
            }

            _logger.LogDebug("Skipping model decimation for {Hash}; no mutable cache path resolved from: {Path}", hash, sourcePath);
            return;
        }

        sourcePath = mutableSourcePath;

        if (!File.Exists(sourcePath))
        {
            _failedHashes[hash] = 1;
            _logger.LogWarning("Cannot decimate model {Hash}; source path missing: {Path}", hash, sourcePath);
            return;
        }

        if (!TryNormalizeSettings(settings, out var normalized))
        {
            _logger.LogDebug("Model decimation skipped for {Hash}; invalid settings.", hash);
            return;
        }

        _logger.LogDebug(
            "Starting model decimation for {Hash} (threshold {Threshold}, ratio {Ratio:0.##}, avoid body intersection {AvoidBodyIntersection})",
            hash,
            normalized.TriangleThreshold,
            normalized.TargetRatio,
            normalized.AvoidBodyIntersection);

        var destination = destinationOverride ?? ModelDecimationCache.GetPath(_configService.Current.CacheFolder, hash);
        var inPlace = string.Equals(destination, sourcePath, StringComparison.OrdinalIgnoreCase);
        if (!inPlace && File.Exists(destination))
        {
            if (allowExisting && _cachedOutputValidator.IsUsable(destination))
            {
                if (registerDecimatedPath)
                {
                    await _xivDataAnalyzer.GetOriginalTrianglesAsync(hash).WaitAsync(cancellationToken).ConfigureAwait(false);
                    RegisterDecimatedModel(hash, sourcePath, destination, preserveOriginal);
                }
                return;
            }

        }

        cancellationToken.ThrowIfCancellationRequested();

        FileCacheEntity? sourceEntry = _fileCacheManager.GetFileCacheByHash(hash);
        bool sourceIsOriginal = sourceEntry != null && XivDataAnalyzer.IsOriginalFile(sourceEntry)
            && string.Equals(sourceEntry.ResolvedFilepath, sourcePath, StringComparison.OrdinalIgnoreCase);
        var result = await _pipeline.DecimateAsync(
                sourcePath,
                destination,
                normalized,
                cancellationToken).ConfigureAwait(false);
        if (!result.Written)
        {
            _failedHashes[hash] = 1;
            _logger.LogDebug("Model decimation skipped for {Hash}: {Reason}", hash, result.Reason);
            return;
        }

        if (sourceIsOriginal)
        {
            _xivDataAnalyzer.StoreOriginalTriangles(hash, result.OriginalTriangles);
        }
        if (registerDecimatedPath)
        {
            RegisterDecimatedModel(hash, sourcePath, destination, preserveOriginal);
        }
        _logger.LogDebug("Decimated model {Hash} -> {Path}", hash, destination);
        _mediator.Publish(new ModelDecimationCompletedMessage(hash, sourcePath));
    }

    private void RegisterDecimatedModel(string hash, string sourcePath, string destination, bool preserveOriginal)
    {
        _decimatedPaths.Track(hash, destination);
        _outputVersions.AddOrUpdate(hash, 1, static (_, version) => version + 1);
        if (_fileCacheManager.RegisterOptimizedFile(hash, sourcePath, destination,
                preserveOriginal || _performanceConfigService.Current.KeepOriginalModelFiles))
            _cachedOutputValidator.Forget(sourcePath);
    }

    private bool IsDecimationEnabled()
        => _performanceConfigService.Current.EnableModelDecimation;

    private bool ShouldSkipByTriangleCache(string hash, int triangleThreshold)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return false;
        }

        if (!_xivDataAnalyzer.TryGetOriginalTriangles(hash, out var data) || data is null)
        {
            return false;
        }

        return triangleThreshold > 0 && data.Total < triangleThreshold;
    }

    private bool IsDecimationAllowed(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            return true;
        }

        var normalized = ModelDecimationFilters.NormalizePath(gamePath);
        if (ModelDecimationFilters.IsHairPath(normalized))
        {
            return false;
        }

        if (ModelDecimationFilters.IsClothingPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowClothing;
        }

        if (ModelDecimationFilters.IsAccessoryPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowAccessories;
        }

        if (ModelDecimationFilters.IsBodyPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowBody;
        }

        if (ModelDecimationFilters.IsFaceHeadPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowFaceHead;
        }

        if (ModelDecimationFilters.IsTailOrEarPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowTail;
        }

        return true;
    }

    private bool TryGetDecimationSettings(out ModelDecimationSettings settings)
    {
        var config = _performanceConfigService.Current;
        if (!config.EnableModelDecimation)
        {
            settings = default;
            return false;
        }

        settings = new ModelDecimationSettings(
            Math.Max(0, config.ModelDecimationTriangleThreshold),
            config.ModelDecimationTargetRatio,
            config.ModelDecimationAvoidBodyIntersection);

        return TryNormalizeSettings(settings, out settings);
    }

    private static bool TryNormalizeSettings(ModelDecimationSettings settings, out ModelDecimationSettings normalized)
    {
        var ratio = settings.TargetRatio;
        if (!double.IsFinite(ratio))
        {
            normalized = default;
            return false;
        }

        ratio = Math.Clamp(ratio, MinTargetRatio, MaxTargetRatio);
        normalized = new ModelDecimationSettings(
            Math.Max(0, settings.TriangleThreshold),
            ratio,
            settings.AvoidBodyIntersection);
        return true;
    }

    private bool ShouldScheduleBatchDecimation(string hash, string filePath, ModelDecimationSettings settings, bool allowPenumbraMutation)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !filePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!_fileCacheManager.CanMutateManagedFilePath(filePath, allowPenumbraMutation))
        {
            return false;
        }

        return !ModelDecimationCache.IsCachedOutput(filePath, _configService.Current.CacheFolder)
            && GetDecimationSupport(hash, filePath) == MdlDecimationSupport.Supported
            && TryNormalizeSettings(settings, out _);
    }

    private string? GetExistingDecimatedPath(string hash)
    {
        var candidate = ModelDecimationCache.GetPath(_configService.Current.CacheFolder, hash);
        return File.Exists(candidate) && _cachedOutputValidator.IsUsable(candidate) ? candidate : null;
    }
}
