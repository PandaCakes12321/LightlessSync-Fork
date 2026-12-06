using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using OtterTex;
using System.Collections.Concurrent;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService : IDisposable
{
    internal enum TextureScheduleDecisionKind
    {
        Schedule,
        SkipOutsideCache,
        SkipNoFeatureEnabled,
        SkipAlreadySuppressed,
        SkipPathMissing,
        SkipUnsupportedTexture,
        SkipNoTextureWorkNeeded,
        ScheduleHeaderUnavailable,
    }

    internal readonly record struct TextureScheduleDecision(
        bool ShouldSchedule,
        TextureMapKind MapKind,
        TextureScheduleDecisionKind Kind,
        string Reason);

    internal const string FolderName = "downscaled";
    private const int BlockMultiple = 4;
    private static readonly TextureScheduleDecisionKind[] ScheduleDecisionKinds = Enum.GetValues<TextureScheduleDecisionKind>();

    private readonly ILogger<TextureDownscaleService> _logger;
    private readonly LightlessConfigService _configService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly FileCacheManager _fileCacheManager;
    private readonly TextureCompressionService _textureCompressionService;
    private readonly TextureMetadataHelper _textureMetadataHelper;
    private readonly TextureProcessingQueue _processingQueue;
    private readonly AssetReadinessService _assetReadinessService;

    private readonly TaskRegistry<TextureDownscaleTaskKey> _downscaleDeduplicator = new();
    private readonly ProcessedAssetPathTracker _downscaledPaths;
    private readonly ConcurrentDictionary<string, byte> _suppressedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextureSizeCache _sizeCache;
    private readonly Lock _cacheRootLock = new();
    private string _configuredCacheRoot;
    private string _cacheRoot;
    private readonly long[] _scheduleDecisionCounts = new long[ScheduleDecisionKinds.Length];
    private readonly OptimizationQueueThresholdService _optimizationQueueThresholdService;
    private readonly AdjustableConcurrencyLimiter _downscaleLimiter;
    private readonly TextureProcessingMemory _memoryLimiter;
    private readonly record struct TextureDownscaleTaskKey(string Hash, string? OutputIdentity);

    public TextureDownscaleService(
        ILogger<TextureDownscaleService> logger,
        LightlessConfigService configService,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        FileCacheManager fileCacheManager,
        TextureCompressionService textureCompressionService,
        TextureMetadataHelper textureMetadataHelper,
        TextureProcessingQueue processingQueue,
        AssetReadinessService assetReadinessService,
        OptimizationQueueThresholdService optimizationQueueThresholdService,
        TextureProcessingMemory memoryLimiter)
    {
        _logger = logger;
        _configService = configService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _fileCacheManager = fileCacheManager;
        _textureCompressionService = textureCompressionService;
        _textureMetadataHelper = textureMetadataHelper;
        _processingQueue = processingQueue;
        _assetReadinessService = assetReadinessService;
        _optimizationQueueThresholdService = optimizationQueueThresholdService;
        _memoryLimiter = memoryLimiter;
        _configuredCacheRoot = configService.Current.CacheFolder;
        _cacheRoot = FileCacheKey.NormalizeResolvedPath(_configuredCacheRoot);
        _downscaledPaths = new(IsManagedDownscaledPath);
        _sizeCache = new TextureSizeCache(ResolveEffectiveSize);
        _fileCacheManager.CachePathAddedOrUpdated += _sizeCache.InvalidatePath;
        _fileCacheManager.CachePathRemoved += _sizeCache.InvalidatePath;
        _fileCacheManager.FileCachePathInvalidated += _sizeCache.InvalidatePath;
        _fileCacheManager.HashRemoved += _sizeCache.InvalidateHash;
        _fileCacheManager.CacheInventoryReset += _sizeCache.Clear;
        _fileCacheManager.CacheInventoryDirty += _sizeCache.Clear;

        var thresholds = optimizationQueueThresholdService.Current;
        _downscaleLimiter = new AdjustableConcurrencyLimiter(_logger, "TextureDownscale", thresholds.TextureDownscaleConcurrency);
        _optimizationQueueThresholdService.ThresholdsChanged += HandleThresholdsChanged;
    }

    public void Dispose()
    {
        _fileCacheManager.CachePathAddedOrUpdated -= _sizeCache.InvalidatePath;
        _fileCacheManager.CachePathRemoved -= _sizeCache.InvalidatePath;
        _fileCacheManager.FileCachePathInvalidated -= _sizeCache.InvalidatePath;
        _fileCacheManager.HashRemoved -= _sizeCache.InvalidateHash;
        _fileCacheManager.CacheInventoryReset -= _sizeCache.Clear;
        _fileCacheManager.CacheInventoryDirty -= _sizeCache.Clear;
        _sizeCache.Clear();
        _optimizationQueueThresholdService.ThresholdsChanged -= HandleThresholdsChanged;
        _downscaleLimiter.Dispose();
    }

    public void ScheduleDownscale(
        string hash,
        string filePath,
        TextureMapKind mapKind,
        CancellationToken cancellationToken = default)
        => ScheduleDownscale(hash, filePath, gamePath: null, mapKind, cancellationToken);

    public void ScheduleDownscale(
        string hash,
        string filePath,
        Func<TextureMapKind> mapKindFactory,
        CancellationToken cancellationToken = default)
        => ScheduleDownscale(hash, filePath, mapKindFactory, _playerPerformanceConfigService.Current.KeepOriginalTextureFiles, cancellationToken);

    public void ScheduleDownscale(
        string hash,
        string filePath,
        string? gamePath,
        TextureMapKind mapKind,
        CancellationToken cancellationToken = default,
        AssetProcessingPriority priority = AssetProcessingPriority.Background)
        => ScheduleDownscale(hash, filePath, gamePath, mapKind, _playerPerformanceConfigService.Current.KeepOriginalTextureFiles,
            cancellationToken, priority);

    public void ScheduleDownscale(
        string hash,
        string filePath,
        string? gamePath,
        TextureMapKind mapKind,
        bool preserveOriginal,
        CancellationToken cancellationToken = default,
        AssetProcessingPriority priority = AssetProcessingPriority.Background)
        => ScheduleDownscaleJob(hash, filePath, gamePath, mapKind, preserveOriginal, cancellationToken, priority);

    internal AssetOptimizationJob? ScheduleDownscaleJob(
        string hash, string filePath, string? gamePath, TextureMapKind mapKind, bool? preserveOriginal,
        CancellationToken cancellationToken, AssetProcessingPriority priority = AssetProcessingPriority.Background)
        => ScheduleDownscaleCore(hash, filePath, gamePath, new(mapKind),
            preserveOriginal ?? _playerPerformanceConfigService.Current.KeepOriginalTextureFiles, cancellationToken, priority);

    public void ScheduleDownscale(
        string hash,
        string filePath,
        string? gamePath,
        CancellationToken cancellationToken = default)
        => ScheduleDownscale(hash, filePath, gamePath, _playerPerformanceConfigService.Current.KeepOriginalTextureFiles, cancellationToken);

    public void ScheduleDownscale(
        string hash,
        string filePath,
        string? gamePath,
        bool preserveOriginal,
        CancellationToken cancellationToken = default)
        => ScheduleDownscaleCore(hash, filePath, gamePath, default, preserveOriginal, cancellationToken);

    public void ScheduleDownscale(
        string hash,
        string filePath,
        Func<TextureMapKind> mapKindFactory,
        bool preserveOriginal,
        CancellationToken cancellationToken = default)
        => ScheduleDownscaleCore(hash, filePath, gamePath: null, new(Factory: mapKindFactory), preserveOriginal, cancellationToken);

    private readonly record struct TextureMapSelection(TextureMapKind? Kind = null, Func<TextureMapKind>? Factory = null);

    private TextureMapKind ResolveMapKind(TextureMapSelection selection, string? gamePath, string filePath)
        => selection.Kind ?? selection.Factory?.Invoke() ?? _textureMetadataHelper.DetermineMapKind(gamePath, filePath);

    private AssetOptimizationJob? ScheduleDownscaleCore(
        string hash,
        string filePath,
        string? gamePath,
        TextureMapSelection mapSelection,
        bool preserveOriginal,
        CancellationToken cancellationToken,
        AssetProcessingPriority priority = AssetProcessingPriority.Background,
        DownloadCompression? download = null)
    {
        if (!ManagedAssetPathUtils.IsCacheManagedAssetPath(filePath, _configService.Current.CacheFolder, "tex"))
        {
            _logger.LogDebug("Skipping downscale for {Hash}; source path is outside cache folder: {Path}", hash, filePath);
            return null;
        }

        if (_suppressedHashes.ContainsKey(hash) || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        Xubc7DownscaleOutput? capturedOutput = null;
        var isXubc7 = TextureDerivedCacheService.IsXubc7Path(filePath, _configService.Current.CacheFolder);
        if (isXubc7)
        {
            try
            {
                var kind = ResolveMapKind(mapSelection, gamePath, filePath);
                capturedOutput = CaptureManagedXubc7DownscaleOutput(hash, filePath, kind);
                if (!capturedOutput.HasValue)
                    return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to determine texture map kind for {Hash}; skipping downscale", hash);
                return null;
            }
        }

        var taskKey = new TextureDownscaleTaskKey(FileCacheKey.NormalizeHash(hash), capturedOutput?.CacheKey);
        if (_downscaleDeduplicator.TryGetExisting(taskKey, out var existing))
        {
            _logger.LogTrace("Skipping downscale schedule for {Hash}; texture job is already active.", hash);
            return new(hash, (Task<bool>)existing);
        }

        var job = _downscaleDeduplicator.GetOrStart(taskKey, () => ExecuteScheduledDownscaleAsync(
            hash,
            filePath,
            gamePath,
            mapSelection,
            preserveOriginal || isXubc7,
            capturedOutput,
            cancellationToken,
            priority,
            download?.TakePrepared()));
        return new(hash, job);
    }

    public bool ShouldScheduleDownscale(string filePath)
    {
        if (!ManagedAssetPathUtils.IsCacheManagedAssetPath(filePath, _configService.Current.CacheFolder, "tex"))
        {
            return false;
        }

        return HasEnabledTextureProcessing;
    }

    internal bool HasEnabledTextureProcessing
        => PairOptimizationService.IsTextureOptimizationEnabled(_playerPerformanceConfigService.Current);

    public IReadOnlyDictionary<string, long> GetScheduleDecisionCounts()
    {
        Dictionary<string, long> counts = new(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in ScheduleDecisionKinds)
        {
            long count = Volatile.Read(ref _scheduleDecisionCounts[(int)kind]);
            if (count != 0)
                counts.Add(kind.ToString(), count);
        }
        return counts;
    }

    internal TextureScheduleDecision EvaluateScheduleDecision(string hash, string filePath, string? gamePath, TextureMapKind? mapKindOverride = null)
    {
        if (!ManagedAssetPathUtils.IsCacheManagedAssetPath(filePath, _configService.Current.CacheFolder, "tex"))
        {
            return RecordScheduleDecision(TextureMapKind.Unknown, TextureScheduleDecisionKind.SkipOutsideCache, "outside managed cache");
        }

        var performanceConfig = _playerPerformanceConfigService.Current;
        if (!PairOptimizationService.IsTextureOptimizationEnabled(performanceConfig))
        {
            return RecordScheduleDecision(TextureMapKind.Unknown, TextureScheduleDecisionKind.SkipNoFeatureEnabled, "all texture optimization features disabled");
        }

        if (_suppressedHashes.ContainsKey(hash))
        {
            return RecordScheduleDecision(TextureMapKind.Unknown, TextureScheduleDecisionKind.SkipAlreadySuppressed, "hash is suppressed");
        }

        bool isWindows = OperatingSystem.IsWindows();
        TexHeaderInfo headerInfo = default;
        bool hasHeader = false;
        bool missing = !isWindows && !File.Exists(filePath);
        if (!missing)
        {
            hasHeader = TryReadTexHeader(filePath, out headerInfo, out bool missingOnOpen);
            missing = isWindows && (missingOnOpen || (!hasHeader && !File.Exists(filePath)));
        }

        if (missing)
        {
            return RecordScheduleDecision(TextureMapKind.Unknown, TextureScheduleDecisionKind.SkipPathMissing, "source path missing");
        }

        var mapKind = mapKindOverride ?? _textureMetadataHelper.DetermineMapKind(gamePath, filePath);

        if (!hasHeader)
        {
            return RecordScheduleDecision(mapKind, TextureScheduleDecisionKind.ScheduleHeaderUnavailable, "header unavailable");
        }

        if (!headerInfo.IsSupported2D)
        {
            return RecordScheduleDecision(mapKind, TextureScheduleDecisionKind.SkipUnsupportedTexture, "unsupported texture layout");
        }

        var targetMaxDimension = ResolveTargetMaxDimension();
        var onlyDownscaleUncompressed = performanceConfig.OnlyDownscaleUncompressedTextures;
        var isIndexTexture = IsIndexMap(mapKind);
        var mapKindKnown = mapKind != TextureMapKind.Unknown;
        var needsMipTrim = mapKindKnown
            && !isIndexTexture
            && performanceConfig.EnableTextureDownscale
            && headerInfo.MipLevels > 1
            && (!onlyDownscaleUncompressed || !IsBlockCompressedFormat(headerInfo.Format))
            && ShouldTrimDimensions(headerInfo.Width, headerInfo.Height, headerInfo.Depth == 0 ? 1 : headerInfo.Depth, targetMaxDimension);
        var needsIndexDownscale = isIndexTexture
            && performanceConfig.EnableTextureDownscale
            && (headerInfo.Width > targetMaxDimension || headerInfo.Height > targetMaxDimension)
            && (!onlyDownscaleUncompressed || !IsBlockCompressedFormat(headerInfo.Format));
        var needsAutoCompress = TextureCompressionCapabilities.SupportsBlockCompressedDimensions(headerInfo.Width, headerInfo.Height)
            && TryResolveInlineAutoCompressionTarget(
                gamePath ?? filePath,
                mapKind,
                headerInfo,
                DXGIFormat.Unknown,
                out _,
                out _);

        if (needsMipTrim || needsIndexDownscale || needsAutoCompress)
        {
            var reason = needsMipTrim
                ? "mip trim required"
                : needsIndexDownscale
                    ? "index downscale required"
                    : "auto compression required";
            return RecordScheduleDecision(mapKind, TextureScheduleDecisionKind.Schedule, reason);
        }

        return RecordScheduleDecision(mapKind, TextureScheduleDecisionKind.SkipNoTextureWorkNeeded, "no texture work required");
    }

    private TextureScheduleDecision RecordScheduleDecision(
        TextureMapKind mapKind,
        TextureScheduleDecisionKind kind,
        string reason)
    {
        Interlocked.Increment(ref _scheduleDecisionCounts[(int)kind]);
        return new TextureScheduleDecision(kind is TextureScheduleDecisionKind.Schedule or TextureScheduleDecisionKind.ScheduleHeaderUnavailable, mapKind, kind, reason);
    }

    private void HandleThresholdsChanged(OptimizationQueueThresholds thresholds)
    {
        _downscaleLimiter.UpdateLimit(thresholds.TextureDownscaleConcurrency);
    }

    public IReadOnlyList<string> TrackStoredMaterial(string? gamePath, string filePath)
        => _textureMetadataHelper.TrackStoredMaterial(gamePath, filePath);

    private async Task<bool> ExecuteScheduledDownscaleAsync(
        string hash,
        string filePath,
        string? gamePath,
        TextureMapSelection mapSelection,
        bool preserveOriginal,
        Xubc7DownscaleOutput? capturedOutput,
        CancellationToken cancellationToken,
        AssetProcessingPriority priority,
        PreparedDownloadCompression? prepared)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var readinessResult = await _assetReadinessService.WaitForReadyAsync(hash, "tex", cancellationToken)
                .ConfigureAwait(false);
            if (!readinessResult)
            {
                _logger.LogDebug("Downscale readiness completed with failed ownership for texture {Hash}; continuing with current file state.", hash);
            }

            bool outputChanged = false;
            await _processingQueue.Enqueue(async token =>
            {
                token.ThrowIfCancellationRequested();

                TextureMapKind mapKind;
                try
                {
                    mapKind = capturedOutput?.MapKind ?? ResolveMapKind(mapSelection, gamePath, filePath);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to determine texture map kind for {Hash}; skipping downscale", hash);
                    return;
                }

                outputChanged = await DownscaleInternalAsync(hash, filePath, gamePath, mapKind, preserveOriginal,
                    token, capturedOutput, prepared).ConfigureAwait(false);
            }, cancellationToken, $"Downscale {hash}", priority).ConfigureAwait(false);
            return outputChanged;
        }
        finally
        {
            _fileCacheManager.TryDeleteCacheFile(prepared?.Path);
            prepared?.Write.Dispose();
        }
    }

    private bool TryResolveLiveSourcePath(string hash, string sourcePath, out string resolvedPath)
    {
        resolvedPath = sourcePath;

        bool hasSourcePath = !string.IsNullOrWhiteSpace(sourcePath);
        if (hasSourcePath && !IsManagedDownscaledPath(sourcePath) && File.Exists(sourcePath))
            return true;

        bool hasHash = !string.IsNullOrWhiteSpace(hash);
        if (hasHash && TryResolveActualTextureSourcePath(hash, out var actualSourcePath))
        {
            resolvedPath = actualSourcePath;
            return true;
        }

        if (hasSourcePath && File.Exists(sourcePath))
        {
            return true;
        }

        if (hasHash && _downscaledPaths.TryGetLiveTrackedPath(hash, out var trackedPath))
        {
            resolvedPath = trackedPath;
            return true;
        }

        if (hasHash)
        {
            var existingDownscaled = GetExistingDownscaledPath(hash);
            if (!string.IsNullOrEmpty(existingDownscaled))
            {
                _downscaledPaths.Track(hash, existingDownscaled);
                resolvedPath = existingDownscaled;
                return true;
            }
        }

        var cacheEntry = _fileCacheManager.GetFileCacheByHash(hash);
        if (cacheEntry is null
            || !cacheEntry.IsCacheEntry
            || string.IsNullOrWhiteSpace(cacheEntry.ResolvedFilepath)
            || !CachePathUtils.IsCacheManagedPath(cacheEntry.ResolvedFilepath, _configService.Current.CacheFolder)
            || !File.Exists(cacheEntry.ResolvedFilepath))
        {
            resolvedPath = sourcePath;
            return false;
        }

        resolvedPath = cacheEntry.ResolvedFilepath;
        return true;
    }

    private bool TryResolveActualTextureSourcePath(string hash, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        var actualPath = _fileCacheManager.ResolveBestCachePathByHash(hash, ".tex", includeDerivedCacheEntries: false);
        if (!string.IsNullOrWhiteSpace(actualPath))
        {
            path = actualPath;
            return true;
        }

        return false;
    }

    private bool IsManagedDownscaledPath(string path)
        => ManagedAssetPathUtils.IsDerivedCachePath(path, _configService.Current.CacheFolder, FolderName);

    public void SetDownscaleSuppressed(IEnumerable<string> hashes, bool suppressed)
    {
        if (hashes is null)
        {
            return;
        }

        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                continue;
            }

            bool changed = suppressed ? _suppressedHashes.TryAdd(hash, 1) : _suppressedHashes.TryRemove(hash, out _);
            if (changed)
                _sizeCache.InvalidateHash(hash);
        }
    }

    public string GetPreferredPath(string hash, string originalPath)
        => GetPreferredPathCore(hash, originalPath, null);

    internal string GetPreferredPath(string hash, string originalPath, Func<string, bool> pathExists)
        => GetPreferredPathCore(hash, originalPath, pathExists);

    private string GetPreferredPathCore(string hash, string originalPath, Func<string, bool>? pathExists)
    {
        string cacheRoot = GetCacheRoot();
        // force original path when pair requested original assets
        if (_suppressedHashes.ContainsKey(hash))
        {
            return originalPath;
        }

        return _downscaledPaths.GetPreferredPath(hash, originalPath,
            () => Path.Combine(cacheRoot, FolderName, $"{hash}.tex"), pathExists);
    }

    internal long GetEffectiveSize(string hash, FileCacheEntity entry, long originalSize)
    {
        TextureSizeCache.Input input = new(hash, entry.ResolvedFilepath, entry.EffectiveContentHash,
            entry.LastModifiedTicks, originalSize, GetCacheRoot(), _suppressedHashes.ContainsKey(hash));
        return _fileCacheManager.CanCacheFileSizes(input.SourcePath, input.CacheFolder)
            ? _sizeCache.Get(input) : ResolveEffectiveSize(input).Size;
    }

    private string GetCacheRoot()
    {
        lock (_cacheRootLock)
        {
            string root = _configService.Current.CacheFolder;
            if (!CachePathUtils.LocalPathComparer.Equals(_configuredCacheRoot, root))
            {
                _downscaledPaths.Clear();
                _sizeCache.Clear();
                _configuredCacheRoot = root;
                _cacheRoot = FileCacheKey.NormalizeResolvedPath(root);
            }
            return _cacheRoot;
        }
    }

    private TextureSizeCache.Resolution ResolveEffectiveSize(TextureSizeCache.Input input)
    {
        FileInfo? metadata = null;
        bool Exists(string path)
        {
            if (metadata == null || !CachePathUtils.LocalPathComparer.Equals(metadata.FullName, path))
                metadata = new FileInfo(path);
            return metadata.Exists;
        }

        try
        {
            string output = Path.Combine(input.CacheFolder, FolderName, $"{input.Hash}.tex");
            string path = input.Suppressed ? input.SourcePath
                : _downscaledPaths.GetPreferredPath(input.Hash, input.SourcePath, () => output, Exists);
            bool cacheable = _fileCacheManager.CanCacheFileSizes(path, input.CacheFolder);
            if (CachePathUtils.LocalPathComparer.Equals(path, input.SourcePath)
                && string.Equals(input.Hash, input.ContentHash, StringComparison.OrdinalIgnoreCase)
                && !IsManagedDownscaledPath(path))
                return new(input.OriginalSize, output, path, cacheable);

            return new(Exists(path) && metadata!.Length > 0 ? metadata.Length : input.OriginalSize, output, path, cacheable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogTrace(ex, "Failed to read effective texture size for {Hash}", input.Hash);
            return new(input.OriginalSize, string.Empty, string.Empty, Cacheable: false);
        }
    }

    public bool TryClearDownscaledTexture(string hash, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        bool cleared = _downscaledPaths.TryClear(hash, deleteFile, _fileCacheManager.TryDeleteCacheFile, () => GetExistingDownscaledPath(hash));
        cleared |= _downscaledPaths.RemoveByKeyPrefix(Xubc7TextureCacheKey.GetOptimizedVariantPrefix(hash));
        if (deleteFile)
        {
            try
            {
                foreach (var path in EnumerateDownscaledCachePaths(GetCacheRoot(), hash).ToArray())
                {
                    cleared |= File.Exists(path);
                    _fileCacheManager.TryDeleteCacheFile(path);
                }
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Failed to enumerate downscaled textures for {Hash}", hash);
                _fileCacheManager.ReportCacheInventoryDirty();
            }
        }

        _sizeCache.InvalidateHash(hash);
        return cleared;
    }

    public Task WaitForPendingJobsAsync(IEnumerable<string>? hashes, CancellationToken token)
    {
        if (hashes is null)
        {
            return Task.CompletedTask;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hash in hashes)
        {
            if (!string.IsNullOrEmpty(hash))
                seen.Add(hash);
        }

        if (seen.Count == 0)
            return Task.CompletedTask;

        var pending = _downscaleDeduplicator.GetExistingTasks(key => seen.Contains(key.Hash));
        if (pending.Count == 0)
        {
            return Task.CompletedTask;
        }

        return Task.WhenAll(pending).WaitAsync(token);
    }
}
