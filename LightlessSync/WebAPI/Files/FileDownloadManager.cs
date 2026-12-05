using ASCF;
using ASCF.Files;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Files;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http.Headers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager : DisposableMediatorSubscriberBase, IHostedService
{
    private static readonly JsonSerializerOptions _httpJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly FileCompactor _fileCompactor;
    private readonly FileCacheManager _fileDbManager;
    private readonly StorageCapacityService _storageCapacity;
    private readonly BlacklistService? _blacklist;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly LightlessConfigService _configService;
    private readonly TextureDerivedCacheService _textureDerivedCacheService;
    private readonly TextureDownloadOptimizationService _textureDownloadOptimizationService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly FileDownloadDeduplicator _downloadDeduplicator;
    private readonly AssetReadinessService _assetReadinessService;
    private readonly DownloadMetadataCache _downloadMetadata = new(TimeProvider.System);
    private readonly DownloadSourceHistory _sourceHistory = new();

    private readonly ConcurrentDictionary<string, DownloadSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly KeyedSerialTaskQueue<string, DownloadRequest> _downloadQueue;
    private readonly Lock _shutdownLock = new();
    private Task? _shutdown;

    private readonly ConcurrentDictionary<ThrottledStream, byte> _activeDownloadStreams;
    private readonly ShardHealthTracker _shardHealthTracker;
    private readonly DownloadSessionStats _sessionStats;
    private readonly DownloadDecodeLimiter _downloadDecodeLimiter;
    private readonly Lock _ownerDownloadsLock = new();
    private readonly Dictionary<string, OwnerDownloadState> _ownerDownloads = new(StringComparer.Ordinal);
    private long _downloadFinishedEventId;
    private long _downloadStateVersion;
    private TaskCompletionSource<long> _downloadStateChanged = CreateDownloadStateChangeSource();

    private static readonly TimeSpan _noProgressTimeout = FileHttpResponseReader.NoProgressTimeout;
    private static readonly TimeSpan _queueReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _queueReadyFallbackPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _throughputWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _retryBaseDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _retryDelayCap = TimeSpan.FromSeconds(15);
    private const long _minTrackedFileBytes = 1024 * 1024;
    private const long _minBytesPerSecondFloor = 1024 * 1024;
    private const int _minPullThroughSeedPercent = 10;
    private const int _maxPullThroughSeedPercent = 30;
    private long _metadataCacheHits;
    private long _metadataJoinedRequests;
    private long _metadataFetchedRequests;
    private long _ownerTransferReuseHits;
    private long _lastAssignedCacheAccessTicks;
    internal readonly record struct DirectDownloadResumeState(long Offset, bool IsComplete)
    {
        public static DirectDownloadResumeState Restart => default;
        public static DirectDownloadResumeState Resume(long offset) => new(offset, IsComplete: false);
        public static DirectDownloadResumeState Complete(long encodedLength) => new(encodedLength, IsComplete: true);
    }

    internal readonly record struct DownloadTransferMetrics(long BytesTransferred, TimeSpan Duration, bool WasBandwidthLimited);
    internal readonly record struct DownloadTransferResult(DownloadTransferMetrics Metrics, Task ConsumerCompletion);
    private readonly record struct DownloadConsumerCompletion(Task Completion);

    private sealed class OwnerDownloadState
    {
        public int SessionCount;
        public int PendingDownloadCount;
        public Dictionary<string, OwnerTransferReference> TransfersByHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct OwnerTransferReference(DownloadFileTransfer Transfer, int RefCount);
    public readonly record struct DownloadPreparationMetrics(
        long MetadataCacheHits,
        long MetadataJoinedRequests,
        long MetadataFetchedRequests,
        long OwnerTransferReuseHits);

    private static TaskCompletionSource<long> CreateDownloadStateChangeSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FileDownloadManager(
        ILogger<FileDownloadManager> logger,
        LightlessMediator mediator,
        FileTransferOrchestrator orchestrator,
        FileCacheManager fileCacheManager,
        StorageCapacityService storageCapacity,
        FileCompactor fileCompactor,
        LightlessConfigService configService,
        TextureDerivedCacheService textureDerivedCacheService,
        TextureDownloadOptimizationService textureDownloadOptimizationService,
        ModelDecimationService modelDecimationService,
        ShardHealthTracker shardHealthTracker,
        DownloadSessionStats sessionStats,
        DownloadDecodeLimiter downloadDecodeLimiter,
        FileDownloadDeduplicator downloadDeduplicator,
        AssetReadinessService assetReadinessService,
        BlacklistService? blacklist) : base(logger, mediator)
    {
        _orchestrator = orchestrator;
        _fileDbManager = fileCacheManager;
        _storageCapacity = storageCapacity;
        _fileCompactor = fileCompactor;
        _configService = configService;
        _textureDerivedCacheService = textureDerivedCacheService;
        _textureDownloadOptimizationService = textureDownloadOptimizationService;
        _modelDecimationService = modelDecimationService;
        _downloadDeduplicator = downloadDeduplicator;
        _assetReadinessService = assetReadinessService;
        _shardHealthTracker = shardHealthTracker;
        _sessionStats = sessionStats;
        _downloadDecodeLimiter = downloadDecodeLimiter;
        _blacklist = blacklist;
        _activeDownloadStreams = new();
        _downloadQueue = new KeyedSerialTaskQueue<string, DownloadRequest>(
            ExecuteDownloadRequestAsync,
            HandleDownloadQueueFailure,
            StringComparer.Ordinal);

        Mediator.Subscribe<DownloadLimitChangedMessage>(this, _ =>
        {
            if (_activeDownloadStreams.IsEmpty) return;

            var newLimit = _orchestrator.DownloadLimitPerSlot();

            foreach (var stream in _activeDownloadStreams.Keys)
                stream.BandwidthLimit = newLimit;
        });

        Mediator.Subscribe<DisconnectedMessage>(this, _ =>
        {
            Logger.LogDebug("Disconnected from server, clearing in-flight downloads");
            ClearDownload();
            _shardHealthTracker.ResetThrottling();
            _downloadDecodeLimiter.ResetMetrics();
            _sessionStats.Reset();
            _downloadMetadata.Reset();
        });
    }

    private bool IsBlacklisted(string? uid) => !string.IsNullOrWhiteSpace(uid) && _blacklist?.IsBlacklisted(uid) == true;
    public List<DownloadFileTransfer> CurrentDownloads => [.. _activeSessions.Values.SelectMany(s => s.Downloads)];
    public int ForbiddenTransferCount => _orchestrator.ForbiddenTransferCount;
    public bool IsReady => _orchestrator.IsInitialized;
    public bool IsDownloading => !_activeSessions.IsEmpty || _downloadQueue.HasWork;
    public DownloadPreparationMetrics GetPreparationMetrics()
        => new(
            Volatile.Read(ref _metadataCacheHits),
            Volatile.Read(ref _metadataJoinedRequests),
            Volatile.Read(ref _metadataFetchedRequests),
            Volatile.Read(ref _ownerTransferReuseHits));

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        var limiter = _downloadDecodeLimiter.GetSnapshot();
        var contexts = _downloadDecodeLimiter.GetContextSnapshot();
        var recommendation = TransferConcurrencyLimits.Recommended;
        return new Dictionary<string, object?>
        {
            ["isDownloading"] = IsDownloading,
            ["currentDownloadCount"] = CurrentDownloads.Count,
            ["forbiddenTransferCount"] = _orchestrator.ForbiddenTransferCount,
            ["directDownloadsConfigEnabled"] = _configService.Current.UseDirectDownloads,
            ["preferXubc7TextureDownloads"] = _configService.Current.PreferXubc7TextureDownloads,
            ["requestXubc7DerivedDownloads"] = ShouldRequestXubc7DerivedMetadata(),
            ["downloadDecompressionConcurrency"] = _downloadDecodeLimiter.CurrentLimit,
            ["transferConcurrency"] = new
            {
                logicalProcessorCount = Environment.ProcessorCount,
                availablePhysicalCoreCount = TransferConcurrencyLimits.AvailablePhysicalCoreCount,
                physicalCoreCountEstimated = TransferConcurrencyLimits.IsPhysicalCoreCountEstimated,
                configuredParallelDownloads = TransferConcurrencyLimits.ClampParallelDownloads(
                    _configService.Current.ParallelDownloads),
                configuredProcessingWorkers = limiter.Limit,
                configuredConcurrentPairs = TransferConcurrencyLimits.ClampConcurrentPairApplications(
                    _configService.Current.MaxConcurrentPairApplications),
                recommendedParallelDownloads = recommendation.ParallelDownloads,
                recommendedProcessingWorkers = recommendation.ProcessingWorkers,
                recommendedConcurrentPairs = recommendation.ConcurrentPairs,
            },
            ["downloadDecompressionLimiter"] = new
            {
                metricsSinceUtc = limiter.MetricsSinceUtc.ToString("O"),
                limit = limiter.Limit,
                active = limiter.Active,
                waiting = limiter.Waiting,
                peakActive = limiter.PeakActive,
                peakWaiting = limiter.PeakWaiting,
                acquisitionCount = limiter.AcquisitionCount,
                contendedAcquisitionCount = limiter.ContendedAcquisitionCount,
                totalWaitMs = limiter.TotalWaitMs,
                maxWaitMs = limiter.MaxWaitMs,
            },
            ["downloadDecodeContexts"] = new
            {
                limit = contexts.Limit,
                active = contexts.Active,
                waiting = contexts.Waiting,
                peakActive = contexts.PeakActive,
                peakWaiting = contexts.PeakWaiting,
            },
            ["sessionStats"] = _sessionStats.GetDiagnosticInfo(),
            ["storageCapacity"] = _storageCapacity.GetDiagnosticInfo(),
        };
    }

    public bool IsDownloadingFor(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return false;

        lock (_ownerDownloadsLock)
        {
            return _ownerDownloads.TryGetValue(ownerKey, out var state) && state.SessionCount > 0;
        }
    }

    public int GetPendingDownloadCount(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return 0;

        lock (_ownerDownloadsLock)
        {
            return _ownerDownloads.TryGetValue(ownerKey, out var state) ? state.PendingDownloadCount : 0;
        }
    }

    public long GetDownloadStateVersion()
        => Volatile.Read(ref _downloadStateVersion);

    public async Task<bool> WaitForDownloadStateChangeAsync(long observedVersion, TimeSpan timeout, CancellationToken ct)
    {
        if (GetDownloadStateVersion() != observedVersion)
        {
            return true;
        }

        var changedTask = _downloadStateChanged.Task;
        if (GetDownloadStateVersion() != observedVersion)
        {
            return true;
        }

        if (timeout <= TimeSpan.Zero)
        {
            return GetDownloadStateVersion() != observedVersion;
        }

        try
        {
            await changedTask.WaitAsync(timeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
        }

        return GetDownloadStateVersion() != observedVersion;
    }

    private int AddKnownTransfersForOwner(
        string? ownerKey,
        IEnumerable<string> requestedHashes,
        Dictionary<string, DownloadFileTransfer> transfersByHash)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
        {
            return 0;
        }

        lock (_ownerDownloadsLock)
        {
            if (!_ownerDownloads.TryGetValue(ownerKey, out var state) || state.TransfersByHash.Count == 0)
            {
                return 0;
            }

            var hits = 0;
            foreach (var hash in requestedHashes)
            {
                if (transfersByHash.ContainsKey(hash)
                    || !state.TransfersByHash.TryGetValue(hash, out var entry))
                {
                    continue;
                }

                transfersByHash[hash] = entry.Transfer;
                hits++;
            }

            return hits;
        }
    }

    private void ConsumeDownloadMetadata(
        FileTransferConnection connection,
        DownloadMetadata? metadata,
        Dictionary<string, DownloadFileTransfer> transfers,
        ref bool addedForbidden)
    {
        if (metadata is null)
        {
            return;
        }

        if (metadata.IsForbidden)
        {
            if (!string.IsNullOrWhiteSpace(metadata.Hash)
                && _orchestrator.AddForbiddenTransfer(metadata.CreateTransfer(), connection))
            {
                addedForbidden = true;
            }

            _sessionStats.RecordMissingFile(metadata.Hash, $"forbidden by {metadata.ForbiddenBy}");
            return;
        }

        if (!metadata.FileExists)
        {
            _sessionStats.RecordMissingFile(metadata.Hash, "not on server");
            return;
        }
        if (metadata.Size <= 0)
        {
            _sessionStats.RecordMissingFile(metadata.Hash, "size 0");
            return;
        }

        if (!string.IsNullOrWhiteSpace(metadata.Hash))
        {
            transfers[metadata.Hash] = metadata.CreateTransfer();
        }
    }

    public bool IsForbiddenHash(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        return _orchestrator.HasForbiddenTransfer(hash);
    }

    internal (string? AlternateHash, DownloadedTextureCandidates Textures) FindCacheSources(
        DownloadPreparationResult preparation, DownloadFileTransfer transfer)
    {
        if (preparation.Connection is not { } connection || !transfer.CanBeTransferred)
            return default;

        preparation.Assets.TryGetValue(transfer.Hash, out var asset);
        var file = asset.CanUseXubc7 ? GetXubc7DirectFile(connection, transfer) : null;
        return _sourceHistory.FindSources(connection.Session.ServiceUri, transfer, file, asset.OutputPolicy);
    }

    private bool ShouldUseDirectDownloads()
        => _configService.Current.UseDirectDownloads;

    private DateTime GetNextCacheAccessTimeUtc()
    {
        while (true)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            var observedTicks = Volatile.Read(ref _lastAssignedCacheAccessTicks);
            var assignedTicks = Math.Max(nowTicks, observedTicks + 1);
            var originalTicks = Interlocked.CompareExchange(ref _lastAssignedCacheAccessTicks, assignedTicks, observedTicks);
            if (originalTicks == observedTicks)
            {
                return new DateTime(assignedTicks, DateTimeKind.Utc);
            }
        }
    }

    public static void MungeBuffer(Span<byte> buffer)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.DownloadBlockTransform);
        Span<Vector<byte>> vectors = MemoryMarshal.Cast<byte, Vector<byte>>(buffer);
        Vector<byte> mask = new(QueuedBlockStreamReader.XorMask);
        for (int i = 0; i < vectors.Length; ++i)
            vectors[i] ^= mask;

        for (int i = vectors.Length * Vector<byte>.Count; i < buffer.Length; ++i)
            buffer[i] ^= QueuedBlockStreamReader.XorMask;
    }

    public void ClearDownload()
    {
        DownloadSession[] active = _activeSessions.SnapshotValues().ToArray();
        KeyedSerialTaskQueue<string, DownloadRequest>.RemovalResult removed = _downloadQueue.RemoveAllPending();
        DownloadSession[] running = active.Concat(removed.Running.Select(static request => request.Session)).Distinct().ToArray();
        try
        {
            CancelDownloadsAsync(running, removed.Pending).GetAwaiter().GetResult();
        }
        finally
        {
            if (running.Length != 0 || removed.Pending.Count != 0)
                SignalDownloadStateChanged();

            Mediator.Publish(new DownloadClearedMessage());
        }
    }

    // Character runtime teardown must not cancel actorless downloads (for example,
    // subscribed Intoner layouts) merely attributed to the same publisher.
    public void ClearCharacterDownloads(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return;

        HashSet<GameObjectHandler> clearedHandlers = [];
        DownloadSession[] active = _activeSessions.SnapshotValues()
            .Where(session => session.Handler is not null && MatchesOwnerKey(session.OwnerUid, ownerKey)).ToArray();

        Predicate<DownloadRequest> matchesCharacter = request =>
            request.Session.Handler is not null && MatchesOwnerKey(request.Session.OwnerUid, ownerKey);
        KeyedSerialTaskQueue<string, DownloadRequest>.RemovalResult removed =
            _downloadQueue.RemovePending(matchesCharacter);
        DownloadSession[] running = active.Concat(removed.Running.Select(static request => request.Session)).Distinct().ToArray();
        foreach (DownloadSession session in running.Concat(removed.Pending.Select(static request => request.Session)))
        {
            if (session.Handler is not null)
                clearedHandlers.Add(session.Handler);
        }

        try
        {
            CancelDownloadsAsync(running, removed.Pending).GetAwaiter().GetResult();
        }
        finally
        {
            foreach (var handler in clearedHandlers)
                Mediator.Publish(new DownloadClearedMessage(BuildSessionKey(handler, ownerKey), handler, ownerKey));

            if (running.Length != 0 || removed.Pending.Count != 0)
                SignalDownloadStateChanged();
        }
    }

    private void ClearDownload(DownloadSession session)
    {
        foreach (var hash in session.OwnedDownloads.Keys.ToList())
        {
            CompleteOwnedDownload(session, hash, false);
        }

        UntrackSessionForOwner(session);
        session.Status.Clear();
        session.Progress.Clear();
        session.OwnedDownloads.Clear();
        session.OwnedDownloadExtensions.Clear();
        session.Downloads.Clear();

        if (!string.IsNullOrWhiteSpace(session.SessionKey))
            _activeSessions.TryRemove(new KeyValuePair<string, DownloadSession>(session.SessionKey, session));
    }

    private void CancelDownload(DownloadSession session)
    {
        session.Cancel();
    }

    private void CancelPendingDownload(DownloadRequest request)
    {
        DownloadSession session = request.Session;
        try
        {
            CancelDownload(session);
        }
        finally
        {
            ClearDownload(session);
            request.Completion.TrySetCanceled(session.CancellationToken);
            session.Dispose();
        }
    }

    private static bool MatchesOwnerKey(string? sessionOwnerKey, string ownerKey)
        => !string.IsNullOrWhiteSpace(sessionOwnerKey)
            && string.Equals(sessionOwnerKey, ownerKey, StringComparison.Ordinal);

    private void TrackSessionForOwner(DownloadSession session)
    {
        if (string.IsNullOrWhiteSpace(session.OwnerUid)
            || Interlocked.Exchange(ref session.OwnerIndexTracked, 1) != 0)
        {
            return;
        }

        lock (_ownerDownloadsLock)
        {
            if (!_ownerDownloads.TryGetValue(session.OwnerUid, out var state))
            {
                state = new OwnerDownloadState();
                _ownerDownloads[session.OwnerUid] = state;
            }

            state.SessionCount++;
            state.PendingDownloadCount += session.Downloads.Count;

            foreach (var download in session.Downloads)
            {
                if (string.IsNullOrWhiteSpace(download.Hash))
                {
                    continue;
                }

                if (state.TransfersByHash.TryGetValue(download.Hash, out var existing))
                {
                    state.TransfersByHash[download.Hash] = new OwnerTransferReference(existing.Transfer, existing.RefCount + 1);
                }
                else
                {
                    state.TransfersByHash[download.Hash] = new OwnerTransferReference(download, 1);
                }
            }
        }
    }

    private void UntrackSessionForOwner(DownloadSession session)
    {
        if (string.IsNullOrWhiteSpace(session.OwnerUid)
            || Interlocked.Exchange(ref session.OwnerIndexTracked, 0) == 0)
        {
            return;
        }

        lock (_ownerDownloadsLock)
        {
            if (!_ownerDownloads.TryGetValue(session.OwnerUid, out var state))
            {
                return;
            }

            state.SessionCount = Math.Max(0, state.SessionCount - 1);
            state.PendingDownloadCount = Math.Max(0, state.PendingDownloadCount - session.Downloads.Count);

            foreach (var download in session.Downloads)
            {
                if (string.IsNullOrWhiteSpace(download.Hash)
                    || !state.TransfersByHash.TryGetValue(download.Hash, out var existing))
                {
                    continue;
                }

                if (existing.RefCount <= 1)
                {
                    state.TransfersByHash.Remove(download.Hash);
                }
                else
                {
                    state.TransfersByHash[download.Hash] = new OwnerTransferReference(existing.Transfer, existing.RefCount - 1);
                }
            }

            if (state.SessionCount == 0 && state.PendingDownloadCount == 0 && state.TransfersByHash.Count == 0)
            {
                _ownerDownloads.Remove(session.OwnerUid);
            }
        }
    }

    public async Task<DownloadExecutionResult> DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null, DownloadPriority priority = DownloadPriority.Normal)
    {
        var assets = BuildAssetPlan(fileReplacementDto, !skipDownscale, token: ct);
        foreach (var (hash, asset) in assets)
        {
            ct.ThrowIfCancellationRequested();
            if (FindLocalDownload(hash, asset) is not null)
                assets.Remove(hash);
        }
        if (assets.Count == 0)
            return DownloadExecutionResult.Completed;

        var preparation = await PrepareAssetPlanAsync(GetDownloadStateVersion(), gameObject, assets,
            ReadOnlyDictionary<string, DownloadFileTransfer>.Empty, ct, ownerUid).ConfigureAwait(false);
        var downloads = preparation.Transfers as List<DownloadFileTransfer> ?? [.. preparation.Transfers];
        if (downloads.Count == 0)
        {
            return DownloadExecutionResult.Completed;
        }

        return await DownloadFiles(
                preparation.Connection ?? throw new InvalidOperationException("Download preparation has no connection"),
                gameObject,
                fileReplacementDto,
                downloads,
                ct,
                skipDownscale,
                skipDecimation,
                ownerUid,
                priority,
                preparation.Assets)
            .ConfigureAwait(false);
    }

    internal string? FindLocalDownload(FileReplacementData file)
    {
        var asset = DownloadAssetRequest.Create(file, path => _modelDecimationService.IsDecimationAllowedForPath(path),
            _textureDownloadOptimizationService.CaptureOutputPolicy(true));
        return FindLocalDownload(file.Hash, asset);
    }

    private string? FindLocalDownload(string hash, DownloadAssetRequest asset)
        => asset.CanUseXubc7 ? _textureDownloadOptimizationService.ResolveCachedTexture(hash, asset.OutputPolicy)
            : _fileDbManager.ResolveDownloadSource(hash, asset.SourceKind, asset.GamePath.Length == 0 ? null : asset.Extension, asset.ManagedOnly)?.ResolvedFilepath;

    private Dictionary<string, DownloadAssetRequest> BuildAssetPlan(IReadOnlyList<FileReplacementData> files,
        bool allowDownscale, Func<string, bool>? requiresOriginal = null, CancellationToken token = default)
        => files.Count == 0 ? new(StringComparer.OrdinalIgnoreCase)
            : DownloadAssetRequest.Build(files, path => _modelDecimationService.IsDecimationAllowedForPath(path),
                _textureDownloadOptimizationService.CaptureOutputPolicy(allowDownscale), requiresOriginal, token);

    public Task<DownloadExecutionResult> DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, List<DownloadFileTransfer> downloads, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null, DownloadPriority priority = DownloadPriority.Normal)
        => DownloadFiles(
            _orchestrator.GetConnection(),
            gameObject,
            fileReplacementDto,
            downloads,
            ct,
            skipDownscale,
            skipDecimation,
            ownerUid,
            priority);

    internal Task<DownloadExecutionResult> DownloadFiles(
        FileTransferConnection connection,
        GameObjectHandler? gameObject,
        List<FileReplacementData> fileReplacementDto,
        List<DownloadFileTransfer> downloads,
        CancellationToken ct,
        bool skipDownscale = false,
        bool skipDecimation = false,
        string? ownerUid = null,
        DownloadPriority priority = DownloadPriority.Normal,
        IReadOnlyDictionary<string, DownloadAssetRequest>? assets = null)
    {
        var session = new DownloadSession(
            connection,
            BuildSessionKey(gameObject, ownerUid),
            gameObject,
            downloads,
            ownerUid,
            priority)
        {
            Assets = assets ?? BuildAssetPlan(fileReplacementDto, !skipDownscale, token: ct),
        };
        var completion = new TaskCompletionSource<DownloadExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new DownloadRequest(session, fileReplacementDto, ct, skipDownscale, skipDecimation, completion);
        return EnqueueDownloadAsync(request);
    }

    private Task<DownloadExecutionResult> EnqueueDownloadAsync(DownloadRequest request)
    {
        TrackSessionForOwner(request.Session);
        var sessionKey = request.Session.SessionKey;
        if (string.IsNullOrWhiteSpace(sessionKey))
            sessionKey = $"session:{request.Session.Id:N}";

        if (!_downloadQueue.Enqueue(sessionKey, request))
            CancelPendingDownload(request);

        return request.Completion.Task;
    }

    private void HandleDownloadQueueFailure(DownloadRequest request, Exception exception)
    {
        Logger.LogError(exception, "Unexpected failure while processing the download queue for {sessionKey}", request.Session.SessionKey);
        CancelDownload(request.Session);
        ClearDownload(request.Session);
        request.Completion.TrySetException(exception);
        request.Session.Dispose();
    }

    private async Task ExecuteDownloadRequestAsync(DownloadRequest request)
    {
        DownloadSession session = request.Session;
        try
        {
            using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(
                request.CancellationToken,
                session.CancellationToken);
            CancellationToken cancellationToken = executionCts.Token;
            if (cancellationToken.IsCancellationRequested)
            {
                ClearDownload(session);
                request.Completion.TrySetCanceled(cancellationToken);
                return;
            }

            if (IsBlacklisted(session.OwnerUid))
            {
                Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", session.OwnerUid);
                ClearDownload(session);
                request.Completion.TrySetResult(DownloadExecutionResult.Completed);
                return;
            }

            if (!string.IsNullOrWhiteSpace(session.SessionKey))
            {
                _activeSessions[session.SessionKey] = session;
            }

            Mediator.Publish(new HaltScanMessage(nameof(DownloadFiles)));
            try
            {
                using (OperationTimingProfile.MeasureCurrent("download.manager.total"))
                {
                    await DownloadFilesInternal(session, request.Replacements, cancellationToken,
                            request.SkipDownscale, request.SkipDecimation)
                        .ConfigureAwait(false);
                }
                request.Completion.TrySetResult(session.CreateResult());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ClearDownload(session);
                request.Completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
            {
                RecordDownloadFailure(session, ex);
                ClearDownload(session);
                request.Completion.TrySetResult(session.CreateResult());
            }
            catch (Exception ex)
            {
                ClearDownload(session);
                request.Completion.TrySetException(ex);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(session.SessionKey))
                    Mediator.Publish(new DownloadFinishedMessage(session.SessionKey, session.Handler, Interlocked.Increment(ref _downloadFinishedEventId), session.OwnerUid));

                if (!string.IsNullOrWhiteSpace(session.SessionKey))
                {
                    _activeSessions.TryRemove(session.SessionKey, out _);
                }

                SignalDownloadStateChanged();
                Mediator.Publish(new ResumeScanMessage(nameof(DownloadFiles)));
            }
        }
        finally
        {
            session.Dispose();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary> closes download admission and joins processing before dependencies stop </summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_shutdownLock)
        {
            if (_shutdown is null)
            {
                Task processors = _downloadQueue.CompleteAsync();
                KeyedSerialTaskQueue<string, DownloadRequest>.RemovalResult removed = _downloadQueue.RemoveAllPending();
                DownloadSession[] running = removed.Running.Select(static request => request.Session)
                    .Concat(_activeSessions.SnapshotValues()).Distinct().ToArray();
                _shutdown = Task.Run(() => StopDownloadsAsync(processors, running, removed.Pending));
            }

            return _shutdown;
        }
    }

    private Task CancelDownloadsAsync(IReadOnlyList<DownloadSession> running, IReadOnlyList<DownloadRequest> pending)
    {
        List<Func<Task>> cancellations = [];
        foreach (DownloadSession session in running)
            cancellations.Add(() => { CancelDownload(session); return Task.CompletedTask; });
        foreach (DownloadRequest request in pending)
            cancellations.Add(() => { CancelPendingDownload(request); return Task.CompletedTask; });

        return ShutdownSequence.RunAsync(cancellations.ToArray());
    }

    private Task StopDownloadsAsync(Task processors, IReadOnlyList<DownloadSession> running, IReadOnlyList<DownloadRequest> pending)
    {
        return ShutdownSequence.RunAsync(() => CancelDownloadsAsync(running, pending), () => processors, () =>
        {
            DisposeDownloadStreams();
            return Task.CompletedTask;
        }, () =>
        {
            SignalDownloadStateChanged();
            Mediator.Publish(new DownloadClearedMessage());
            return Task.CompletedTask;
        });
    }

    private void DisposeDownloadStreams()
    {
        foreach (var stream in _activeDownloadStreams.SnapshotKeys())
        {
            try { stream.Dispose(); }
            catch
            {
                // ignore
            }
            finally { _activeDownloadStreams.TryRemove(stream, out _); }
        }
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            _sourceHistory.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class DownloadSession : IDisposable
    {
        private readonly CancellationTokenSource _cancellationCts;
        private int _failureKind;
        private int _disposeState;

        public DownloadSession(
            FileTransferConnection connection,
            string? sessionKey,
            GameObjectHandler? handler,
            List<DownloadFileTransfer> downloads,
            string? ownerUid,
            DownloadPriority priority)
        {
            _cancellationCts = CancellationTokenSource.CreateLinkedTokenSource(connection.Session.Lifetime);
            Connection = connection;
            SessionKey = sessionKey;
            Handler = handler;
            ObjectName = handler?.Name ?? "Unknown";
            Downloads = downloads;
            OwnerUid = ownerUid;
            Priority = priority;
        }

        public FileTransferConnection Connection { get; }
        public string? SessionKey { get; }
        public Guid Id { get; } = Guid.NewGuid();
        public GameObjectHandler? Handler { get; }
        public string ObjectName { get; }
        public List<DownloadFileTransfer> Downloads { get; }
        public string? OwnerUid { get; }
        public DownloadPriority Priority { get; }
        public long ExpectedStorageBytes { get; set; }
        public AssetProcessingPriority OptimizationPriority
            => Handler is null ? AssetProcessingPriority.Background : AssetProcessingPriority.Foreground;
        public CancellationToken CancellationToken => _cancellationCts.Token;
        public int OwnerIndexTracked;
        public ConcurrentDictionary<string, FileDownloadStatus> Status { get; } = new(StringComparer.Ordinal);
        public DownloadProgressTotals Progress { get; } = new();
        public ConcurrentDictionary<string, DownloadClaim> OwnedDownloads { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> OwnedDownloadExtensions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, DownloadAssetRequest> Assets { get; init; }
            = ReadOnlyDictionary<string, DownloadAssetRequest>.Empty;
        public HashSet<string> Xubc7DerivedDownloadHashes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string GetDownloadClaimKey(string hash)
            => Assets.TryGetValue(hash, out var asset) ? asset.GetClaimKey(hash, Xubc7DerivedDownloadHashes.Contains(hash)) : hash;

        public void RecordFailure(DownloadExecutionFailureKind failureKind)
        {
            var incoming = (int)failureKind;
            while (true)
            {
                var current = Volatile.Read(ref _failureKind);
                if (incoming <= current
                    || Interlocked.CompareExchange(ref _failureKind, incoming, current) == current)
                {
                    return;
                }
            }
        }

        public DownloadExecutionResult CreateResult()
            => new((DownloadExecutionFailureKind)Volatile.Read(ref _failureKind));

        public void Cancel()
        {
            try
            {
                _cancellationCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) == 0)
                _cancellationCts.Dispose();
        }
    }

    internal sealed record SlowDownloadSettings(
        TimeSpan NoProgressTimeout,
        TimeSpan ThroughputWindow,
        long MinBytesPerSecond,
        long MinTrackedBytes);

    public sealed record DirectDownloadDebugSnapshot(
        TimeSpan NoProgressTimeout,
        TimeSpan ThroughputWindow,
        long MinBytesPerSecond,
        long MinTrackedBytes,
        int MinSeedPercent,
        int MaxSeedPercent);

    private sealed record DownloadRequest(
        DownloadSession Session,
        List<FileReplacementData> Replacements,
        CancellationToken CancellationToken,
        bool SkipDownscale,
        bool SkipDecimation,
        TaskCompletionSource<DownloadExecutionResult> Completion);

    private static string? BuildSessionKey(GameObjectHandler? handler, string? ownerUid)
    {
        if (!string.IsNullOrWhiteSpace(ownerUid))
        {
            return "owner:" + ownerUid;
        }

        return handler is null ? null : "handler:" + RuntimeHelpers.GetHashCode(handler);
    }

    internal sealed class DownloadSlotLease : IAsyncDisposable
    {
        private readonly FileTransferOrchestrator _orch;
        private readonly Guid _sessionId;
        private readonly DownloadPriority _priority;
        private bool _acquired;
        internal ShardHealthTracker.TransferReservation? Routing { get; set; }

        public DownloadSlotLease(FileTransferOrchestrator orch, Guid sessionId, DownloadPriority priority)
        {
            _orch = orch;
            _sessionId = sessionId;
            _priority = priority;
        }

        public async ValueTask AcquireAsync(CancellationToken token)
        {
            if (_acquired)
                return;

            await _orch.WaitForDownloadSlotAsync(_sessionId, _priority, token).ConfigureAwait(false);
            _acquired = true;
            Routing?.Resume();
        }

        public void Release()
        {
            if (_acquired)
            {
                _acquired = false;
                Routing?.Pause();
                _orch.ReleaseDownloadSlot();
            }
        }

        public ValueTask DisposeAsync()
        {
            Release();
            Routing?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async ValueTask<DownloadSlotLease> AcquireSlotAsync(DownloadSession session, CancellationToken ct)
    {
        var lease = new DownloadSlotLease(_orchestrator, session.Id, session.Priority);
        await lease.AcquireAsync(ct).ConfigureAwait(false);
        return lease;
    }

    private void SetStatus(DownloadSession session, string key, DownloadStatus status)
    {
        if (status == DownloadStatus.Failed)
        {
            session.RecordFailure(DownloadExecutionFailureKind.Transfer);
        }

        if (session.Status.TryGetValue(key, out var st))
            st.DownloadStatus = status;
    }

    // null clears the current server wait and restores the transfer stage
    private void ReportServerBackoff(
        DownloadSession session,
        string key,
        TimeSpan? wait,
        DownloadStatus resumedStatus = DownloadStatus.Downloading)
    {
        if (!session.Status.TryGetValue(key, out var st))
            return;

        if (wait is { } w)
        {
            st.RetryAtUtc = DateTime.UtcNow + w;
            st.DownloadStatus = DownloadStatus.WaitingForServer;
        }
        else
        {
            st.DownloadStatus = resumedStatus;
            st.RetryAtUtc = null;
        }
    }

    private void TryDeleteDownloadArtifacts(string path)
    {
        _fileDbManager.TryDeleteCacheFile(path);
        _fileDbManager.TryDeleteCacheFile(path + ".etag");
    }

    private void MarkTransferredFiles(DownloadSession session, string key, int files)
    {
        if (session.Status.TryGetValue(key, out var st))
            st.TransferredFiles = files;
    }

    private void BeginProcessing(DownloadSession session, string key)
    {
        if (session.Status.TryGetValue(key, out var status))
            status.BeginProcessing();
    }

    private void MarkFileProcessed(DownloadSession session, string key)
    {
        if (session.Status.TryGetValue(key, out var status))
            status.MarkFileProcessed();
    }

    private SlowDownloadSettings BuildSlowDownloadSettings()
    {
        var threshold = CalculateMinBytesPerSecond(_configService.Current);
        return new SlowDownloadSettings(_noProgressTimeout, _throughputWindow, threshold, _minTrackedFileBytes);
    }

    public static DirectDownloadDebugSnapshot BuildDirectDownloadDebugSnapshot(LightlessConfig config)
    {
        var threshold = CalculateMinBytesPerSecond(config);
        return new DirectDownloadDebugSnapshot(
            _noProgressTimeout,
            _throughputWindow,
            threshold,
            _minTrackedFileBytes,
            _minPullThroughSeedPercent,
            _maxPullThroughSeedPercent);
    }

    private static long CalculateMinBytesPerSecond(LightlessConfig config)
    {
        var threshold = _minBytesPerSecondFloor;
        var limit = config.DownloadSpeedLimitInBytes;
        if (limit > 0)
        {
            long bytes = config.DownloadSpeedType switch
            {
                LightlessConfiguration.Models.DownloadSpeeds.Bps => limit,
                LightlessConfiguration.Models.DownloadSpeeds.KBps => limit * 1024L,
                LightlessConfiguration.Models.DownloadSpeeds.MBps => limit * 1024L * 1024L,
                _ => limit
            };

            threshold = Math.Max(threshold, bytes / 10);
        }

        return threshold;
    }

    private double GetHostScore(string url)
    {
        return _shardHealthTracker.GetHostScore(url);
    }

    private static string SanitizeDirectUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme}://{uri.Host}{port}{uri.AbsolutePath}";
    }

    private string FormatCandidateScores(IReadOnlyList<DownloadRouteCandidate> candidates, int maxItems = 5)
    {
        if (candidates.Count == 0)
            return "none";

        var list = candidates
            .Take(maxItems)
            .Select(c => $"{SanitizeDirectUrl(c.DirectUrl)} (score={GetHostScore(c.DirectUrl):0.##})")
            .ToList();

        if (candidates.Count > maxItems)
            list.Add($"+{candidates.Count - maxItems} more");

        return string.Join(", ", list);
    }

    private void RecordHostFailure(string url, Exception? ex)
    {
        _shardHealthTracker.RecordFailure(url, ex);
    }

    private void RecordDownloadFailure(DownloadSession session, Exception exception)
    {
        if (StorageFailureClassifier.IsDiskFull(exception))
        {
            session.RecordFailure(DownloadExecutionFailureKind.StorageUnavailable);
            _storageCapacity.ReportWriteFailure(session.ExpectedStorageBytes, exception);
            return;
        }

        session.RecordFailure(DownloadExecutionFailureKind.Transfer);
    }

    private static List<DownloadRouteCandidate> BuildCandidates(IReadOnlyList<string> directUrls, string? format = null)
    {
        var candidates = new List<DownloadRouteCandidate>(directUrls.Count);
        if (directUrls.Count == 0) return candidates;
        HashSet<Uri> seen = new(directUrls.Count);
        for (int i = 0; i < directUrls.Count; i++)
        {
            if (GetDirectRequestUri(directUrls[i], format) is { } uri && seen.Add(uri))
                candidates.Add(new DownloadRouteCandidate(uri));
        }

        return candidates;
    }

    private static Uri? GetDirectRequestUri(string? address, string? format)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !LightlessFiles.IsDownloadUri(uri))
            return null;
        if (format is null)
            return uri;

        var expectedQuery = string.Equals(format, LightlessFiles.FileFormatAscf, StringComparison.Ordinal)
            ? "?" + LightlessFiles.FileFormatQueryParameter + "=" + LightlessFiles.FileFormatAscf
            : "?" + LightlessFiles.FileFormatQueryParameter + "=" + LightlessFiles.FileFormatWrappedLz4;
        return string.Equals(uri.Query, expectedQuery, StringComparison.Ordinal) ? uri : LightlessFiles.WithFileFormat(uri, format);
    }

    private static int GetPullThroughSeedPercent(int hasCount, int pullCount)
    {
        if (hasCount <= 0 || pullCount <= 0)
            return 0;

        var total = hasCount + pullCount;
        var ratio = (double)pullCount / total;
        var percent = (int)Math.Round(ratio * _maxPullThroughSeedPercent, MidpointRounding.ToEven);
        return Math.Clamp(percent, _minPullThroughSeedPercent, _maxPullThroughSeedPercent);
    }

    private static void AddAvoidHosts(HashSet<string> avoidHosts, Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(uri.Host))
            avoidHosts.Add(uri.Host);

        if (!string.IsNullOrWhiteSpace(uri.Authority))
            avoidHosts.Add(uri.Authority);
    }

    private static bool ShouldRetryDirectDownloadOnAnotherShard(Exception ex, CancellationToken ct)
        => ShouldRecordShardFailure(ex, ct)
           || ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests } && !ct.IsCancellationRequested;

    internal static bool ShouldRecordDirectDownloadFailure(Exception ex, CancellationToken ct)
        => ex is not OperationCanceledException || !ct.IsCancellationRequested;

    internal static bool ShouldRecordShardFailure(Exception ex, CancellationToken ct)
        => ShouldRecordDirectDownloadFailure(ex, ct)
           && ex is not HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.NotFound }
           && ex is TimeoutException or TaskCanceledException or HttpRequestException or HttpIOException;

    // Log 404/403/429/etc concisely, instead of massive stacktraces
    private static bool IsExpectedDownloadFailure(Exception ex)
        => ex is InvalidDataException or HttpRequestException { StatusCode: not null };

    private void CompleteOwnedDownload(DownloadSession session, string hash, bool success)
    {
        if (session.OwnedDownloads.TryRemove(hash, out var claim))
        {
            if (session.OwnedDownloadExtensions.TryRemove(hash, out var extension))
            {
                _assetReadinessService.MarkReady(hash, extension, success);
            }

            var result = DownloadExecutionResult.Completed;
            if (!success)
            {
                result = session.CreateResult();
                // The file did not complete, but the session may have no recorded failure reason.
                if (result.NoFailureRecorded)
                    result = DownloadExecutionResult.TransferFailed;
            }

            _downloadDeduplicator.Complete(session.GetDownloadClaimKey(hash), claim, result);
            SignalDownloadStateChanged();
        }
    }

    private async Task<HttpResponseMessage> SendQueueRequestAsync(
        DownloadSession session,
        string statusKey,
        Uri uri,
        IEnumerable<DownloadFileTransfer> transfers,
        CancellationToken ct,
        DownloadSlotLease? enqueueSlot = null)
    {
        const int maxAttempts = 5;
        var transferList = transfers as IReadOnlyCollection<DownloadFileTransfer> ?? transfers.ToArray();
        var routeRequest = session.Connection.Capabilities.SupportsAscfDownload
            ? transferList
                .Select(static transfer => new QueuedDownloadFileDto
                {
                    Hash = transfer.Hash,
                    RouteHashes = BuildQueueRouteHashes(transfer)
                })
                .ToList()
            : null;
        var hashRequest = routeRequest == null
            ? transferList.Select(static transfer => transfer.Hash).ToList()
            : null;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (enqueueSlot is not null && attempt > 0)
            {
                SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                await enqueueSlot.AcquireAsync(ct).ConfigureAwait(false);
                SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);
            }

            var response = routeRequest != null
                ? await _orchestrator.SendJsonRequestAsync(session.Connection, HttpMethod.Post, uri, routeRequest, ct, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false)
                : await _orchestrator.SendJsonRequestAsync(session.Connection, HttpMethod.Post, uri, hashRequest!, ct, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                ReportServerBackoff(session, statusKey, null, DownloadStatus.WaitingForQueue);
                return response;
            }

            var wait = DownloadBackoff.ForRetry(
                response.Headers.RetryAfter,
                attempt,
                _retryBaseDelay,
                _retryDelayCap);
            response.Dispose();

            if (attempt + 1 >= maxAttempts)
            {
                throw new HttpRequestException(
                    $"Queue request received {maxAttempts} consecutive 429 responses.",
                    null,
                    HttpStatusCode.TooManyRequests);
            }

            enqueueSlot?.Release();
            ReportServerBackoff(session, statusKey, wait, DownloadStatus.WaitingForQueue);
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Queue retry attempts ended without a response.");
    }

    private static List<string> BuildQueueRouteHashes(DownloadFileTransfer transfer)
    {
        var routeHashes = new List<string>(transfer.QueueRouteHashes.Count + 1);
        AddQueueRouteHash(routeHashes, transfer.Hash);
        foreach (var hash in transfer.QueueRouteHashes)
        {
            AddQueueRouteHash(routeHashes, hash);
        }

        return routeHashes;
    }

    private static void AddQueueRouteHash(List<string> routeHashes, string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        var normalized = hash.ToUpperInvariant();
        if (normalized.Length is not 40 and not 64 || normalized.Any(static c => !Uri.IsHexDigit(c)))
        {
            return;
        }

        if (!routeHashes.Contains(normalized, StringComparer.Ordinal))
        {
            routeHashes.Add(normalized);
        }
    }

    internal async Task<DirectDownloadResumeState> TryPrepareAscfResumeStateAsync(
        string tempFileName,
        long partialLength,
        string expectedHash,
        CancellationToken ct)
    {
        try
        {
            var local = await ClientAscfResumeValidator
                .ValidateLocalAsync(tempFileName, ct)
                .ConfigureAwait(false);
            if (!ClientAscfResumeValidator.MatchesExpectedHash(local, expectedHash))
            {
                TryDeleteDownloadArtifacts(tempFileName);
                return DirectDownloadResumeState.Restart;
            }

            if (local.ResumeOffset != partialLength)
            {
                await TruncateFileAsync(tempFileName, local.ResumeOffset, ct).ConfigureAwait(false);
            }

            return local.Partial.IsComplete
                ? DirectDownloadResumeState.Complete(local.Metadata.EncodedSize)
                : DirectDownloadResumeState.Resume(local.ResumeOffset);
        }
        catch (InvalidDataException ex)
        {
            Logger.LogWarning(ex, "Discarding invalid ASCF partial for {hash}", expectedHash);
            TryDeleteDownloadArtifacts(tempFileName);
            return DirectDownloadResumeState.Restart;
        }
    }

    private static async Task TruncateFileAsync(string path, long length, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.SetLength(length);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal delegate void DownloadDataCallback(Span<byte> data);

    private sealed class QueuedDownloadRetryException(HttpStatusCode status, TimeSpan delay)
        : HttpRequestException("The download server asked the queued request to retry.", null, status)
    {
        public TimeSpan Delay { get; } = delay;
    }

    internal async Task<DownloadTransferResult> DownloadFileThrottled(
        Uri requestUrl,
        string destinationFilename,
        DownloadProgress progress,
        DownloadSlotLease downloadSlot,
        DownloadDataCallback? callback,
        CancellationToken ct,
        FileTransferConnection connection,
        bool authenticate,
        bool allowResume,
        SlowDownloadSettings? slowSettings = null,
        long? resumeFromOverride = null,
        Action<TimeSpan?>? reportServerBackoff = null,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? streamConsumer = null)
    {
        const int maxRetries = 5;
        AdaptiveThrottle throttle = _shardHealthTracker.GetThrottle(requestUrl);
        int retryCount = 0;
        TimeSpan retryDelay = TimeSpan.FromSeconds(2);

        HttpResponseMessage? response = null;
        long resumeFrom = 0;
        bool requestRange = false;
        string? etagPath = null;
        string? resumeEtag = null;
        if (allowResume)
        {
            try
            {
                if (resumeFromOverride is { } preparedResumeFrom)
                {
                    resumeFrom = Math.Max(0, preparedResumeFrom);
                }
                else
                {
                    var fileInfo = new FileInfo(destinationFilename);
                    if (fileInfo.Exists && fileInfo.Length > 0)
                    {
                        resumeFrom = fileInfo.Length;
                    }
                }

                etagPath = destinationFilename + ".etag";
                if (resumeFrom > 0 && File.Exists(etagPath))
                {
                    var savedTag = (await File.ReadAllTextAsync(etagPath, ct).ConfigureAwait(false)).Trim();
                    if (EntityTagHeaderValue.TryParse(savedTag, out var entityTag) && IsWireEntityTag(entityTag))
                        resumeEtag = savedTag;
                }

                requestRange = resumeFrom > 0 && resumeEtag is not null;
                if (!requestRange)
                    resumeFrom = 0;
            }
            catch (IOException)
            {
                resumeFrom = 0;
                requestRange = false;
                resumeEtag = null;
            }
        }

        while (true)
        {
            try
            {
                if (!authenticate && throttle.ShouldReject())
                {
                    downloadSlot.Release();
                    // Self-throttle if there's a decent chance that the server will reject it as 429
                    // ("Decent chance" being calculated by the throttler itself from previous responses)
                    var throttleWait = DownloadBackoff.FullJitter(retryCount, _retryBaseDelay, _retryDelayCap);
                    reportServerBackoff?.Invoke(throttleWait);
                    await Task.Delay(throttleWait, ct).ConfigureAwait(false);
                }
                await downloadSlot.AcquireAsync(ct).ConfigureAwait(false);
                reportServerBackoff?.Invoke(null);

                if (retryCount > 0)
                {
                    Logger.LogDebug("Retry {attempt} - Downloading {requestUrl}", retryCount, requestUrl);
                }
                downloadSlot.Routing ??= _shardHealthTracker.BeginTransfer(requestUrl.ToString(),
                    authenticate ? DownloadRouteKind.Queued : DownloadRouteKind.Cached);
                downloadSlot.Routing.RequestStarted();
                var responseHeadersStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                Action<HttpRequestMessage> configure = request =>
                {
                    request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
                    if (requestRange)
                    {
                        request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
                        request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(resumeEtag!));
                    }
                };
                response = !authenticate
                    ? await _orchestrator.SendDownloadRequestAsync(
                            connection,
                            HttpMethod.Get,
                            requestUrl,
                            ct,
                            HttpCompletionOption.ResponseHeadersRead,
                            configure,
                            allowRetry: false)
                        .ConfigureAwait(false)
                    : await _orchestrator.SendRequestAsync(
                            connection,
                            HttpMethod.Get,
                            requestUrl,
                            ct,
                            HttpCompletionOption.ResponseHeadersRead,
                            configure,
                            allowRetry: false)
                    .ConfigureAwait(false);
                OperationTimingProfile.Current?.RecordElapsed(
                    "download.http_response_headers",
                    responseHeadersStarted);

                var wasRateLimited = response.StatusCode == HttpStatusCode.TooManyRequests;
                if (!authenticate)
                    throttle.RecordResponse(wasRateLimited);
                if (authenticate
                    && response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    && DownloadBackoff.RetryAfter(response.Headers.RetryAfter, _retryDelayCap) is { } queueDelay)
                    throw new QueuedDownloadRetryException(response.StatusCode, DownloadBackoff.JitteredFloor(queueDelay, _retryDelayCap));

                if (wasRateLimited)
                {
                    if (!authenticate && DownloadBackoff.OriginRetryAfter(response, _retryBaseDelay, _retryDelayCap) is { } delay)
                    {
                        downloadSlot.Routing.RecordBackoff(delay);
                        ct.ThrowIfCancellationRequested();
                        if (downloadSlot.Routing.CanRetryOnAnotherShard)
                            throw new HttpRequestException("Download origin is at capacity.", null, HttpStatusCode.TooManyRequests);
                    }
                    var wait = DownloadBackoff.ForRetry(
                        response.Headers.RetryAfter,
                        retryCount,
                        _retryBaseDelay,
                        _retryDelayCap);
                    response.Dispose();
                    response = null;
                    retryCount++;
                    Logger.LogDebug("429 for {url}; backing off {ms}ms (attempt {n})",
                        SanitizeDirectUrl(requestUrl.ToString()), wait.TotalMilliseconds, retryCount);
                    if (retryCount >= maxRetries || ct.IsCancellationRequested)
                        throw new HttpRequestException($"429 retries exhausted: {requestUrl}", null, HttpStatusCode.TooManyRequests);
                    downloadSlot.Release();
                    reportServerBackoff?.Invoke(wait);
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                if (response.Headers.TryGetValues("cf-cache-status", out var cfValues))
                    _sessionStats.RecordCfCacheStatus(cfValues.FirstOrDefault());
                ValidateDownloadResponse(response, requestRange ? resumeFrom : 0, requestRange ? resumeEtag : null);
                if (requestRange && response.StatusCode == HttpStatusCode.OK)
                {
                    Logger.LogDebug("Resume ignored for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
                    resumeFrom = 0;
                    requestRange = false;
                }
                downloadSlot.Routing.HeadersReceived();
                break;
            }
            catch (HttpRequestException ex) when (requestRange && ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                downloadSlot.Release();
                response?.Dispose();
                response = null;
                retryCount = 0;
                resumeFrom = 0;
                requestRange = false;
                Logger.LogDebug("Resume range not satisfiable for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
                continue;
            }
            catch (Exception ex) when (ex is HttpRequestException request && (request.InnerException is TimeoutException || request.StatusCode is null)
                || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                downloadSlot.Release();
                response?.Dispose();
                ct.ThrowIfCancellationRequested();
                if (downloadSlot.Routing?.CanRetryOnAnotherOrigin == true
                    || !authenticate && connection.GetDownloadFallback(requestUrl, ex, ct) is not null) throw;
                retryCount++;

                Logger.LogWarning(ex, "Download request failed for {requestUrl}. Attempt {attempt} of {maxRetries}", requestUrl, retryCount, maxRetries);

                if (retryCount >= maxRetries || ct.IsCancellationRequested)
                {
                    Logger.LogError("Max retries reached or cancelled. Failing download for {requestUrl}", requestUrl);
                    throw;
                }

                var wait = retryCount == 1 && FileTransferOrchestrator.IsTransientNetworkException(ex)
                    ? TimeSpan.FromMilliseconds(200)
                    : retryDelay;
                reportServerBackoff?.Invoke(wait);
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                response?.Dispose();
                throw;
            }
            catch (HttpRequestException ex)
            {
                response?.Dispose();
                Logger.LogWarning("Error during download of {requestUrl}, HttpStatusCode: {code}", requestUrl, ex.StatusCode);

                throw;
            }
        }

        progress.BeginAttempt(resumeFrom, GetResponseTotalBytes(response!, resumeFrom));
        var expectedBodyLength = response!.StatusCode == HttpStatusCode.PartialContent
            ? response.Content.Headers.ContentRange!.Length - resumeFrom
            : response.Content.Headers.ContentLength;

        const int bufferSize = 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        ThrottledStream? stream = null;
        ProgressiveDownloadPipeline? downloadPipeline = null;

        try
        {
            if (allowResume && !requestRange && etagPath is not null)
                File.Delete(etagPath);

            var fileStream = new FileStream(
                destinationFilename,
                requestRange ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                streamConsumer is null ? FileShare.None : FileShare.Read,
                bufferSize: 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await using (fileStream.ConfigureAwait(false))
            {
                if (allowResume && !requestRange && etagPath is not null && IsWireEntityTag(response!.Headers.ETag))
                    await File.WriteAllTextAsync(etagPath, response.Headers.ETag!.ToString(), ct).ConfigureAwait(false);

                var limit = _orchestrator.DownloadLimitPerSlot();
                stream = new ThrottledStream(await response!.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), limit);
                _activeDownloadStreams.TryAdd(stream, 0);

                if (streamConsumer is not null)
                {
                    downloadPipeline = new ProgressiveDownloadPipeline(
                        destinationFilename,
                        requestRange ? resumeFrom : 0,
                        streamConsumer,
                        _downloadDecodeLimiter.AcquireContextAsync,
                        ct);
                }

                var transferToken = downloadPipeline?.TransferToken ?? ct;
                var noProgressTimeout = slowSettings?.NoProgressTimeout ?? TimeSpan.Zero;
                var readCts = CancellationTokenSource.CreateLinkedTokenSource(transferToken);
                long bytesTransferred = 0;
                var transferStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var bufferedBytes = 0;

                try
                {
                    while (true)
                    {
                        transferToken.ThrowIfCancellationRequested();

                        if (noProgressTimeout > TimeSpan.Zero)
                            readCts.CancelAfter(noProgressTimeout);

                        int bytesRead;
                        try
                        {
                            var readOffset = bufferedBytes;
                            var read = stream.ReadAsync(buffer.AsMemory(readOffset, bufferSize - readOffset), readCts.Token);
                            if (readOffset > 0 && !read.IsCompleted)
                            {
                                bufferedBytes = 0;
                                try
                                {
                                    await fileStream.WriteAsync(buffer.AsMemory(0, readOffset), transferToken).ConfigureAwait(false);
                                    downloadPipeline?.Publish(fileStream.Position);
                                }
                                catch
                                {
                                    await CancelPendingReadAsync(readCts, read).ConfigureAwait(false);
                                    throw;
                                }
                                bytesRead = await read.ConfigureAwait(false);
                                buffer.AsSpan(readOffset, bytesRead).CopyTo(buffer);
                            }
                            else
                            {
                                bytesRead = await read.ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException ex) when (noProgressTimeout > TimeSpan.Zero && !transferToken.IsCancellationRequested)
                        {
                            throw new TimeoutException($"Download stalled for {noProgressTimeout}.", ex);
                        }
                        finally
                        {
                            if (noProgressTimeout > TimeSpan.Zero && !readCts.IsCancellationRequested)
                                readCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        }

                        if (bytesRead == 0)
                            break;

                        if (readCts.IsCancellationRequested && !transferToken.IsCancellationRequested)
                        {
                            readCts.Dispose();
                            readCts = CancellationTokenSource.CreateLinkedTokenSource(transferToken);
                        }

                        if (expectedBodyLength is { } expectedLength && bytesTransferred > expectedLength - bytesRead)
                            throw new HttpRequestException(HttpRequestError.InvalidResponse, "Download body exceeded its declared length.");

                        callback?.Invoke(buffer.AsSpan(bufferedBytes, bytesRead));
                        bufferedBytes += bytesRead;
                        if (bufferedBytes == bufferSize)
                        {
                            var writeLength = bufferedBytes;
                            bufferedBytes = 0;
                            await fileStream.WriteAsync(buffer.AsMemory(0, writeLength), transferToken).ConfigureAwait(false);
                            downloadPipeline?.Publish(fileStream.Position);
                        }

                        bytesTransferred += bytesRead;
                        progress.Report(bytesRead);
                    }
                }
                finally
                {
                    readCts.Dispose();

                    if (bufferedBytes > 0 && !transferToken.IsCancellationRequested)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, bufferedBytes), transferToken).ConfigureAwait(false);
                        downloadPipeline?.Publish(fileStream.Position);
                    }
                }

                if (expectedBodyLength is { } bodyLength && bytesTransferred != bodyLength)
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "Download body ended before its declared length.");

                await fileStream.FlushAsync(transferToken).ConfigureAwait(false);
                progress.CompleteAttempt(fileStream.Position);
                var bodyDuration = System.Diagnostics.Stopwatch.GetElapsedTime(transferStarted);
                OperationTimingProfile.Current?.RecordElapsed("download.http_body", transferStarted);
                downloadSlot.Routing?.Complete(bytesTransferred, bodyDuration, stream.WasBandwidthLimited);
                var metrics = new DownloadTransferMetrics(
                    bytesTransferred,
                    bodyDuration,
                    stream.WasBandwidthLimited);
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    var rate = bodyDuration.TotalSeconds > 0 ? bytesTransferred / bodyDuration.TotalSeconds : 0;
                    var finalLimit = stream.BandwidthLimit;
                    Logger.LogDebug(
                        "HTTP transfer complete: {url} => {destination}, wireBytes={bytes}, resumedFrom={offset}, " +
                        "elapsedMs={elapsedMs:0.###}, bytesPerSecond={rate:0}, initialLimitBytesPerSecond={initialLimit}, " +
                        "finalLimitBytesPerSecond={finalLimit}, bandwidthLimited={bandwidthLimited}",
                        requestUrl.ToString(), destinationFilename, bytesTransferred, resumeFrom,
                        bodyDuration.TotalMilliseconds, rate, limit,
                        finalLimit == ThrottledStream.Infinite ? 0 : finalLimit,
                        stream.WasBandwidthLimited);
                }
                var completion = downloadPipeline is null
                    ? Task.CompletedTask
                    : downloadPipeline.CompleteAsync();
                return new DownloadTransferResult(metrics, completion);
            }
        }
        catch (Exception ex)
        {
            try
            {
                if (downloadPipeline is not null)
                    await downloadPipeline.AbortAsync(ex).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    var preservePartial = allowResume && ShouldPreservePartialDownload(ex, ct);

                    if (preservePartial)
                    {
                        Logger.LogDebug("Preserving partial download for {url} after failure ({type})", SanitizeDirectUrl(requestUrl.ToString()), ex.GetType().Name);
                    }

                    if (!preservePartial && !string.IsNullOrEmpty(destinationFilename))
                        TryDeleteDownloadArtifacts(destinationFilename);
                }
                catch
                {
                    // ignore
                }
            }

            throw;
        }
        finally
        {
            try
            {
                progress.Flush();
                if (stream != null)
                {
                    _activeDownloadStreams.TryRemove(stream, out _);
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                response?.Dispose();
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static async Task CancelPendingReadAsync(CancellationTokenSource readCancellation, ValueTask<int> pendingRead)
    {
        try
        {
            try { await readCancellation.CancelAsync().ConfigureAwait(false); }
            finally { await pendingRead.ConfigureAwait(false); }
        }
        catch
        {
            // Preserve the write failure after the pending read releases the pooled buffer.
        }
    }

    internal static bool IsWireEntityTag(EntityTagHeaderValue? entityTag)
    {
        var tag = entityTag?.Tag;
        return entityTag is { IsWeak: false }
            && tag is { Length: 78 }
            && tag.StartsWith("\"wire-blake3-", StringComparison.Ordinal)
            && tag[^1] == '"'
            && tag.AsSpan(13, 64).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    }

    internal static bool ShouldPreservePartialDownload(Exception exception, CancellationToken token)
        => !token.IsCancellationRequested
            && exception is TimeoutException or OperationCanceledException or HttpRequestException or IOException;

    private static void ValidateDownloadResponse(HttpResponseMessage response, long offset, string? savedTag)
    {
        var headers = response.Content.Headers;
        var valid = headers.ContentEncoding.Count <= 1
            && headers.ContentEncoding.All(value => string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, LightlessFiles.FileFormatAscf, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, LightlessFiles.FileFormatWrappedLz4, StringComparison.OrdinalIgnoreCase));
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = headers.ContentRange;
            valid = valid
                && offset > 0
                && savedTag is not null
                && IsWireEntityTag(response.Headers.ETag)
                && string.Equals(savedTag, response.Headers.ETag!.ToString(), StringComparison.Ordinal)
                && range is { HasRange: true, HasLength: true }
                && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                && range.From == offset
                && range.Length > offset
                && range.To == range.Length - 1
                && (!headers.ContentLength.HasValue || headers.ContentLength == range.Length - offset)
                && !string.Equals(headers.ContentType?.MediaType, "multipart/byteranges", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            valid = valid && response.StatusCode == HttpStatusCode.OK && headers.ContentRange is null;
        }

        if (!valid)
            throw new HttpRequestException("Download response does not match the requested representation and byte range.", null, response.StatusCode);
    }

    internal static long? GetResponseTotalBytes(HttpResponseMessage response, long resumeFrom)
    {
        var rangedLength = response.Content.Headers.ContentRange?.Length;
        if (rangedLength is > 0)
            return rangedLength.Value;

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is not > 0)
            return null;

        return response.StatusCode == HttpStatusCode.PartialContent
            ? checked(resumeFrom + contentLength.Value)
            : contentLength.Value;
    }

    private Task StartCompletedDownloadConsumer(
        string path,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? consumer,
        CancellationToken token)
    {
        return consumer is null
            ? Task.CompletedTask
            : ConsumeCompletedDownloadAsync(path, consumer, token);
    }

    private async Task ConsumeCompletedDownloadAsync(
        string path,
        Func<ProgressiveFileReadStream, CancellationToken, Task> consumer,
        CancellationToken token)
    {
        var pipeline = new ProgressiveDownloadPipeline(path, new FileInfo(path).Length,
            consumer, _downloadDecodeLimiter.AcquireContextAsync, token);
        await pipeline.CompleteAsync().ConfigureAwait(false);
    }

    private async Task WaitForDownloadReady(
        DownloadSession session,
        string statusKey,
        List<DownloadFileTransfer> downloadFileTransfer,
        Guid requestId,
        CancellationToken downloadCt)
    {
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(downloadCt);
        waitCancellation.CancelAfter(_queueReadyTimeout);
        var readySignal = _orchestrator.WaitForDownloadReadyAsync(requestId, waitCancellation.Token);
        Task fallback = Task.CompletedTask;
        var ready = false;
        try
        {
            if (!readySignal.IsCompletedSuccessfully)
            {
                fallback = PollQueueAsync();
                Task completed = await Task.WhenAny(readySignal, fallback).ConfigureAwait(false);
                await completed.ConfigureAwait(false);
            }
            downloadCt.ThrowIfCancellationRequested();
            ready = true;
        }
        catch (OperationCanceledException ex) when (!downloadCt.IsCancellationRequested && waitCancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"Queue readiness timed out after {_queueReadyTimeout} for request {requestId}.", ex);
        }
        finally
        {
            await waitCancellation.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(readySignal, fallback).ConfigureAwait(false); }
            catch (Exception) { } // Observe both operations before releasing the request.
            _orchestrator.ClearDownloadRequest(requestId);

            if (!ready)
            {
                // Tell the server we've given up
                _ = TryCancelQueueRequestAsync(session, downloadFileTransfer, requestId);
            }
        }

        async Task PollQueueAsync()
        {
            Uri checkUri = LightlessFiles.WithFileFormat(
                LightlessFiles.RequestCheckQueueFullPath(downloadFileTransfer[0].DownloadUri, requestId),
                FileTransferOrchestrator.GetDownloadFormat(session.Connection));
            while (true)
            {
                await Task.Delay(_queueReadyFallbackPollInterval, waitCancellation.Token).ConfigureAwait(false);
                JsonElement state;
                try
                {
                    using var response = await SendQueueRequestAsync(session, statusKey, checkUri,
                        downloadFileTransfer, waitCancellation.Token).ConfigureAwait(false);
                    state = await ReadJsonResponseAsync<JsonElement>(response, "Queue readiness", waitCancellation.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!waitCancellation.IsCancellationRequested && IsTransientQueueCheckFailure(ex))
                {
                    Logger.LogDebug(ex, "Temporary failure checking download queue request {requestId}", requestId);
                    continue;
                }

                if (state.ValueKind == JsonValueKind.True
                    || state.ValueKind == JsonValueKind.Object && state.Deserialize<RequestQueueStateDto>(_httpJsonOptions)?.Ready == true)
                    return;
                if (state.ValueKind is not (JsonValueKind.False or JsonValueKind.Object))
                    throw new JsonException("Queue readiness returned an invalid state.");
            }
        }
    }

    private static bool IsTransientQueueCheckFailure(Exception exception)
        => exception is TimeoutException or HttpIOException
            || exception is HttpRequestException http && (http.StatusCode is null or HttpStatusCode.RequestTimeout
                or HttpStatusCode.TooManyRequests || (int?)http.StatusCode is >= 500 and < 600);

    private async Task TryCancelQueueRequestAsync(
        DownloadSession session,
        List<DownloadFileTransfer> downloadFileTransfer,
        Guid requestId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var resp = await _orchestrator.SendRequestAsync(
                session.Connection,
                HttpMethod.Get,
                LightlessFiles.RequestCancelFullPath(downloadFileTransfer[0].DownloadUri, requestId),
                cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Best-effort cancel of queue request {requestId} failed", requestId);
        }
    }

    private async Task<DownloadConsumerCompletion> DownloadQueuedBlockFileAsync(
        DownloadSession session,
        string statusKey,
        List<DownloadFileTransfer> transfers,
        string tempPath,
        DownloadProgress progress,
        Func<ProgressiveFileReadStream, CancellationToken, Task> streamConsumer,
        CancellationToken ct)
    {
        const int maxQueueGetAttempts = 2;
        Uri queueOrigin = transfers[0].DownloadUri;
        string format = FileTransferOrchestrator.GetDownloadFormat(session.Connection);
        Uri enqueueUri = LightlessFiles.RequestEnqueueFullPath(queueOrigin, format);
        TimeSpan? retryDelay = null;
        for (var attempt = 1; attempt <= maxQueueGetAttempts; attempt++)
        {
            if (retryDelay is { } wait)
            {
                ReportServerBackoff(session, statusKey, wait);
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }

            SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
            await using var downloadSlot = await AcquireSlotAsync(session, ct).ConfigureAwait(false);
            SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);

            Guid requestId;
            using (OperationTimingProfile.MeasureCurrent("download.batch.queue_request"))
            {
                using var response = await SendQueueRequestAsync(session, statusKey, enqueueUri, transfers, ct, downloadSlot)
                    .ConfigureAwait(false);
                requestId = await ReadRequestIdResponseAsync(response, transfers.Count, ct).ConfigureAwait(false);
            }

            Logger.LogDebug("Queued download {requestId} on {uri} for {count} files", requestId, queueOrigin, transfers.Count);
            await WaitForDownloadReady(session, statusKey, transfers, requestId, ct).ConfigureAwait(false);

            SetStatus(session, statusKey, DownloadStatus.Downloading);
            Uri requestUrl = LightlessFiles.CacheGetFullPath(queueOrigin, requestId, format);
            try
            {
                var transfer = await DownloadFileThrottled(
                        requestUrl,
                        tempPath,
                        progress,
                        downloadSlot,
                        MungeBuffer,
                        ct,
                        connection: session.Connection,
                        authenticate: true,
                        allowResume: false,
                        slowSettings: BuildSlowDownloadSettings(),
                        reportServerBackoff: wait => ReportServerBackoff(session, statusKey, wait),
                        streamConsumer: streamConsumer)
                    .ConfigureAwait(false);
                return new DownloadConsumerCompletion(transfer.ConsumerCompletion);
            }
            catch (HttpRequestException ex) when (attempt < maxQueueGetAttempts
                && (ex.StatusCode == HttpStatusCode.BadRequest || ex is QueuedDownloadRetryException))
            {
                retryDelay = (ex as QueuedDownloadRetryException)?.Delay;
                progress.BeginAttempt(0);
                Logger.LogInformation(
                    ex,
                    "Queued download request {requestId} for {count} files could not start; requesting a new queue slot.",
                    requestId,
                    transfers.Count);
            }
        }

        throw new InvalidOperationException("Queued download attempts ended without a result.");
    }

    private async Task DecompressBlockStreamAsync(
        DownloadSession session,
        string downloadStatusKey,
        ProgressiveFileReadStream fileBlockStream,
        TextureDownloadOptimizationSession textureOptimization,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel,
        EncodedFileFormat encodedFormat,
        CancellationToken ct,
        bool skipDecimation)
    {
        using var decompressProfile = OperationTimingProfile.MeasureCurrent("download.batch.decompress");
        BeginProcessing(session, downloadStatusKey);
        var failed = false;

        try
        {
            var blockReader = new QueuedBlockStreamReader(fileBlockStream, QueuedBlockStreamReader.XorMask);
            while (await blockReader.ReadNextAsync(ct).ConfigureAwait(false) is { } header)
            {
                var (fileHash, fileLengthBytes) = header;
                var payloadStart = blockReader.Position;

                try
                {
                    if (!session.OwnedDownloads.ContainsKey(fileHash))
                    {
                        await blockReader.DrainEntryAsync(payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (!session.Assets.TryGetValue(fileHash, out var repl))
                    {
                        failed = true;
                        Logger.LogWarning("{dlName}: No replacement mapping for {fileHash}", downloadLabel, fileHash);
                        CompleteOwnedDownload(session, fileHash, false);
                        await blockReader.DrainEntryAsync(payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                        continue;
                    }

                    var filePath = _fileDbManager.GetCacheFilePath(fileHash, repl.Extension);
                    Logger.LogTrace("{dlName}: Decompressing {file}:{len} => {dest}", downloadLabel, fileHash, fileLengthBytes, filePath);

                    var persisted = await DecodeAndPersistQueuedBlockEntryAsync(
                        session,
                        fileHash,
                        blockReader,
                        fileLengthBytes,
                        filePath,
                        repl,
                        textureOptimization,
                        rawSizeLookup,
                        downloadLabel,
                        encodedFormat,
                        new DownloadAscfDecodeScheduler(fileBlockStream, payloadStart, _downloadDecodeLimiter),
                        ct,
                        skipDecimation).ConfigureAwait(false);
                    if (persisted)
                        CompleteOwnedDownload(session, fileHash, true);
                    else
                    {
                        failed = true;
                        CompleteOwnedDownload(session, fileHash, false);
                    }
                }
                catch (EndOfStreamException)
                {
                    failed = true;
                    Logger.LogWarning("{dlName}: Failure to extract file {fileHash}, stream ended prematurely", downloadLabel, fileHash);
                    CompleteOwnedDownload(session, fileHash, false);
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failed = true;
                    RecordDownloadFailure(session, e);
                    await TryDrainBlockEntryAsync(blockReader, payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                    Logger.LogWarning(e, "{dlName}: Error during decompression", downloadLabel);
                    CompleteOwnedDownload(session, fileHash, false);
                }
                finally
                {
                    MarkFileProcessed(session, downloadStatusKey);
                }
            }
        }
        catch (EndOfStreamException)
        {
            failed = true;
            Logger.LogDebug("{dlName}: Failure to extract file header data, stream ended", downloadLabel);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(session, downloadStatusKey, DownloadStatus.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            failed = true;
            RecordDownloadFailure(session, ex);
            Logger.LogError(ex, "{dlName}: Error during block file read", downloadLabel);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                if (session.Status.TryGetValue(downloadStatusKey, out var status)
                    && status.ProcessedFiles < status.TotalFiles)
                {
                    failed = true;
                }

                SetStatus(session, downloadStatusKey, failed ? DownloadStatus.Failed : DownloadStatus.Completed);
            }
        }
    }

    private async Task<bool> DecodeAndPersistQueuedBlockEntryAsync(
        DownloadSession session,
        string fileHash,
        Stream fileBlockStream,
        long fileLengthBytes,
        string filePath,
        DownloadAssetRequest replacement,
        TextureDownloadOptimizationSession textureOptimization,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel,
        EncodedFileFormat encodedFormat,
        IAscfStreamDecodeScheduler scheduler,
        CancellationToken ct,
        bool skipDecimation)
    {
        var stagingPath = CreateCacheStagingPath(fileHash);
        await using var compression = encodedFormat == EncodedFileFormat.Ascf
            ? textureOptimization.TryBeginDownload(fileHash, ct) : null;
        try
        {
            ClientAscfCodec.DecodedFile decoded;
            using (OperationTimingProfile.MeasureCurrent("download.batch.decode_file"))
            {
                decoded = await ClientAscfCodec
                    .DecodeBlockPayloadToFileAsync(
                        fileBlockStream,
                        fileLengthBytes,
                        stagingPath,
                        fileHash,
                        MungeBuffer,
                        encodedFormat,
                        scheduler,
                        ct,
                        compression is null ? null : compression.WriteAsync)
                    .ConfigureAwait(false);
            }

            if (!ValidateQueuedDecodedSize(fileHash, decoded.RawSize, rawSizeLookup, downloadLabel))
            {
                return false;
            }

            if (compression is not null)
                await compression.PrepareAsync(stagingPath, ct).ConfigureAwait(false);

            return await PersistFileToStorageAsync(
                session,
                fileHash,
                stagingPath,
                filePath,
                replacement,
                textureOptimization,
                skipDecimation,
                ct,
                decoded,
                compression).ConfigureAwait(false);
        }
        finally
        {
            _fileDbManager.TryDeleteCacheFile(stagingPath);
        }
    }

    private bool ValidateQueuedDecodedSize(
        string fileHash,
        long actualRawSize,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel)
    {
        if (!rawSizeLookup.TryGetValue(fileHash, out var expectedRawSize)
            || expectedRawSize <= 0
            || actualRawSize == expectedRawSize)
        {
            return true;
        }

        Logger.LogWarning(
            "{dlName}: Decompressed size mismatch for {fileHash} (expected {expected}, got {actual})",
            downloadLabel,
            fileHash,
            expectedRawSize,
            actualRawSize);
        return false;
    }

    private static async Task TryDrainBlockEntryAsync(
        QueuedBlockStreamReader stream,
        long payloadStart,
        long payloadLength,
        CancellationToken token)
    {
        try
        {
            await stream.DrainEntryAsync(payloadStart, payloadLength, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // keep the original extraction error
        }
    }

    internal Task<DownloadPreparationResult> PrepareDownloadsAsync(
        GameObjectHandler? gameObjectHandler,
        IReadOnlyList<FileReplacementData> fileReplacement,
        IReadOnlyDictionary<string, DownloadFileTransfer> knownTransfersByHash,
        CancellationToken ct,
        string? ownerUid = null,
        bool allowTextureDownscale = true,
        Func<string, bool>? requiresOriginal = null)
    {
        long observedStateVersion = GetDownloadStateVersion();
        var assets = BuildAssetPlan(fileReplacement, allowTextureDownscale, requiresOriginal, ct);
        return PrepareAssetPlanAsync(observedStateVersion, gameObjectHandler, assets, knownTransfersByHash, ct, ownerUid);
    }

    private async Task<DownloadPreparationResult> PrepareAssetPlanAsync(long observedStateVersion, GameObjectHandler? gameObjectHandler,
        Dictionary<string, DownloadAssetRequest> assets, IReadOnlyDictionary<string, DownloadFileTransfer> knownTransfersByHash,
        CancellationToken ct, string? ownerUid)
    {
        if (IsBlacklisted(ownerUid))
        {
            Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", ownerUid);
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.WaitForStateChange,
                DownloadPreparationWaitReason.MetadataUnavailable,
                [],
                [],
                observedStateVersion,
                null);
        }

        var objectName = gameObjectHandler?.Name ?? "Unknown";
        var hashes = assets.Keys;
        if (hashes.Count == 0)
        {
            Logger.LogDebug("{dlName}: No valid hashes to download", objectName);
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ResolvePending,
                DownloadPreparationWaitReason.None,
                [],
                [],
                observedStateVersion,
                null);
        }

        FileTransferConnection connection = _orchestrator.GetConnection();
        Dictionary<string, DownloadFileTransfer> transfers = new(hashes.Count, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, DownloadFileTransfer> fetchedTransfers = new(StringComparer.OrdinalIgnoreCase);
        List<string> missingHashes = new(hashes.Count);
        var shouldResolvePending = false;
        var ownerTransferHits = 0;

        using (LightlessProfiler.Measure(ProfileZone.DownloadCacheLookup))
        {
            foreach (var hash in hashes)
            {
                if (knownTransfersByHash.TryGetValue(hash, out var knownTransfer))
                {
                    transfers[hash] = knownTransfer;
                }
            }

            ownerTransferHits = AddKnownTransfersForOwner(ownerUid, hashes, transfers);
            if (ownerTransferHits > 0)
            {
                Interlocked.Add(ref _ownerTransferReuseHits, ownerTransferHits);
            }

            foreach (var hash in hashes)
            {
                if (transfers.ContainsKey(hash))
                {
                    continue;
                }

                missingHashes.Add(hash);
            }
        }

        if (missingHashes.Count > 0)
        {
            var metadata = await CollectDownloadMetadataAsync(connection, missingHashes,
                ShouldRequestXubc7DerivedMetadata(connection) ? assets : null, ct)
                .ConfigureAwait(false);
            if (metadata.AddedForbidden)
            {
                shouldResolvePending = true;
            }

            foreach (var (hash, transfer) in metadata.TransfersByHash)
            {
                transfers[hash] = transfer;
                fetchedTransfers[hash] = transfer;
            }
        }

        if (ownerTransferHits > 0 && Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug(
                "{dlName}: Reused {OwnerTransferHits} transfer descriptors from active owner download state.",
                objectName,
                ownerTransferHits);
        }

        if (transfers.Count > 0)
        {
            if (ownerTransferHits == transfers.Count
                && fetchedTransfers.Count == 0
                && IsDownloadingFor(ownerUid))
            {
                return new DownloadPreparationResult(
                    DownloadPreparationDisposition.WaitForStateChange,
                    DownloadPreparationWaitReason.DownloadInProgress,
                    [],
                    [],
                    observedStateVersion,
                    connection);
            }

            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ExecuteTransfers,
                DownloadPreparationWaitReason.None,
                [.. transfers.Values],
                [.. fetchedTransfers.Values],
                observedStateVersion,
                connection)
            {
                Assets = assets,
            };
        }

        if (shouldResolvePending)
        {
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ResolvePending,
                DownloadPreparationWaitReason.None,
                [],
                [.. fetchedTransfers.Values],
                observedStateVersion,
                connection);
        }

        var waitReason = IsDownloadingFor(ownerUid)
            ? DownloadPreparationWaitReason.DownloadInProgress
            : DownloadPreparationWaitReason.MetadataUnavailable;

        return new DownloadPreparationResult(
            DownloadPreparationDisposition.WaitForStateChange,
            waitReason,
            [],
            [.. fetchedTransfers.Values],
            observedStateVersion,
            connection);
    }

    private async Task<(Dictionary<string, DownloadFileTransfer> TransfersByHash, bool AddedForbidden)> CollectDownloadMetadataAsync(
        FileTransferConnection connection,
        IReadOnlyList<string> missingHashes,
        IReadOnlyDictionary<string, DownloadAssetRequest>? assets,
        CancellationToken ct)
    {
        if (missingHashes.Count == 0)
        {
            return (new Dictionary<string, DownloadFileTransfer>(StringComparer.OrdinalIgnoreCase), false);
        }

        Dictionary<string, DownloadFileTransfer> transfers = new(missingHashes.Count, StringComparer.OrdinalIgnoreCase);
        string? preferredRegion = connection.Session.Server.PreferredDownloadRegionId;
        List<(string Hash, DownloadMetadataCache.Request Request)> ownedHashes = [];
        List<(string Hash, DownloadMetadataCache.Request Request)> ownedDerivedHashes = [];
        List<Task<DownloadMetadata?>> joinedRequests = [];
        var addedForbidden = false;
        var cacheHits = 0;
        var joinedCount = 0;
        var fetchedCount = 0;

        HashSet<string> uniqueMissingHashes = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var hash in missingHashes)
            {
                if (string.IsNullOrWhiteSpace(hash) || !uniqueMissingHashes.Add(hash))
                {
                    continue;
                }

                var requestDerivedMetadata = assets is not null && assets.TryGetValue(hash, out var asset) && asset.CanUseXubc7;
                DownloadMetadataCache.Key metadataCacheKey = new(hash, connection.Id,
                    requestDerivedMetadata ? GetXubc7DerivedProfile(connection) : null);

                var lookup = _downloadMetadata.GetOrCreate(metadataCacheKey, preferredRegion);
                if (lookup.Metadata is { } cachedMetadata)
                {
                    cacheHits++;
                    ConsumeDownloadMetadata(connection, cachedMetadata, transfers, ref addedForbidden);
                    continue;
                }

                if (lookup.OwnedRequest is { } request)
                {
                    if (requestDerivedMetadata)
                    {
                        ownedDerivedHashes.Add((hash, request));
                    }
                    else
                    {
                        ownedHashes.Add((hash, request));
                    }
                    continue;
                }

                joinedCount++;
                joinedRequests.Add(lookup.SharedCompletion!);
            }

            if (ownedHashes.Count > 0 || ownedDerivedHashes.Count > 0)
            {
                List<DownloadMetadata> fetchedMetadata = await FetchOwnedDownloadMetadataAsync(
                        connection, ownedHashes, ownedDerivedHashes, ct)
                    .ConfigureAwait(false);
                fetchedCount = fetchedMetadata.Count;
                foreach (DownloadMetadata metadata in fetchedMetadata)
                    ConsumeDownloadMetadata(connection, metadata, transfers, ref addedForbidden);
            }
        }
        finally
        {
            foreach (var (_, request) in ownedHashes)
                request.Dispose();
            foreach (var (_, request) in ownedDerivedHashes)
                request.Dispose();
        }

        if (joinedRequests.Count > 0)
        {
            var joinedMetadata = await Task.WhenAll(joinedRequests).WaitAsync(ct).ConfigureAwait(false);
            foreach (var metadata in joinedMetadata)
            {
                ConsumeDownloadMetadata(connection, metadata, transfers, ref addedForbidden);
            }
        }

        if (cacheHits > 0)
        {
            Interlocked.Add(ref _metadataCacheHits, cacheHits);
        }

        if (joinedCount > 0)
        {
            Interlocked.Add(ref _metadataJoinedRequests, joinedCount);
        }

        if (fetchedCount > 0)
        {
            Interlocked.Add(ref _metadataFetchedRequests, fetchedCount);
        }

        if ((cacheHits > 0 || joinedCount > 0 || fetchedCount > 0) && Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug(
                "Download metadata summary: cacheHits={CacheHits}, joined={Joined}, fetched={Fetched}, requested={Requested}",
                cacheHits,
                joinedCount,
                fetchedCount,
                missingHashes.Count);
        }

        if (addedForbidden)
        {
            SignalDownloadStateChanged();
        }

        return (transfers, addedForbidden);
    }

    private async Task<List<DownloadMetadata>> FetchOwnedDownloadMetadataAsync(
        FileTransferConnection connection,
        List<(string Hash, DownloadMetadataCache.Request Request)> ownedHashes,
        List<(string Hash, DownloadMetadataCache.Request Request)> ownedDerivedHashes,
        CancellationToken ct)
    {
        if (ownedHashes.Count == 0)
            return await FetchOwnedDownloadMetadataBatchAsync(connection, ownedDerivedHashes, true, ct).ConfigureAwait(false);
        if (ownedDerivedHashes.Count == 0)
            return await FetchOwnedDownloadMetadataBatchAsync(connection, ownedHashes, false, ct).ConfigureAwait(false);

        using CancellationTokenSource fetchCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<List<DownloadMetadata>> regular = FetchOwnedDownloadMetadataBatchAsync(connection, ownedHashes, false, fetchCancellation.Token);
        Task<List<DownloadMetadata>> derived = FetchOwnedDownloadMetadataBatchAsync(connection, ownedDerivedHashes, true, fetchCancellation.Token);
        Task<List<DownloadMetadata>[]> completion = Task.WhenAll(regular, derived);
        try
        {
            Task<List<DownloadMetadata>> first = await Task.WhenAny(regular, derived).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            List<DownloadMetadata>[] results = await completion.ConfigureAwait(false);
            results[0].AddRange(results[1]);
            return results[0];
        }
        catch
        {
            await fetchCancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await completion.ConfigureAwait(false);
            }
            catch
            {
                // Both requests must finish before their shared claims are released.
            }
            throw;
        }
    }

    private async Task<List<DownloadMetadata>> FetchOwnedDownloadMetadataBatchAsync(
        FileTransferConnection connection,
        List<(string Hash, DownloadMetadataCache.Request Request)> ownedHashes,
        bool requestDerivedMetadata,
        CancellationToken ct)
    {
        Dictionary<string, DownloadFileDto?> fetchedDtosByHash = new(ownedHashes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, _) in ownedHashes)
        {
            fetchedDtosByHash.Add(hash, null);
        }
        var fetchedResponse = await FetchFileMetadataAsync(
                    connection,
                    new DownloadPlanRequestDto(ownedHashes.Select(static owned => owned.Hash).ToList(), ownedHashes[0].Request.PreferredRegion),
                    ct,
                    requestDerivedMetadata: requestDerivedMetadata)
            .ConfigureAwait(false);
        List<string>? zeroSizeHashes = null;
        foreach (var dto in fetchedResponse.Files)
        {
            if (string.IsNullOrWhiteSpace(dto.Hash)
                || !fetchedDtosByHash.TryGetValue(dto.Hash, out var existing) || existing is not null)
            {
                continue;
            }

            fetchedDtosByHash[dto.Hash] = dto;
            if (dto.Size <= 0)
            {
                zeroSizeHashes ??= [];
                zeroSizeHashes.Add(dto.Hash);
            }
        }

        if (zeroSizeHashes is { Count: > 0 })
        {
            Logger.LogDebug("Files with size 0 or less: {files}", string.Join(", ", zeroSizeHashes));
        }

        List<DownloadMetadata> fetchedMetadata = new(ownedHashes.Count);
        foreach (var (hash, request) in ownedHashes)
        {
            var metadata = request.Complete(fetchedDtosByHash[hash], fetchedResponse.Routing);
            if (metadata is null)
            {
                continue;
            }

            fetchedMetadata.Add(metadata);
        }

        return fetchedMetadata;
    }

    private long SignalDownloadStateChanged()
    {
        var nextVersion = Interlocked.Increment(ref _downloadStateVersion);
        var previous = Interlocked.Exchange(ref _downloadStateChanged, CreateDownloadStateChangeSource());
        previous.TrySetResult(nextVersion);
        return nextVersion;
    }

    private async Task DownloadFilesInternal(DownloadSession session, List<FileReplacementData> fileReplacement, CancellationToken ct, bool skipDownscale, bool skipDecimation)
    {
        var objectName = session.ObjectName;

        var allowDirectDownloads = ShouldUseDirectDownloads();
        var textureOptimization = _textureDownloadOptimizationService.CreateSession(
            fileReplacement,
            !skipDownscale,
            session.OptimizationPriority,
            session.Assets);
        var rawSizeLookup = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var download in session.Downloads)
        {
            if (string.IsNullOrWhiteSpace(download.Hash))
            {
                continue;
            }

            if (!rawSizeLookup.TryGetValue(download.Hash, out var existing) || existing <= 0)
            {
                rawSizeLookup[download.Hash] = download.TotalRaw;
            }
        }

        var directDownloads = new List<DownloadFileTransfer>();
        var batchDownloads = new List<DownloadFileTransfer>();

        foreach (var download in session.Downloads)
        {
            if (allowDirectDownloads && HasDirectDownloadCandidate(download))
                directDownloads.Add(download);
            else
                batchDownloads.Add(download);
        }

        foreach (var download in directDownloads)
        {
            if (session.Assets.TryGetValue(download.Hash, out var replacement)
                && GetXubc7DirectFile(session, download, replacement) is not null)
                session.Xubc7DerivedDownloadHashes.Add(download.Hash);
        }

        if (Logger.IsEnabled(LogLevel.Debug) && directDownloads.Count > 0)
        {
            var withHas = directDownloads.Count(d => d.HasFileDirectUrls.Count > 0);
            var withPull = directDownloads.Count(d => d.PullThroughDirectUrls.Count > 0);
            var withoutCandidates = directDownloads.Count(d => d.HasFileDirectUrls.Count == 0 && d.PullThroughDirectUrls.Count == 0);
            var totalHas = directDownloads.Sum(d => d.HasFileDirectUrls.Count);
            var totalPull = directDownloads.Sum(d => d.PullThroughDirectUrls.Count);

            Logger.LogDebug(
                "{dlName}: Direct download candidate summary: direct={direct}, withHas={withHas}, withPull={withPull}, noCandidates={without}, totalHasUrls={totalHas}, totalPullUrls={totalPull}",
                objectName, directDownloads.Count, withHas, withPull, withoutCandidates, totalHas, totalPull);

            if (withoutCandidates > 0)
            {
                const int maxLogs = 5;
                foreach (var entry in directDownloads
                    .Where(d => d.HasFileDirectUrls.Count == 0 && d.PullThroughDirectUrls.Count == 0)
                    .Take(maxLogs))
                {
                    Logger.LogDebug(
                        "{hash}: Direct download has no shard candidate lists; using CDN url {url}",
                        entry.Hash,
                        SanitizeDirectUrl(entry.DirectDownloadUrl ?? string.Empty));
                }

                if (withoutCandidates > maxLogs)
                {
                    Logger.LogDebug("{dlName}: {count} additional direct downloads without candidate lists", objectName, withoutCandidates - maxLogs);
                }
            }
        }

        session.OwnedDownloads.Clear();
        var waitingHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var waitTasks = new List<Task<DownloadExecutionResult>>();
        var claims = new Dictionary<string, DownloadClaim>(StringComparer.OrdinalIgnoreCase);

        DownloadClaim GetClaim(string hash)
        {
            if (!claims.TryGetValue(hash, out var claim))
            {
                claim = _downloadDeduplicator.Claim(session.GetDownloadClaimKey(hash));
                claims[hash] = claim;
            }

            return claim;
        }

        List<DownloadFileTransfer> FilterOwned(List<DownloadFileTransfer> downloads)
        {
            if (downloads.Count == 0)
            {
                return downloads;
            }

            var owned = new List<DownloadFileTransfer>(downloads.Count);
            foreach (var download in downloads)
            {
                if (string.IsNullOrWhiteSpace(download.Hash))
                {
                    continue;
                }

                var claim = GetClaim(download.Hash);
                if (claim.IsOwner)
                {
                    session.OwnedDownloads.TryAdd(download.Hash, claim);
                    if (session.Assets.TryGetValue(download.Hash, out var replacement)
                        && !string.IsNullOrWhiteSpace(replacement.Extension)
                        && session.OwnedDownloadExtensions.TryAdd(download.Hash, replacement.Extension))
                    {
                        _assetReadinessService.MarkInFlight(download.Hash, replacement.Extension);
                    }

                    owned.Add(download);
                }
                else if (waitingHashes.Add(download.Hash))
                {
                    waitTasks.Add(claim.Completion);
                }
            }

            return owned;
        }

        directDownloads = FilterOwned(directDownloads);
        batchDownloads = FilterOwned(batchDownloads);
        session.ExpectedStorageBytes = StorageCapacityPolicy.EstimateDownloadWorkingSet(
            directDownloads.Concat(batchDownloads)
                .Select(static download => (download.Total, download.TotalRaw)));
        IDisposable? storageReservation = null;
        if (session.ExpectedStorageBytes > 0
            && !_storageCapacity.TryReserve(session.ExpectedStorageBytes, out storageReservation))
        {
            Logger.LogWarning(
                "Download blocked because storage capacity is insufficient ({requiredBytes} estimated bytes)",
                session.ExpectedStorageBytes);
            session.RecordFailure(DownloadExecutionFailureKind.StorageUnavailable);
            ClearDownload(session);
            return;
        }

        using var storageReservationScope = storageReservation;
        directDownloads = OrderDirectDownloadsBySize(
            directDownloads,
            download => GetExpectedDirectDownloadSize(session, download));

        if (waitTasks.Count > 0)
        {
            Logger.LogDebug("{dlName}: {count} files already downloading elsewhere; waiting for completion.", objectName, waitTasks.Count);
        }

        var slots = TransferConcurrencyLimits.ClampParallelDownloads(_configService.Current.ParallelDownloads);
        var batchChunks = QueuedDownloadBatch.Create(batchDownloads, slots);

        // init statuses
        session.Status.Clear();
        session.Progress.Clear();

        // direct downloads and batch downloads tracked separately
        foreach (var d in directDownloads)
        {
            session.Status[GetDirectDownloadStatusKey(d)] = new FileDownloadStatus(session.Progress)
            {
                DownloadStatus = DownloadStatus.WaitingForSlot,
                TotalBytes = GetExpectedDirectDownloadSize(session, d),
                TotalFiles = 1,
                TransferredBytes = 0,
                TransferredFiles = 0
            };
        }

        foreach (var chunk in batchChunks)
        {
            session.Status[chunk.StatusKey] = new FileDownloadStatus(session.Progress)
            {
                DownloadStatus = DownloadStatus.WaitingForQueue,
                TotalBytes = chunk.Items.Sum(x => x.Total),
                TotalFiles = chunk.Items.Count,
                TransferredBytes = 0,
                TransferredFiles = 0
            };
        }

        if (directDownloads.Count > 0 || batchChunks.Length > 0)
        {
            Logger.LogInformation("Downloading {direct} files directly, and {batchtotal} queued in {chunks} chunks.",
                directDownloads.Count, batchDownloads.Count, batchChunks.Length);
        }

        if (!string.IsNullOrWhiteSpace(session.SessionKey))
            Mediator.Publish(new DownloadStartedMessage(session.SessionKey, session.Handler, session.ObjectName, session.Status, session.Progress, session.OwnerUid));

        // allow some extra workers so downloads can continue while earlier items decompress.
        var workerDop = Math.Clamp(
            slots * 2,
            2,
            TransferConcurrencyLimits.MaxParallelDownloads);
        var decompressionTasks = new TrackedTaskCollection();

        // batch downloads
        Task batchTask = batchChunks.Length == 0
            ? Task.CompletedTask
            : Parallel.ForEachAsync(batchChunks, new ParallelOptions { MaxDegreeOfParallelism = workerDop, CancellationToken = ct },
                async (chunk, _) => await ProcessBatchChunkAsync(session, chunk, textureOptimization, rawSizeLookup, decompressionTasks, ct, skipDecimation).ConfigureAwait(false));

        // direct downloads
        Task directTask = directDownloads.Count == 0
            ? Task.CompletedTask
            : Parallel.ForEachAsync(directDownloads, new ParallelOptions { MaxDegreeOfParallelism = workerDop, CancellationToken = ct },
                async (d, _) => await ProcessDirectAsync(session, d, textureOptimization, decompressionTasks, ct, skipDecimation).ConfigureAwait(false));

        Task<DownloadExecutionResult[]> dedupWaitTask = waitTasks.Count == 0
            ? Task.FromResult(Array.Empty<DownloadExecutionResult>())
            : Task.WhenAll(waitTasks);

        try
        {
            try
            {
                using (OperationTimingProfile.MeasureCurrent("download.manager.transfer"))
                {
                    await Task.WhenAll(batchTask, directTask).ConfigureAwait(false);
                }
            }
            finally
            {
                using (OperationTimingProfile.MeasureCurrent("download.manager.decompression_wait"))
                {
                    await WaitForAllTasksAsync(decompressionTasks).ConfigureAwait(false);
                }
            }

            DownloadExecutionResult[] dedupResults;
            using (OperationTimingProfile.MeasureCurrent("download.manager.dedup_wait"))
            {
                dedupResults = await dedupWaitTask.WaitAsync(ct).ConfigureAwait(false);
            }

            foreach (var result in dedupResults)
            {
                session.RecordFailure(result.FailureKind);
            }

            if (dedupResults.Any(static result => !result.NoFailureRecorded))
            {
                Logger.LogWarning("{dlName}: One or more shared downloads failed; missing files may remain.", objectName);
            }
        }
        finally
        {
            textureOptimization.Flush(ct);
        }

        Logger.LogDebug("Download end: {id}", objectName);
        ClearDownload(session);
    }

    private async Task ProcessBatchChunkAsync(
        DownloadSession session,
        QueuedDownloadBatch chunk,
        TextureDownloadOptimizationSession textureOptimization,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        TrackedTaskCollection decompressionTasks,
        CancellationToken ct,
        bool skipDecimation)
    {
        using var batchProfile = OperationTimingProfile.MeasureCurrent("download.batch.total");
        var statusKey = chunk.StatusKey;
        var blockFile = _fileDbManager.GetDownloadArtifactPath(Guid.NewGuid().ToString("N"), "blk");
        var downloadLabel = Path.GetFileName(blockFile);
        var encodedFormat = session.Connection.Capabilities.SupportsAscfDownload
            ? EncodedFileFormat.Ascf
            : EncodedFileFormat.WrappedLz4;

        var decompressionQueued = false;

        try
        {
            var progress = CreateDownloadProgress(session, statusKey);

            DownloadConsumerCompletion decompression;
            using (OperationTimingProfile.MeasureCurrent("download.batch.transfer"))
            {
                decompression = await DownloadQueuedBlockFileAsync(
                        session,
                        statusKey,
                        chunk.Items,
                        blockFile,
                        progress,
                        async (stream, token) =>
                        {
                            await DecompressBlockStreamAsync(
                                    session,
                                    statusKey,
                                    stream,
                                    textureOptimization,
                                    rawSizeLookup,
                                    downloadLabel,
                                    encodedFormat,
                                    token,
                                    skipDecimation)
                                .ConfigureAwait(false);
                        },
                        ct)
                    .ConfigureAwait(false);
            }

            MarkTransferredFiles(session, statusKey, chunk.Items.Count);
            decompressionTasks.Add(ObserveQueuedBlockCompletionAsync(
                decompression.Completion,
                session,
                chunk.Items,
                blockFile));
            decompressionQueued = true;
            foreach (var item in chunk.Items)
                _sessionStats.RecordQueuedSuccess();
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("{dlName}: Queued download cancelled", downloadLabel);
            SetStatus(session, statusKey, DownloadStatus.Cancelled);
        }
        catch (Exception ex)
        {
            RecordDownloadFailure(session, ex);
            Logger.LogWarning(ex, "{dlName}: Error during batch chunk processing", downloadLabel);
            foreach (var item in chunk.Items)
                _sessionStats.RecordQueuedFailure(item.Hash, ex.GetType().Name, ex.Message);
            SetStatus(session, statusKey, DownloadStatus.Failed);
        }
        finally
        {
            if (!decompressionQueued)
            {
                _fileDbManager.TryDeleteCacheFile(blockFile);
                if (session.Status.TryGetValue(statusKey, out var status)
                    && status.DownloadStatus is not (DownloadStatus.Failed or DownloadStatus.Cancelled))
                {
                    status.DownloadStatus = DownloadStatus.Failed;
                }
                foreach (var item in chunk.Items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Hash))
                    {
                        CompleteOwnedDownload(session, item.Hash, false);
                    }
                }
            }
        }
    }

    private async Task<DownloadConsumerCompletion> DownloadDirectWithShardFailoverAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        string statusKey,
        string tempFilename,
        DownloadProgress progress,
        CancellationToken ct,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? streamConsumer = null)
    {
        using var directTransferProfile = OperationTimingProfile.MeasureCurrent("download.direct.transfer");
        IReadOnlyList<DownloadRouteCandidate> alternatives = [];
        string? preferredRegion = session.Connection.Session.Server.PreferredDownloadRegionId;
        var slowSettings = BuildSlowDownloadSettings();
        string format = FileTransferOrchestrator.GetDownloadFormat(session.Connection);
        HashSet<Uri> attempted = new();
        List<string>? gatewayUrls = null;
        Exception? lastFailure = null;

        long GetLocalPartialLength()
        {
            try
            {
                var fi = new FileInfo(tempFilename);
                return fi.Exists ? fi.Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        async Task<DirectDownloadResumeState> PrepareResumeAsync()
        {
            var partialLength = GetLocalPartialLength();
            if (partialLength <= 0)
            {
                return DirectDownloadResumeState.Restart;
            }

            if (!string.Equals(format, LightlessFiles.FileFormatAscf, StringComparison.Ordinal))
            {
                return DirectDownloadResumeState.Resume(partialLength);
            }

            return await TryPrepareAscfResumeStateAsync(
                    tempFilename,
                    partialLength,
                    directDownload.Hash,
                    ct)
                .ConfigureAwait(false);
        }

        async Task<DownloadConsumerCompletion?> TryCandidatesAsync(List<DownloadRouteCandidate> candidates, DownloadRouteKind kind,
            int? maxAttempts = null, bool preferredOnly = false)
        {
            var remaining = new List<DownloadRouteCandidate>(candidates.Count);
            foreach (var candidate in candidates)
                if (!attempted.Contains(candidate.RequestUri)) remaining.Add(candidate);
            DownloadRouteSelection selection = new(directDownload.Total, kind, directDownload.Routing, preferredRegion);

            var attempts = 0;
            while (remaining.Count > 0)
            {
                if (maxAttempts.HasValue && attempts >= maxAttempts.Value)
                    break;
                if (preferredOnly && !_shardHealthTracker.HasPreferredCandidates(remaining, selection)) return null;

                var resume = await PrepareResumeAsync().ConfigureAwait(false);
                progress.BeginAttempt(resume.Offset);
                if (resume.IsComplete)
                {
                    progress.CompleteAttempt(resume.Offset);
                    Logger.LogDebug("{hash}: Reusing complete ASCF direct download temp file ({bytes} bytes)",
                        directDownload.Hash, resume.Offset);
                    return new DownloadConsumerCompletion(StartCompletedDownloadConsumer(tempFilename, streamConsumer, ct));
                }

                SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                await using var downloadSlot = await AcquireSlotAsync(session, ct).ConfigureAwait(false);
                IReadOnlyList<DownloadRouteCandidate> untried = attempted.Count == 0 ? alternatives
                    : alternatives.Where(candidate => !attempted.Contains(candidate.RequestUri)).ToArray();
                var reservation = preferredOnly
                    ? _shardHealthTracker.TryReservePreferred(remaining, selection, untried)
                    : _shardHealthTracker.Reserve(remaining, selection, untried);
                if (reservation is null) return null;
                downloadSlot.Routing = reservation;
                var candidate = downloadSlot.Routing.Candidate;
                remaining.Remove(candidate);
                attempted.Add(candidate.RequestUri);

                attempts++;

                var requestUri = candidate.RequestUri;

                try
                {
                    DownloadTransferResult transfer = await DownloadFileThrottled(
                                requestUri,
                                tempFilename,
                                progress,
                                downloadSlot,
                                callback: null,
                                ct,
                                connection: session.Connection,
                                authenticate: false,
                                allowResume: true,
                                slowSettings: slowSettings,
                                resumeFromOverride: resume.Offset,
                                reportServerBackoff: wait => ReportServerBackoff(session, statusKey, wait),
                                streamConsumer: streamConsumer)
                            .ConfigureAwait(false);
                    _sessionStats.RecordDirectSuccess(transfer.Metrics.BytesTransferred, null);
                    return new DownloadConsumerCompletion(transfer.ConsumerCompletion);
                }
                catch (Exception ex)
                {
                    if (!ShouldRecordDirectDownloadFailure(ex, ct))
                        throw;

                    lastFailure = ex;
                    if (session.Connection.GetDownloadFallback(requestUri, ex, ct) is { } gateway)
                        (gatewayUrls ??= []).Add(gateway.ToString());
                    if (ShouldRecordShardFailure(ex, ct))
                    {
                        RecordHostFailure(candidate.DirectUrl, ex);
                    }
                    _sessionStats.RecordDirectFailure(directDownload.Hash, candidate.DirectUrl, ex.GetType().Name, ex.Message);

                    if (!ShouldRetryDirectDownloadOnAnotherShard(ex, ct))
                    {
                        Logger.LogDebug(
                            "{hash}: Direct download not retryable (source={source}, url={url}, exception={type})",
                            directDownload.Hash,
                            kind,
                            SanitizeDirectUrl(candidate.DirectUrl),
                            ex.GetType().Name);
                        throw;
                    }

                    Logger.LogWarning("{hash}: Direct download failed from {url} ({reason}), trying another shard.", directDownload.Hash, SanitizeDirectUrl(candidate.DirectUrl), ex.Message);
                }
            }

            return null;
        }

        async Task<DownloadConsumerCompletion?> TryRoutesAsync()
        {
            var hasCandidates = BuildCandidates(directDownload.HasFileDirectUrls, format);
            var pullCandidates = BuildCandidates(directDownload.PullThroughDirectUrls, format);
            alternatives = hasCandidates.Count == 0 ? pullCandidates
                : pullCandidates.Count == 0 ? hasCandidates : [.. hasCandidates, .. pullCandidates];

            if (preferredRegion is not null && directDownload.Routing is not null)
            {
                var completion = await TryCandidatesAsync(hasCandidates, DownloadRouteKind.Cached, preferredOnly: true).ConfigureAwait(false);
                if (completion is not null) return completion.Value;
                completion = await TryCandidatesAsync(pullCandidates, DownloadRouteKind.PullThrough, preferredOnly: true).ConfigureAwait(false);
                if (completion is not null) return completion.Value;
            }

            if (hasCandidates.Count > 0 && !hasCandidates.Any(_shardHealthTracker.IsAvailable)
                && pullCandidates.Any(_shardHealthTracker.IsAvailable))
            {
                var completion = await TryCandidatesAsync(pullCandidates, DownloadRouteKind.PullThrough).ConfigureAwait(false);
                if (completion is not null) return completion.Value;
            }

            var seedPercent = GetPullThroughSeedPercent(hasCandidates.Count, pullCandidates.Count);
            if (seedPercent > 0 && Random.Shared.Next(100) < seedPercent
                && pullCandidates.Any(_shardHealthTracker.IsAvailable))
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(
                        "{hash}: Seeding pull-through shard ({percent}%), candidates={candidates}",
                        directDownload.Hash,
                        seedPercent,
                        FormatCandidateScores(pullCandidates, maxItems: 3));
                }
                var completion = await TryCandidatesAsync(pullCandidates, DownloadRouteKind.PullThrough, maxAttempts: 1).ConfigureAwait(false);
                if (completion is not null)
                    return completion.Value;
            }

            if (hasCandidates.Count > 0)
            {
                var completion = await TryCandidatesAsync(hasCandidates, DownloadRouteKind.Cached).ConfigureAwait(false);
                if (completion is not null)
                    return completion.Value;
            }

            if (pullCandidates.Count > 0)
            {
                var completion = await TryCandidatesAsync(pullCandidates, DownloadRouteKind.PullThrough).ConfigureAwait(false);
                if (completion is not null)
                    return completion.Value;
            }

            if (GetDirectRequestUri(directDownload.DirectDownloadUrl, format) is { } cdn)
            {
                var completion = await TryCandidatesAsync([new(cdn)], DownloadRouteKind.Cached).ConfigureAwait(false);
                if (completion is not null) return completion.Value;
            }

            if (gatewayUrls is not { Count: > 0 }) return null;
            var gateways = BuildCandidates(gatewayUrls);
            gatewayUrls.Clear();
            return await TryCandidatesAsync(gateways, DownloadRouteKind.Cached).ConfigureAwait(false);
        }

        var result = await TryRoutesAsync().ConfigureAwait(false);
        if (result is not null) return result.Value;

        if (attempted.Count > 0 && await TryRefreshDirectDownloadRoutesAsync(session.Connection, directDownload, attempted, ct).ConfigureAwait(false))
        {
            result = await TryRoutesAsync().ConfigureAwait(false);
            if (result is not null) return result.Value;
        }

        if (lastFailure != null)
            throw lastFailure;

        throw new InvalidDataException("No direct download candidates were available.");
    }

    private async Task<bool> TryProcessXubc7DerivedDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        DownloadAssetRequest replacement,
        string statusKey,
        DownloadProgress progress,
        CancellationToken ct,
        TextureDownloadOptimizationSession textureOptimization)
    {
        using var derivedProfile = OperationTimingProfile.MeasureCurrent("download.direct.derived");
        if (GetXubc7DirectFile(session, directDownload, replacement) is not { } derivedFile)
        {
            return false;
        }

        var candidates = BuildCandidates(derivedFile.DirectUrls);
        if (candidates.Count == 0)
        {
            progress.BeginAttempt(0, directDownload.Total);
            return false;
        }

        progress.BeginAttempt(0, derivedFile.Size);
        var tempFilename = _fileDbManager.GetDownloadArtifactPath(
            $"{directDownload.Hash}.{Guid.NewGuid():N}",
            "xubc7.ascf.bin");
        var slowSettings = BuildSlowDownloadSettings();
        Exception? lastFailure = null;
        var completed = false;

        var remainingCandidates = candidates;
        List<string>? gatewayUrls = null;
        while (true)
        {
            if (remainingCandidates.Count == 0)
            {
                if (gatewayUrls is not { Count: > 0 }) break;
                remainingCandidates = BuildCandidates(gatewayUrls);
                gatewayUrls = null;
            }
            await using var downloadSlot = await AcquireSlotAsync(session, ct).ConfigureAwait(false);
            downloadSlot.Routing = _shardHealthTracker.Reserve(remainingCandidates,
                new(derivedFile.Size, DownloadRouteKind.Derived, directDownload.Routing, session.Connection.Session.Server.PreferredDownloadRegionId));
            var candidate = downloadSlot.Routing.Candidate;
            remainingCandidates.Remove(candidate);
            ct.ThrowIfCancellationRequested();
            progress.BeginAttempt(0, derivedFile.Size);

            var requestUri = candidate.RequestUri;
            bool transferComplete = false;
            try
            {
                string? derivedPath = null;
                DownloadedTexture? writtenFile = null;
                DownloadTransferResult transfer;
                SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);

                {
                    transfer = await DownloadFileThrottled(
                            requestUri,
                            tempFilename,
                            progress,
                            downloadSlot,
                            callback: null,
                            ct,
                            connection: session.Connection,
                            authenticate: false,
                            allowResume: false,
                            slowSettings: slowSettings,
                            reportServerBackoff: wait => ReportServerBackoff(session, statusKey, wait),
                            streamConsumer: async (encodedStream, token) =>
                            {
                                BeginProcessing(session, statusKey);
                                using var processingProfile =
                                    OperationTimingProfile.MeasureCurrent("download.xubc7.process");
                                (derivedPath, writtenFile) = await _textureDerivedCacheService
                                    .PersistDownloadAsync(
                                        directDownload.Hash,
                                        encodedStream,
                                        derivedFile.Profile,
                                        replacement.OutputPolicy,
                                        token,
                                        encodedStream is ProgressiveFileReadStream source
                                            ? new DownloadAscfDecodeScheduler(source, 0, _downloadDecodeLimiter)
                                            : null,
                                        derivedFile.Size)
                                    .ConfigureAwait(false);
                            })
                        .ConfigureAwait(false);
                }

                transferComplete = true;
                downloadSlot.Release();
                using (OperationTimingProfile.MeasureCurrent("download.xubc7.consumer_completion_wait"))
                {
                    await transfer.ConsumerCompletion.ConfigureAwait(false);
                }
                var bytes = File.Exists(tempFilename) ? new FileInfo(tempFilename).Length : 0;
                if (bytes != derivedFile.Size)
                {
                    throw new InvalidDataException(
                        $"{directDownload.Hash}: XUBC7 derived download size mismatch (expected {derivedFile.Size}, got {bytes}).");
                }

                if (string.IsNullOrWhiteSpace(derivedPath))
                {
                    throw new InvalidDataException($"{directDownload.Hash}: XUBC7 derived texture could not be persisted.");
                }

                if (writtenFile is not null)
                    _sourceHistory.RememberTexture(session.Connection.Session.ServiceUri, directDownload, derivedFile, writtenFile);
                textureOptimization.ScheduleDerivedTexture(directDownload.Hash, derivedPath, ct, "derived direct");
                _sessionStats.RecordDirectSuccess(transfer.Metrics.BytesTransferred, null);
                CompleteOwnedDownload(session, directDownload.Hash, true);
                MarkTransferredFiles(session, statusKey, 1);
                MarkFileProcessed(session, statusKey);
                SetStatus(session, statusKey, DownloadStatus.Completed);
                var canonicalBytes = directDownload.Total;
                var sizeDeltaPercent = canonicalBytes > 0
                    ? (1.0 - bytes / (double)canonicalBytes) * 100.0
                    : 0.0;
                Logger.LogDebug(
                    "{hash}: XUBC7 derived download completed from {host} (wireBytes={wireBytes}, canonicalBytes={canonicalBytes}, sizeDelta={sizeDeltaPercent:F1}%).",
                    directDownload.Hash,
                    requestUri.Host,
                    bytes,
                    canonicalBytes,
                    sizeDeltaPercent);
                completed = true;
                TryDeleteDownloadArtifacts(tempFilename);
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDeleteDownloadArtifacts(tempFilename);
                SetStatus(session, statusKey, DownloadStatus.Cancelled);
                throw;
            }
            catch (Exception ex)
            {
                lastFailure = ex;
                if (StorageFailureClassifier.IsDiskFull(ex))
                {
                    RecordDownloadFailure(session, ex);
                    TryDeleteDownloadArtifacts(tempFilename);
                    throw;
                }

                if (!transferComplete && session.Connection.GetDownloadFallback(requestUri, ex, ct) is { } gateway)
                    (gatewayUrls ??= []).Add(gateway.ToString());
                if (ShouldRecordShardFailure(ex, ct))
                {
                    RecordHostFailure(candidate.DirectUrl, ex);
                }
                _sessionStats.RecordDirectFailure(directDownload.Hash, candidate.DirectUrl, ex.GetType().Name, ex.Message);
                TryDeleteDownloadArtifacts(tempFilename);

                Logger.LogInformation(
                    ex,
                    "{hash}: XUBC7 derived direct download failed from {url}; trying another download source.",
                    directDownload.Hash,
                    SanitizeDirectUrl(candidate.DirectUrl));
            }
        }

        if (completed) return true;

        if (lastFailure is not null)
        {
            Logger.LogDebug(lastFailure, "{hash}: All XUBC7 derived direct candidates failed.", directDownload.Hash);
        }

        progress.BeginAttempt(0, directDownload.Total);
        SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
        return false;
    }

    internal static bool HasDirectDownloadCandidate(DownloadFileTransfer download)
        => !string.IsNullOrEmpty(download.DirectDownloadUrl)
            || download.HasFileDirectUrls.Count > 0
            || download.PullThroughDirectUrls.Count > 0
            || download.DerivedFiles.Any(static derived =>
                derived.Size > 0
                && string.Equals(derived.Kind, LightlessFiles.Derived_Xubc7, StringComparison.OrdinalIgnoreCase)
                && derived.DirectUrls is { Count: > 0 });

    internal static List<DownloadFileTransfer> OrderDirectDownloadsBySize(
        IEnumerable<DownloadFileTransfer> downloads,
        Func<DownloadFileTransfer, long> getExpectedSize)
        => downloads.OrderByDescending(getExpectedSize)
            .ThenBy(static download => download.Hash, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private long GetExpectedDirectDownloadSize(
        DownloadSession session,
        DownloadFileTransfer download)
    {
        return session.Assets.TryGetValue(download.Hash, out var replacement)
            ? GetXubc7DirectFile(session, download, replacement)?.Size ?? download.Total
            : download.Total;
    }

    private DownloadFileDerivedDto? GetXubc7DirectFile(DownloadSession session, DownloadFileTransfer transfer,
        DownloadAssetRequest replacement)
        => replacement.CanUseXubc7
            ? GetXubc7DirectFile(session.Connection, transfer) : null;

    private DownloadFileDerivedDto? GetXubc7DirectFile(FileTransferConnection connection, DownloadFileTransfer transfer)
    {
        if (!ShouldRequestXubc7DerivedMetadata(connection))
            return null;
        var file = transfer.FindDerivedFile(LightlessFiles.Derived_Xubc7, GetXubc7DerivedProfile(connection))
            ?? transfer.FindDerivedFile(LightlessFiles.Derived_Xubc7, string.Empty);
        return file is { Size: > 0, DirectUrls.Count: > 0 } ? file : null;
    }

    private async Task ProcessDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        TextureDownloadOptimizationSession textureOptimization,
        TrackedTaskCollection decompressionTasks,
        CancellationToken ct,
        bool skipDecimation)
    {
        using var directProfile = OperationTimingProfile.MeasureCurrent("download.direct.total");
        var directStatusKey = GetDirectDownloadStatusKey(directDownload);
        if (!ShouldUseDirectDownloads())
        {
            Logger.LogWarning("{hash}: Direct download not usable (direct disabled); failing.", directDownload.Hash);
            SetStatus(session, directStatusKey, DownloadStatus.Failed);
            CompleteOwnedDownload(session, directDownload.Hash, false);
            return;
        }

        if (!session.Assets.TryGetValue(directDownload.Hash, out var repl))
        {
            Logger.LogWarning("{hash}: No replacement data found for direct download.", directDownload.Hash);
            SetStatus(session, directStatusKey, DownloadStatus.Failed);
            CompleteOwnedDownload(session, directDownload.Hash, false);
            return;
        }

        var progress = CreateDownloadProgress(session, directStatusKey);
        if (await TryProcessXubc7DerivedDirectAsync(
                session,
                directDownload,
                repl,
                directStatusKey,
                progress,
                ct,
                textureOptimization).ConfigureAwait(false))
        {
            return;
        }

        var tempFilename = _fileDbManager.GetDownloadArtifactPath(
            session.GetDownloadClaimKey(directDownload.Hash),
            GetDirectDownloadTempExtension(session.Connection));
        var decompressionQueued = false;
        var preservePartial = false;

        try
        {
            var finalFilename = _fileDbManager.GetCacheFilePath(directDownload.Hash, repl.Extension);
            if (session.Connection.Capabilities.SupportsAscfDownload)
            {
                var streamCompletion = await DownloadDirectWithShardFailoverAsync(
                        session,
                        directDownload,
                        directStatusKey,
                        tempFilename,
                        progress,
                        ct,
                        (encodedStream, token) => DecodeAndPersistStreamedDirectAsync(
                            session,
                            directDownload,
                            directStatusKey,
                            encodedStream,
                            finalFilename,
                            repl,
                            textureOptimization,
                            skipDecimation,
                            token))
                    .ConfigureAwait(false);

                var observedCompletion = ObserveStreamedDirectCompletionAsync(
                    streamCompletion.Completion,
                    session,
                    directDownload,
                    directStatusKey,
                    tempFilename,
                    ct);
                decompressionTasks.Add(observedCompletion);
                decompressionQueued = true;
                return;
            }

            await DownloadDirectWithShardFailoverAsync(
                    session,
                    directDownload,
                    directStatusKey,
                    tempFilename,
                    progress,
                    ct)
                .ConfigureAwait(false);

            BeginProcessing(session, directStatusKey);
            var decodePersisted = false;
            _ = EnqueueTaskWithFailureHandler(
                decompressionTasks,
                async token =>
                {
                    var stagingFilename = CreateCacheStagingPath(directDownload.Hash);
                    try
                    {
                        ClientAscfCodec.DecodedFile decodedFile;
                        await using (await _downloadDecodeLimiter.AcquireContextAsync(token).ConfigureAwait(false))
                        await using (await _downloadDecodeLimiter.AcquireAsync(token).ConfigureAwait(false))
                        {
                            using var decodeProfile = OperationTimingProfile.MeasureCurrent("download.direct.decode");
                            decodedFile = await ClientAscfCodec
                                .DecodeDownloadToFileAsync(tempFilename, stagingFilename, directDownload.Hash, token)
                                .ConfigureAwait(false);
                        }

                        ValidateDecodedDirect(directDownload, decodedFile);
                        await PersistDecodedDirectAsync(
                            session,
                            directDownload,
                            directStatusKey,
                            stagingFilename,
                            finalFilename,
                            repl,
                            textureOptimization,
                            skipDecimation,
                            decodedFile,
                            token).ConfigureAwait(false);
                        decodePersisted = true;
                    }
                    finally
                    {
                        _fileDbManager.TryDeleteCacheFile(stagingFilename);
                    }
                },
                async (ex, token) =>
                {
                    RecordDownloadFailure(session, ex);
                    Logger.LogWarning(ex, "{hash}: Direct download decode/persist failed.", directDownload.Hash);
                    SetStatus(session, directStatusKey, DownloadStatus.Failed);
                },
                ct,
                () =>
                {
                    TryDeleteDownloadArtifacts(tempFilename);
                    CompleteOwnedDownload(session, directDownload.Hash, decodePersisted);
                });
            decompressionQueued = true;
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested)
                Logger.LogDebug("{hash}: Direct download cancelled by caller, discarding file.", directDownload.Hash);
            else
                Logger.LogWarning(ex, "{hash}: Direct download cancelled unexpectedly.", directDownload.Hash);

            preservePartial = ShouldPreservePartialDownload(ex, ct);
            SetStatus(session, directStatusKey, DownloadStatus.Cancelled);
        }
        catch (Exception ex)
        {
            RecordDownloadFailure(session, ex);
            if (IsExpectedDownloadFailure(ex))
            {
                Logger.LogWarning("{hash}: Direct download unavailable: {reason}", directDownload.Hash, ex.Message);
                // Throttle for "expected" failures, so they don't spam-retry for thigns like a 404
                try { await Task.Delay(DownloadBackoff.JitteredFloor(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            else
            {
                Logger.LogWarning(ex, "{hash}: Direct download failed.", directDownload.Hash);
            }
            preservePartial = ShouldPreservePartialDownload(ex, ct);
            SetStatus(session, directStatusKey, DownloadStatus.Failed);
        }
        finally
        {
            if (!decompressionQueued)
            {
                if (!preservePartial)
                    TryDeleteDownloadArtifacts(tempFilename);
                CompleteOwnedDownload(session, directDownload.Hash, false);
            }
        }
    }

    private async Task ObserveQueuedBlockCompletionAsync(
        Task completion,
        DownloadSession session,
        IReadOnlyList<DownloadFileTransfer> transfers,
        string blockFile)
    {
        try
        {
            using (OperationTimingProfile.MeasureCurrent("download.batch.decompress_task"))
            {
                await completion.ConfigureAwait(false);
            }
        }
        finally
        {
            _fileDbManager.TryDeleteCacheFile(blockFile);
            foreach (var item in transfers)
            {
                if (!string.IsNullOrWhiteSpace(item.Hash))
                {
                    CompleteOwnedDownload(session, item.Hash, false);
                }
            }
        }
    }

    private async Task DecodeAndPersistStreamedDirectAsync(
        DownloadSession session,
        DownloadFileTransfer download,
        string statusKey,
        ProgressiveFileReadStream encodedStream,
        string finalFilename,
        DownloadAssetRequest replacement,
        TextureDownloadOptimizationSession textureOptimization,
        bool skipDecimation,
        CancellationToken token)
    {
        BeginProcessing(session, statusKey);
        var stagingFilename = CreateCacheStagingPath(download.Hash);
        await using var compression = textureOptimization.TryBeginDownload(download.Hash, token);

        try
        {
            ClientAscfCodec.DecodedFile decodedFile;
            using (OperationTimingProfile.MeasureCurrent("download.direct.decode_stream"))
            {
                decodedFile = await ClientAscfCodec
                    .DecodeAscfDownloadStreamToFileAsync(encodedStream, stagingFilename, download.Hash,
                        new DownloadAscfDecodeScheduler(encodedStream, 0, _downloadDecodeLimiter), token,
                        compression is null ? null : compression.WriteAsync)
                    .ConfigureAwait(false);
            }

            ValidateDecodedDirect(download, decodedFile);
            if (compression is not null)
                await compression.PrepareAsync(stagingFilename, token).ConfigureAwait(false);
            await PersistDecodedDirectAsync(
                session,
                download,
                statusKey,
                stagingFilename,
                finalFilename,
                replacement,
                textureOptimization,
                skipDecimation,
                decodedFile,
                token,
                compression).ConfigureAwait(false);
        }
        finally
        {
            _fileDbManager.TryDeleteCacheFile(stagingFilename);
        }
    }

    private async Task PersistDecodedDirectAsync(
        DownloadSession session,
        DownloadFileTransfer download,
        string statusKey,
        string stagingFilename,
        string finalFilename,
        DownloadAssetRequest replacement,
        TextureDownloadOptimizationSession textureOptimization,
        bool skipDecimation,
        ClientAscfCodec.DecodedFile decodedFile,
        CancellationToken token,
        TextureDownscaleService.DownloadCompression? compression = null)
    {
        var persisted = await PersistFileToStorageAsync(
            session,
            download.Hash,
            stagingFilename,
            finalFilename,
            replacement,
            textureOptimization,
            skipDecimation,
            token,
            decodedFile,
            compression).ConfigureAwait(false);

        if (!persisted)
            throw new InvalidDataException($"{download.Hash}: Direct download failed persistence validation.");

        MarkTransferredFiles(session, statusKey, 1);
        MarkFileProcessed(session, statusKey);
        SetStatus(session, statusKey, DownloadStatus.Completed);
        Logger.LogDebug("Finished direct download of {hash}.", download.Hash);
    }

    private static void ValidateDecodedDirect(
        DownloadFileTransfer download,
        ClientAscfCodec.DecodedFile decodedFile)
    {
        if (download.TotalRaw > 0 && decodedFile.RawSize != download.TotalRaw)
        {
            throw new InvalidDataException(
                $"{download.Hash}: Decompressed size mismatch (expected {download.TotalRaw}, got {decodedFile.RawSize})");
        }
    }

    private async Task ObserveStreamedDirectCompletionAsync(
        Task completion,
        DownloadSession session,
        DownloadFileTransfer download,
        string statusKey,
        string tempFilename,
        CancellationToken token)
    {
        var completed = false;
        try
        {
            await completion.ConfigureAwait(false);
            completed = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            RecordDownloadFailure(session, ex);
            Logger.LogWarning(ex, "{hash}: Streamed direct download decode/persist failed.", download.Hash);
            SetStatus(session, statusKey, DownloadStatus.Failed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            SetStatus(session, statusKey, DownloadStatus.Cancelled);
            throw;
        }
        finally
        {
            TryDeleteDownloadArtifacts(tempFilename);
            CompleteOwnedDownload(session, download.Hash, completed);
        }
    }

    internal static string GetDirectDownloadStatusKey(DownloadFileTransfer download)
        => $"direct:{download.Hash}";

    private async Task<bool> TryRefreshDirectDownloadRoutesAsync(
        FileTransferConnection connection,
        DownloadFileTransfer download,
        IReadOnlySet<Uri> attempted,
        CancellationToken ct)
    {
        HashSet<string> avoidHosts = new(StringComparer.OrdinalIgnoreCase);
        foreach (Uri uri in attempted) AddAvoidHosts(avoidHosts, uri);

        DownloadMetadataResponse refreshed = await FetchFileMetadataAsync(connection,
            new([download.Hash], connection.Session.Server.PreferredDownloadRegionId), ct, avoidHosts).ConfigureAwait(false);
        var dto = refreshed.Files.FirstOrDefault(file => string.Equals(file.Hash, download.Hash, StringComparison.OrdinalIgnoreCase));
        string format = FileTransferOrchestrator.GetDownloadFormat(connection);
        if (dto is not { FileExists: true, IsForbidden: false }
            || !(IsUntried(dto.CDNDownloadUrl) || dto.HasFileDirectUrls?.Any(IsUntried) == true
                || dto.PullThroughDirectUrls?.Any(IsUntried) == true))
        {
            return false;
        }

        download.UpdateFromDto(dto, refreshed.Routing);
        return true;

        bool IsUntried(string? url) => GetDirectRequestUri(url, format) is { } uri && !attempted.Contains(uri);
    }

    private static Uri AppendAvoidHostsToUri(Uri baseUri, IReadOnlyCollection<string>? avoidHosts)
    {
        if (avoidHosts == null || avoidHosts.Count == 0)
            return baseUri;

        var builder = new StringBuilder(baseUri.ToString());
        var separator = string.IsNullOrEmpty(baseUri.Query) ? '?' : '&';

        foreach (var host in avoidHosts)
        {
            if (string.IsNullOrWhiteSpace(host))
                continue;

            builder.Append(separator);
            builder.Append("avoidHost=");
            builder.Append(Uri.EscapeDataString(host));
            separator = '&';
        }

        return new Uri(builder.ToString());
    }

    internal async Task<List<DownloadFileDto>> FilesGetSizes(
        FileTransferConnection connection,
        List<string> hashes,
        CancellationToken ct,
        IReadOnlyCollection<string>? avoidHosts = null,
        bool requestDerivedMetadata = false)
    {
        using var response = await _orchestrator.SendJsonRequestAsync(
            connection,
            HttpMethod.Post,
            AppendAvoidHostsToUri(
                LightlessFiles.ServerFilesGetSizesFullPath(
                    connection.FilesServiceUri,
                    FileTransferOrchestrator.GetDownloadFormat(connection),
                    requestDerivedMetadata ? GetPreferredDerivedDownloadKind(connection) : null),
                avoidHosts),
            hashes,
            ct,
            HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);

        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, connection.Session.Lifetime);
        return await ReadJsonResponseAsync<List<DownloadFileDto>>(
            response,
            $"FilesGetSizes for {hashes.Count} hashes",
            lifetime.Token).ConfigureAwait(false) ?? [];
    }

    internal async Task<DownloadMetadataResponse> FetchFileMetadataAsync(
        FileTransferConnection connection, DownloadPlanRequestDto request, CancellationToken ct,
        IReadOnlyCollection<string>? avoidHosts = null, bool requestDerivedMetadata = false)
    {
        if (connection.Capabilities.DownloadPlanVersion != DownloadPlanDto.ContractVersion)
            return new(await FilesGetSizes(connection, request.Hashes, ct, avoidHosts, requestDerivedMetadata).ConfigureAwait(false), null);

        using var response = await _orchestrator.SendJsonRequestAsync(connection, HttpMethod.Post,
            AppendAvoidHostsToUri(LightlessFiles.ServerFilesDownloadPlanFullPath(connection.FilesServiceUri,
                FileTransferOrchestrator.GetDownloadFormat(connection), requestDerivedMetadata ? GetPreferredDerivedDownloadKind(connection) : null),
                avoidHosts), request, ct, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        DownloadPlanDto plan = await FileTransferOrchestrator.ReadDownloadPlanAsync(response, connection, ct).ConfigureAwait(false);
        return new(plan.CreateTransfers(), new DownloadRoutingContext(plan));
    }

    private bool ShouldRequestXubc7DerivedMetadata()
        => _orchestrator.SupportsXubc7DerivedDownload
            && _textureDerivedCacheService.ShouldRequestXubc7Downloads;

    private string? GetPreferredDerivedDownloadKind(FileTransferConnection connection)
        => ShouldRequestXubc7DerivedMetadata(connection) ? LightlessFiles.Derived_Xubc7 : null;

    private bool ShouldRequestXubc7DerivedMetadata(FileTransferConnection connection)
        => connection.Capabilities.SupportsXubc7DerivedDownload
            && _textureDerivedCacheService.ShouldRequestXubc7Downloads;

    private static string GetXubc7DerivedProfile(FileTransferConnection connection)
        => connection.Capabilities.Xubc7DerivedProfile;

    private async Task<Guid> ReadRequestIdResponseAsync(HttpResponseMessage response, int hashCount, CancellationToken ct)
    {
        var content = await ReadSuccessBodyAsync(response, $"RequestEnqueue for {hashCount} hashes", ct).ConfigureAwait(false);
        var requestIdText = content.Trim().Trim('"');
        if (Guid.TryParse(requestIdText, out var requestId))
        {
            return requestId;
        }

        var body = FileHttpResponseDiagnostics.TrimBody(content);
        Logger.LogWarning(
            "RequestEnqueue returned invalid request id for {count} hashes (status={status}, length={length}): {body}",
            hashCount,
            response.StatusCode,
            content.Length,
            body);
        throw new FormatException($"RequestEnqueue returned invalid request id for {hashCount} hashes: {body}");
    }

    private async Task<T?> ReadJsonResponseAsync<T>(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        using var buffered = await FileHttpResponseReader.ReadBufferedAsync(response, DownloadPlanDto.MaximumBytes, ct).ConfigureAwait(false);
        Task<T?> parsing;
        using (LightlessProfiler.Measure(ProfileZone.DownloadResponseParse))
            parsing = buffered.ReadJsonAsync<T>(response, operation, Logger, ct);
        return await parsing.ConfigureAwait(false);
    }

    private async Task<string> ReadSuccessBodyAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        using HttpContent buffered = await FileHttpResponseReader.ReadBufferedAsync(response, DownloadPlanDto.MaximumBytes, ct).ConfigureAwait(false);
        return FileHttpResponseReader.RequireSuccessBody(response, operation, await buffered.ReadAsStringAsync(ct).ConfigureAwait(false), Logger);
    }

    private static DateTime GetRandomDayInThePast()
    {
        DateTime start = new(1995, 1, 1, 1, 1, 1, DateTimeKind.Local);
        int range = (DateTime.Today - start).Days;
        return start.AddDays(Random.Shared.Next(range));
    }

    private async Task<bool> PersistFileToStorageAsync(
        DownloadSession session,
        string fileHash,
        string stagingPath,
        string filePath,
        DownloadAssetRequest replacement,
        TextureDownloadOptimizationSession textureOptimization,
        bool skipDecimation,
        CancellationToken cancellationToken,
        ClientAscfCodec.DecodedFile decoded,
        TextureDownscaleService.DownloadCompression? compression = null)
    {
        using var persistProfile = OperationTimingProfile.MeasureCurrent("download.persist");
        var persisted = false;

        try
        {
            string computedHash;
            try
            {
                computedHash = !string.IsNullOrWhiteSpace(decoded.VerifiedHash)
                    ? decoded.VerifiedHash
                    : await Crypto.ComputeFileHashAsync(
                        stagingPath,
                        Crypto.DetectAlgo(fileHash),
                        cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Error hashing downloaded file {file}", stagingPath);
                return false;
            }

            if (!string.Equals(computedHash, fileHash, StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogError("Hash mismatch after download, got {hash}, expected {expectedHash}, deleting file",
                    computedHash, fileHash);
                return false;
            }

            var prepared = compression is null || !textureOptimization.CanReplaceOriginal(fileHash, compression) ? null
                : await compression.TryPrepareReplacementAsync(fileHash, cancellationToken).ConfigureAwait(false);
            string outputPath = prepared?.Path ?? stagingPath;

            using (OperationTimingProfile.MeasureCurrent("download.persist.compaction"))
            {
                await _fileCompactor
                    .CompactWrittenFileAsync(outputPath, cancellationToken)
                    .ConfigureAwait(false);
            }

            await using (await _assetReadinessService
                .AcquireMutationLeaseAsync(fileHash, replacement.Extension, cancellationToken)
                .ConfigureAwait(false))
            {
                if (prepared.HasValue && !textureOptimization.CanReplaceOriginal(fileHash, compression!))
                {
                    prepared = null;
                    outputPath = stagingPath;
                    await _fileCompactor.CompactWrittenFileAsync(outputPath, cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                SetCacheFileTimestamps(outputPath);
                using var cacheWrite = _fileDbManager.BeginManagedCacheWrite(filePath);
                File.Move(outputPath, filePath, overwrite: true);

                using (LightlessProfiler.Measure(ProfileZone.DownloadRegistration))
                {
                    FileCacheEntity? entry;
                    using (LightlessProfiler.Measure(ProfileZone.DownloadCacheRegistration))
                    {
                        entry = _fileDbManager.CreateCacheEntryWithKnownHash(filePath, fileHash, prepared?.ContentHash ?? computedHash);
                        if (entry is not null && prepared.HasValue)
                            _fileDbManager.UpdateSizeInfo(fileHash, original: decoded.RawSize);
                    }

                    if (entry != null && string.Equals(entry.Hash, fileHash, StringComparison.OrdinalIgnoreCase))
                    {
                        persisted = true;
                        using (LightlessProfiler.Measure(ProfileZone.DownloadTextureTracking))
                        {
                            textureOptimization.TrackStoredFile(fileHash, filePath, replacement.GamePath, cancellationToken,
                                prepared.HasValue ? null : compression);
                        }
                    }

                    if (!skipDecimation && replacement.SourceKind == DownloadAssetKind.Model)
                    {
                        using (LightlessProfiler.Measure(ProfileZone.DownloadDecimationScheduling))
                        {
                            _modelDecimationService.TryScheduleDecimation(
                                fileHash,
                                filePath,
                                replacement.GamePath,
                                cancellationToken,
                                session.OptimizationPriority);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error creating cache entry");
        }
        return persisted;
    }

    private void SetCacheFileTimestamps(string path)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.DownloadFileMetadata);
        try
        {
            FileTimestamps.Set(path, GetRandomDayInThePast(), GetNextCacheAccessTimeUtc(), GetRandomDayInThePast());
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentOutOfRangeException
            or PlatformNotSupportedException)
        {
            Logger.LogDebug(ex, "Could not update cache file timestamps for {path}", path);
        }
    }

    private string CreateCacheStagingPath(string hash)
        => _fileDbManager.GetDownloadArtifactPath($"{hash}.{Guid.NewGuid():N}", "tmp");

    private static string GetDirectDownloadTempExtension(FileTransferConnection connection)
        => connection.Capabilities.SupportsAscfDownload ? "ascf.bin" : "lz4.bin";

    private static Task EnqueueTaskWithFailureHandler(
        TrackedTaskCollection tasks,
        Func<CancellationToken, Task> work,
        Func<Exception, CancellationToken, Task> onFailure,
        CancellationToken ct,
        Action? onCompleted = null)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                Exception? failure = null;

                try
                {
                    ct.ThrowIfCancellationRequested();
                    await work(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failure = ex;
                }

                if (failure != null)
                {
                    await onFailure(failure, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                onCompleted?.Invoke();
            }
        });

        tasks.Add(task);
        return task;
    }

    private static async Task WaitForAllTasksAsync(TrackedTaskCollection tasks)
    {
        while (true)
        {
            var snapshot = tasks.Snapshot();
            if (snapshot.Length == 0)
            {
                return;
            }

            await Task.WhenAll(snapshot).ConfigureAwait(false);

            if (tasks.Count == snapshot.Length)
            {
                return;
            }
        }
    }

    private static DownloadProgress CreateDownloadProgress(DownloadSession session, string statusKey)
        => session.Status.TryGetValue(statusKey, out var status)
            ? new DownloadProgress(status)
            : throw new InvalidOperationException($"Missing download status for {statusKey}.");

    private sealed class TrackedTaskCollection
    {
        private readonly Lock _lock = new();
        private readonly List<Task> _tasks = [];

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _tasks.Count;
                }
            }
        }

        public void Add(Task task)
        {
            lock (_lock)
            {
                _tasks.Add(task);
            }
        }

        public Task[] Snapshot()
        {
            lock (_lock)
            {
                return [.. _tasks];
            }
        }
    }

    internal sealed class DownloadProgress : IProgress<long>
    {
        internal const long ReportThreshold = 512 * 1024;
        private static readonly long DefaultReportIntervalTicks = System.Diagnostics.Stopwatch.Frequency / 20;

        private readonly FileDownloadStatus _status;
        private readonly long _reportIntervalTicks;
        private long _lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
        private long _pending;

        public DownloadProgress(FileDownloadStatus status, long? reportIntervalTicks = null)
        {
            _status = status;
            _reportIntervalTicks = reportIntervalTicks ?? DefaultReportIntervalTicks;
        }

        public void BeginAttempt(long transferredBytes, long? totalBytes = null)
        {
            Flush();
            _status.BeginTransfer(transferredBytes, totalBytes);
        }

        public void CompleteAttempt(long totalBytes)
        {
            Flush();
            _status.CompleteTransfer(totalBytes);
        }

        public void Report(long value)
        {
            if (value <= 0)
                return;

            _pending += value;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_pending >= ReportThreshold || now - _lastReport >= _reportIntervalTicks)
                Flush(now);
        }

        public void Flush()
            => Flush(System.Diagnostics.Stopwatch.GetTimestamp());

        private void Flush(long now)
        {
            if (_pending == 0)
                return;

            _status.AddTransferredBytes(_pending);
            _pending = 0;
            _lastReport = now;
        }
    }
}
