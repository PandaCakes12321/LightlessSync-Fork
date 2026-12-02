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
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager : DisposableMediatorSubscriberBase, IHostedService
{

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
    private readonly TimeProvider _time;
    private readonly DownloadMetadataCache _downloadMetadata;
    private readonly DownloadSourceHistory _sourceHistory = new();

    private readonly ConcurrentDictionary<string, DownloadSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly KeyedSerialTaskQueue<string, DownloadRequest> _downloadQueue;
    private readonly Lock _shutdownLock = new();
    private Task? _shutdown;

    private readonly ShardHealthTracker _shardHealthTracker;
    private readonly DownloadSessionStats _sessionStats;
    private readonly DownloadDecodeLimiter _downloadDecodeLimiter;
    private readonly Lock _ownerDownloadsLock = new();
    private readonly Dictionary<string, OwnerDownloadState> _ownerDownloads = new(StringComparer.Ordinal);
    private long _downloadFinishedEventId;

    private static readonly TimeSpan _queueReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _queueReadyFallbackPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _retryBaseDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _retryDelayCap = TimeSpan.FromSeconds(15);
    internal const int MinPullThroughSeedPercent = 10;
    internal const int MaxPullThroughSeedPercent = 30;
    private const int _maxBufferedAscfDownloads = 16;
    private const int _maxBufferedXubc7Downloads = 2;
    private const int _maxBufferedXubc7Bytes = 6 * 1024 * 1024;
    private int _bufferedAscfDownloads;
    private int _bufferedXubc7Downloads;
    private long _metadataCacheHits;
    private long _metadataJoinedRequests;
    private long _metadataFetchedRequests;
    private long _ownerTransferReuseHits;
    private long _lastAssignedCacheAccessTicks;
    internal readonly record struct DirectDownloadResumeState(long Offset, bool IsComplete, EntityTagHeaderValue? Validator = null)
    {
        public static DirectDownloadResumeState Restart => default;
    }

    internal readonly record struct DownloadTransferResult(long BytesTransferred, Task ConsumerCompletion,
        bool IsXubc7Prefix = false, bool IsBuffered = false);
    private readonly record struct DownloadConsumerCompletion(Task Completion);

    internal readonly record struct DirectDownload(DownloadFileTransfer File, Xubc7DirectDownload? Derived = null)
    {
        public long Size => Derived?.Size ?? File.Total;
    }

    private sealed class OwnerDownloadState
    {
        public int SessionCount;
        public int PendingDownloadCount;
        public volatile DownloadStateSignal? Progress;
        public Dictionary<string, OwnerTransferReference> TransfersByHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct OwnerTransferReference(DownloadFileTransfer Transfer, int RefCount);
    public readonly record struct DownloadPreparationMetrics(
        long MetadataCacheHits,
        long MetadataJoinedRequests,
        long MetadataFetchedRequests,
        long OwnerTransferReuseHits);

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
        BlacklistService? blacklist,
        TimeProvider? time = null) : base(logger, mediator)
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
        _time = time ?? TimeProvider.System;
        _downloadMetadata = new(_time);
        DownloadState = new(_time);
        _downloadQueue = new KeyedSerialTaskQueue<string, DownloadRequest>(
            ExecuteDownloadRequestAsync,
            HandleDownloadQueueFailure,
            StringComparer.Ordinal);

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
    public List<DownloadFileTransfer> CurrentDownloads
        => [.. _activeSessions.Values.SelectMany(static session => session.Downloads.Values.Select(static file => file.Transfer))];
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
            ["requestXubc7DerivedDownloads"] = ShouldUseDirectDownloads() && ShouldRequestXubc7DerivedMetadata(),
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

    internal DownloadStateSignal DownloadState { get; }

    internal DownloadStateSignal.Observation ObserveDownloadState(string? ownerKey)
        => ObserveOwnerDownloads(ownerKey) ?? DownloadState.Observe();

    private DownloadStateSignal.Observation? ObserveOwnerDownloads(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return null;

        lock (_ownerDownloadsLock)
            return _ownerDownloads.TryGetValue(ownerKey, out var state)
                ? (state.Progress ??= new(_time)).Observe()
                : null;
    }

    private int ReuseOwnerTransfers(
        string? ownerKey,
        List<string> missingHashes,
        List<DownloadFileTransfer> knownTransfers)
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

            var remaining = 0;
            for (var i = 0; i < missingHashes.Count; i++)
            {
                var hash = missingHashes[i];
                if (state.TransfersByHash.TryGetValue(hash, out var entry))
                {
                    knownTransfers.Add(entry.Transfer);
                    continue;
                }

                if (remaining != i)
                    missingHashes[remaining] = hash;
                remaining++;
            }

            var hits = missingHashes.Count - remaining;
            missingHashes.RemoveRange(remaining, hits);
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

    internal (string? AlternateHash, DownloadedTextureCandidates Textures, bool AwaitingDerivedRoute) FindCacheSources(
        DownloadPreparationResult preparation, DownloadFileTransfer transfer)
    {
        if (preparation.Connection is not { } connection || !transfer.CanBeTransferred)
            return default;

        preparation.Assets.TryGetValue(transfer.Hash, out var asset);
        Task<DownloadDerivedRoute?>? pendingRoute = null;
        DownloadFileDerivedDto? file = null;
        if (asset.CanUseXubc7 && ShouldRequestXubc7DerivedMetadata(connection, asset.PreferXubc7))
        {
            var route = transfer.GetCompletedDerivedRoute(out pendingRoute);
            file = FindXubc7DirectFile(connection, transfer, route?.File);
        }

        var (alternate, textures) = _sourceHistory.FindSources(connection.Session.ServiceUri, transfer, file, asset.OutputPolicy);
        return (alternate, textures, pendingRoute is not null);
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
        => ClearDownloads(static _ => true);

    // Character runtime teardown must not cancel actorless downloads (for example,
    // subscribed Intoner layouts) merely attributed to the same publisher.
    public void ClearCharacterDownloads(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return;

        ClearDownloads(session => session.Handler is not null && string.Equals(session.OwnerUid, ownerKey, StringComparison.Ordinal));
    }

    private void ClearDownloads(Func<DownloadSession, bool> matches)
    {
        var (running, pending) = RemoveDownloads(matches);
        if (running.Length == 0 && pending.Count == 0)
            return;

        foreach (var session in running)
            PublishDownloadFinished(session);
        CancelDownloadsAsync(running, pending).GetAwaiter().GetResult();
    }

    private (DownloadSession[] Running, IReadOnlyList<DownloadRequest> Pending) RemoveDownloads(Func<DownloadSession, bool> matches)
    {
        var active = _activeSessions.SnapshotValues();
        var removed = _downloadQueue.RemovePending(request => matches(request.Session));
        var running = active.Where(matches).Concat(removed.Running.Select(static request => request.Session)).Distinct().ToArray();
        return (running, removed.Pending);
    }

    private void ClearDownload(DownloadSession session, DownloadExecutionResult? unfinished = null)
    {
        CompleteUnfinishedDownloads(session, unfinished ?? DownloadExecutionResult.TransferFailed);
        session.Status.Clear();
        session.Progress.Clear();
        UntrackSession(session);
    }

    private void UntrackSession(DownloadSession session)
    {
        UntrackSessionForOwner(session);
        if (session.SessionKey is { } sessionKey)
            _activeSessions.TryRemove(new KeyValuePair<string, DownloadSession>(sessionKey, session));
    }

    private void FinishAbandonedDownload(DownloadRequest request, Exception? failure = null)
    {
        using var session = request.Session;
        try
        {
            session.Cancel();
        }
        finally
        {
            try
            {
                ClearDownload(session);
            }
            finally
            {
                if (failure is null)
                    request.Completion.TrySetCanceled(session.CancellationToken);
                else
                    request.Completion.TrySetException(failure);
                request.TransfersFinished?.TrySetResult();
            }
        }
    }

    private void TrackSessionForOwner(DownloadSession session)
    {
        if (string.IsNullOrWhiteSpace(session.OwnerUid))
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
            session.OwnerState = state;

            foreach (var (hash, file) in session.Downloads)
            {
                state.TransfersByHash[hash] = state.TransfersByHash.TryGetValue(hash, out var existing)
                    ? new(existing.Transfer, existing.RefCount + 1)
                    : new(file.Transfer, 1);
            }
        }
    }

    private void UntrackSessionForOwner(DownloadSession session)
    {
        if (Interlocked.Exchange(ref session.OwnerState, null) is not { } state)
            return;

        DownloadStateSignal? progress;
        lock (_ownerDownloadsLock)
        {
            state.SessionCount--;
            state.PendingDownloadCount -= session.Downloads.Count;

            foreach (var hash in session.Downloads.Keys)
            {
                if (!state.TransfersByHash.TryGetValue(hash, out var existing))
                    continue;

                if (existing.RefCount <= 1)
                    state.TransfersByHash.Remove(hash);
                else
                    state.TransfersByHash[hash] = new OwnerTransferReference(existing.Transfer, existing.RefCount - 1);
            }

            if (state.SessionCount == 0)
                _ownerDownloads.Remove(session.OwnerUid!);
            progress = state.Progress;
        }
        progress?.Publish();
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

        var preparation = await PrepareAssetPlanAsync(DownloadState.Observe(), gameObject, assets,
            knownTransfersByHash: null, ct, ownerUid).ConfigureAwait(false);
        if (preparation.Transfers.Count == 0)
        {
            return DownloadExecutionResult.Completed;
        }

        return await EnqueueTransfers(preparation.Connection, (gameObject, ownerUid, priority),
                fileReplacementDto, preparation.Transfers, preparation.Assets, ct, (skipDownscale, skipDecimation),
                DownloadRequestMode.Standalone).Completion.Task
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
            : _fileDbManager.ResolveDownloadSourcePath(hash, asset.SourceKind, asset.GamePath.Length == 0 ? null : asset.Extension, asset.ManagedOnly);

    private Dictionary<string, DownloadAssetRequest> BuildAssetPlan(IReadOnlyList<FileReplacementData> files,
        bool allowDownscale, Func<string, bool>? requiresOriginal = null, CancellationToken token = default, bool preferXubc7 = false)
        => files.Count == 0 ? new(StringComparer.OrdinalIgnoreCase)
            : DownloadAssetRequest.Build(files, path => _modelDecimationService.IsDecimationAllowedForPath(path),
                _textureDownloadOptimizationService.CaptureOutputPolicy(allowDownscale), requiresOriginal, token, preferXubc7);

    public Task<DownloadExecutionResult> DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, List<DownloadFileTransfer> downloads, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null, DownloadPriority priority = DownloadPriority.Normal)
        => EnqueueTransfers(_orchestrator.GetConnection(), (gameObject, ownerUid, priority),
            fileReplacementDto, downloads, BuildAssetPlan(fileReplacementDto, !skipDownscale, token: ct), ct,
            (skipDownscale, skipDecimation)).Completion.Task;

    internal (Task TransfersFinished, Task<DownloadExecutionResult> Completion) StartPreparedPairDownload(
        DownloadPreparationResult preparation,
        GameObjectHandler handler,
        List<FileReplacementData> replacements,
        string ownerUid,
        DownloadPriority priority,
        CancellationToken token)
    {
        var request = EnqueueTransfers(preparation.Connection, (handler, ownerUid, priority),
            replacements, preparation.Transfers, preparation.Assets, token, (SkipDownscale: true, SkipDecimation: true),
            DownloadRequestMode.PairApply);
        return (request.TransfersFinished!.Task, request.Completion.Task);
    }

    private DownloadRequest EnqueueTransfers(FileTransferConnection? connection,
        (GameObjectHandler? Handler, string? OwnerUid, DownloadPriority Priority) target,
        List<FileReplacementData> replacements, IReadOnlyList<DownloadFileTransfer> downloads,
        IReadOnlyDictionary<string, DownloadAssetRequest> assets, CancellationToken token,
        (bool SkipDownscale, bool SkipDecimation) optimization, DownloadRequestMode mode = DownloadRequestMode.ExplicitTransfers)
    {
        var (handler, ownerUid, priority) = target;
        var session = new DownloadSession(
            connection ?? throw new InvalidOperationException("Download preparation has no connection"),
            BuildSessionKey(handler, ownerUid), handler, downloads, ownerUid, priority)
        {
            Assets = assets,
        };
        var profile = OperationTimingProfile.Current;
        var completion = new TaskCompletionSource<DownloadExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new DownloadRequest(session, replacements, token, optimization.SkipDownscale, optimization.SkipDecimation, completion)
        {
            TransfersFinished = mode == DownloadRequestMode.PairApply ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null,
            RecheckLocalCache = mode == DownloadRequestMode.Standalone,
            TimingProfile = profile,
            EnqueuedAt = profile is null ? 0 : OperationTimingProfile.GetTimestamp(),
        };
        TrackSessionForOwner(session);
        var sessionKey = session.SessionKey ?? $"session:{session.Id:N}";
        if (!_downloadQueue.Enqueue(sessionKey, request))
            FinishAbandonedDownload(request);

        return request;
    }

    private void HandleDownloadQueueFailure(DownloadRequest request, Exception exception)
    {
        Logger.LogError(exception, "Unexpected failure while processing the download queue for {sessionKey}", request.Session.SessionKey);
        FinishAbandonedDownload(request, exception);
    }

    private async Task ExecuteDownloadRequestAsync(DownloadRequest request)
    {
        DownloadSession session = request.Session;
        try
        {
            var profile = request.TimingProfile;
            using var activation = ReferenceEquals(OperationTimingProfile.Current, profile) ? null : OperationTimingProfile.Activate(profile);
            profile?.RecordElapsed("download.manager.owner_queue", request.EnqueuedAt);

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
            using var demand = new FileDownloadDeduplicator.Demand(cancellationToken);
            using var cancellation = cancellationToken.UnsafeRegister(static (state, token) =>
            {
                var (manager, canceled, interests) =
                    ((FileDownloadManager, DownloadRequest, FileDownloadDeduplicator.Demand))state!;
                if (!interests.Release()) return;
                manager.UntrackSession(canceled.Session);
                manager.PublishDownloadFinished(canceled.Session);
                canceled.TransfersFinished?.TrySetResult();
                canceled.Completion.TrySetCanceled(token);
                if (canceled.Session.SessionKey is { } sessionKey)
                    manager._downloadQueue.ReleaseCurrent(sessionKey, canceled);
            }, (this, request, demand));
            try
            {
                using (profile?.Measure("download.manager.total") ?? default)
                    await DownloadFilesInternal(request, demand).ConfigureAwait(false);

                var result = session.CreateResult();
                if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.LogDebug("Download session {session} finished for {name} (result={result})",
                        session.Id, session.ObjectName, result.FailureKind);
                request.Completion.TrySetResult(result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ClearDownload(session);
                request.Completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
            {
                var result = ClassifyDownloadFailure(session, ex);
                session.RecordFailure(result.FailureKind);
                ClearDownload(session, result);
                request.Completion.TrySetResult(session.CreateResult());
            }
            catch (Exception ex)
            {
                ClearDownload(session);
                request.Completion.TrySetException(ex);
            }
            finally
            {
                PublishDownloadFinished(session);
                Mediator.Publish(new ResumeScanMessage(nameof(DownloadFiles)));
            }
        }
        finally
        {
            request.TransfersFinished?.TrySetResult();
            session.Dispose();
        }
    }

    private void PublishDownloadFinished(DownloadSession session)
    {
        lock (session.DisplaySync)
        {
            if (session.DisplayState == DownloadDisplayState.Started && session.SessionKey is { } sessionKey)
                Mediator.Queue(new DownloadFinishedMessage(sessionKey, session.Handler,
                    Interlocked.Increment(ref _downloadFinishedEventId), session.OwnerUid), executionGuard: null);
            session.DisplayState = DownloadDisplayState.Finished;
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
                var (running, pending) = RemoveDownloads(static _ => true);
                _shutdown = Task.Run(() => StopDownloadsAsync(processors, running, pending), CancellationToken.None);
            }

            return _shutdown;
        }
    }

    private Task CancelDownloadsAsync(IReadOnlyList<DownloadSession> running, IReadOnlyList<DownloadRequest> pending)
    {
        List<Func<Task>> cancellations = [];
        foreach (DownloadSession session in running)
            cancellations.Add(() => { session.Cancel(); return Task.CompletedTask; });
        foreach (DownloadRequest request in pending)
            cancellations.Add(() => { FinishAbandonedDownload(request); return Task.CompletedTask; });

        return ShutdownSequence.RunAsync(cancellations.ToArray());
    }

    private Task StopDownloadsAsync(Task processors, IReadOnlyList<DownloadSession> running, IReadOnlyList<DownloadRequest> pending)
    {
        return ShutdownSequence.RunAsync(() => CancelDownloadsAsync(running, pending), () => processors, () =>
        {
            DownloadState.Publish();
            Mediator.Queue(new DownloadClearedMessage(), executionGuard: null);
            return Task.CompletedTask;
        });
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

    private enum DownloadDisplayState { Pending, Started, Finished }

    private sealed class DownloadSession : IDisposable
    {
        private readonly CancellationTokenSource _cancellationCts;
        private int _failureKind;
        private int _disposeState;

        public DownloadSession(
            FileTransferConnection connection,
            string? sessionKey,
            GameObjectHandler? handler,
            IReadOnlyList<DownloadFileTransfer> downloads,
            string? ownerUid,
            DownloadPriority priority)
        {
            Connection = connection;
            SessionKey = sessionKey;
            Handler = handler;
            ObjectName = handler?.Name ?? "Unknown";
            OwnerUid = ownerUid;
            Priority = priority;

            Downloads = new(downloads.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var transfer in downloads)
            {
                if (string.IsNullOrWhiteSpace(transfer.Hash))
                    continue;

                ref var file = ref CollectionsMarshal.GetValueRefOrAddDefault(Downloads, transfer.Hash, out var exists);
                var rawSize = transfer.TotalRaw;
                if (!exists)
                    file = new(transfer, rawSize);
                else if (file.ExpectedRawSize <= 0 && rawSize > 0)
                    file = file with { ExpectedRawSize = rawSize };
            }

            _cancellationCts = CancellationTokenSource.CreateLinkedTokenSource(connection.Session.Lifetime);
            CancellationToken = _cancellationCts.Token;
        }

        public FileTransferConnection Connection { get; }
        public string? SessionKey { get; }
        public Guid Id { get; } = Guid.NewGuid();
        public GameObjectHandler? Handler { get; }
        public string ObjectName { get; }
        public Dictionary<string, SessionDownload> Downloads { get; }
        public string? OwnerUid { get; }
        public DownloadPriority Priority { get; }
        public long ExpectedStorageBytes { get; set; }
        public AssetProcessingPriority OptimizationPriority
            => Handler is null ? AssetProcessingPriority.Background : AssetProcessingPriority.Foreground;
        public CancellationToken CancellationToken { get; }
        public OwnerDownloadState? OwnerState;
        public ConcurrentDictionary<string, FileDownloadStatus> Status { get; } = new(StringComparer.Ordinal);
        public DownloadProgressTotals Progress { get; } = new();
        public Lock DisplaySync { get; } = new();
        public DownloadDisplayState DisplayState { get; set; }
        public ConcurrentDictionary<string, OwnedDownload> OwnedDownloads { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, DownloadAssetRequest> Assets { get; init; }
            = ReadOnlyDictionary<string, DownloadAssetRequest>.Empty;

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

    private readonly record struct SessionDownload(DownloadFileTransfer Transfer, long ExpectedRawSize);
    private readonly record struct OwnedDownload(string Key, string? Extension, DownloadClaim Claim);

    private readonly record struct DownloadFileTarget(string Hash, string CachePath, DownloadAssetRequest Asset);

    private enum DownloadRequestMode { ExplicitTransfers, Standalone, PairApply }

    private sealed record DownloadRequest(
        DownloadSession Session,
        List<FileReplacementData> Replacements,
        CancellationToken CancellationToken,
        bool SkipDownscale,
        bool SkipDecimation,
        TaskCompletionSource<DownloadExecutionResult> Completion)
    {
        public TaskCompletionSource? TransfersFinished { get; init; }
        public bool RecheckLocalCache { get; init; }
        public OperationTimingProfile? TimingProfile { get; init; }
        public long EnqueuedAt { get; init; }
    }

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
        if (session.Status.TryGetValue(key, out var status))
            status.ReportServerBackoff(wait, resumedStatus);
    }

    private void TryDeleteDownloadArtifacts(string path)
    {
        _fileDbManager.TryDeleteCacheFile(path);
        _fileDbManager.TryDeleteCacheFile(path + ".etag");
    }

    private void BeginProcessing(DownloadSession session, string key)
    {
        if (session.Status.TryGetValue(key, out var status))
            status.BeginProcessing();
    }

    private static void CompleteDirectFileProgress(DownloadSession session, string key)
    {
        if (session.Status.TryGetValue(key, out var status))
            status.CompleteDirectDownload();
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

    private DownloadExecutionResult ClassifyDownloadFailure(DownloadSession session, Exception exception)
    {
        if (!StorageFailureClassifier.IsDiskFull(exception))
            return DownloadExecutionResult.TransferFailed;

        _storageCapacity.ReportWriteFailure(session.ExpectedStorageBytes, exception);
        return DownloadExecutionResult.StorageUnavailable;
    }

    private static List<DownloadRouteCandidate>? BuildCandidates(IReadOnlyList<string> directUrls, string? format = null,
        Xubc7DownloadRange?[]? ranges = null)
    {
        if (directUrls.Count == 0)
            return null;
        const int LinearSearchLimit = 4;
        var candidates = new List<DownloadRouteCandidate>(directUrls.Count);
        HashSet<Uri>? seen = directUrls.Count > LinearSearchLimit ? new(directUrls.Count) : null;
        for (int index = 0; index < directUrls.Count; index++)
        {
            if (GetDirectRequestUri(directUrls[index], format) is not { } uri)
                continue;
            if (seen is null ? ContainsUri(candidates, uri) : !seen.Add(uri))
                continue;

            candidates.Add(new DownloadRouteCandidate(uri) { Xubc7Range = ranges?[index] });
        }
        return candidates.Count == 0 ? null : candidates;

        static bool ContainsUri(List<DownloadRouteCandidate> candidates, Uri uri)
        {
            foreach (var candidate in candidates)
                if (uri.Equals(candidate.RequestUri))
                    return true;
            return false;
        }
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
        var percent = (int)Math.Round(ratio * MaxPullThroughSeedPercent, MidpointRounding.ToEven);
        return Math.Clamp(percent, MinPullThroughSeedPercent, MaxPullThroughSeedPercent);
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

    private void RecordDirectRouteFailure(string hash, DownloadRouteCandidate route, Exception exception, CancellationToken token)
    {
        if (ShouldRecordShardFailure(exception, token))
            _shardHealthTracker.RecordFailure(route.DirectUrl, exception);
        _sessionStats.RecordDirectFailure(hash, route.DirectUrl, exception.GetType().Name, exception.Message);
    }

    // Log 404/403/429/etc concisely, instead of massive stacktraces
    private static bool IsExpectedDownloadFailure(Exception ex)
        => ex is InvalidDataException or HttpRequestException { StatusCode: not null };

    private void CompleteOwnedDownload(DownloadSession session, string hash, DownloadExecutionResult result)
    {
        if (!session.OwnedDownloads.TryRemove(hash, out var owned))
            return;

        session.RecordFailure(result.FailureKind);
        if (owned.Extension is { } extension)
            _assetReadinessService.MarkReady(hash, extension, result.NoFailureRecorded);

        _downloadDeduplicator.Complete(owned.Key, owned.Claim, result);
        Volatile.Read(ref session.OwnerState)?.Progress?.Publish();
    }

    private void CompleteUnfinishedDownloads(DownloadSession session, DownloadExecutionResult result)
    {
        if (session.OwnedDownloads.IsEmpty)
            return;

        foreach (var hash in session.OwnedDownloads.Keys)
            CompleteOwnedDownload(session, hash, result);
    }

    private async Task<HttpResponseMessage> SendQueueRequestAsync(
        DownloadSession session,
        string statusKey,
        Uri uri,
        QueuedDownloadRequest request,
        CancellationToken ct,
        DownloadSlotLease? enqueueSlot = null)
    {
        const int maxAttempts = 5;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (enqueueSlot is not null && attempt > 0)
            {
                SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                await enqueueSlot.AcquireAsync(ct).ConfigureAwait(false);
                SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);
            }

            using var content = request.CreateContent();
            var response = await _orchestrator.SendRequestStreamAsync(session.Connection, HttpMethod.Post, uri, content, ct)
                .ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                ReportServerBackoff(session, statusKey, null, DownloadStatus.WaitingForQueue);
                return response;
            }

            var wait = DownloadBackoff.ForRetry(
                DownloadBackoff.RetryAfter(response.Headers.RetryAfter, _retryDelayCap),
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

    internal async Task<DirectDownloadResumeState> TryPrepareAscfResumeStateAsync(
        string tempFileName,
        DirectDownloadResumeState saved,
        string expectedHash,
        CancellationToken ct)
    {
        try
        {
            var local = await ClientAscfResumeValidator
                .ValidateLocalAsync(tempFileName, saved.Offset, expectedHash, saved.Validator is not null, ct)
                .ConfigureAwait(false);
            if (local.NextEncodedOffset == 0)
                return DirectDownloadResumeState.Restart;

            if (local.NextEncodedOffset != saved.Offset)
                await TruncateFileAsync(tempFileName, local.NextEncodedOffset, ct).ConfigureAwait(false);

            return new DirectDownloadResumeState(local.NextEncodedOffset, local.IsComplete, saved.Validator);
        }
        catch (InvalidDataException ex)
        {
            Logger.LogWarning(ex, "Discarding invalid ASCF partial for {hash}", expectedHash);
            TryDeleteDownloadArtifacts(tempFileName);
            return DirectDownloadResumeState.Restart;
        }
    }

    private static async ValueTask<DirectDownloadResumeState> ReadSavedResumeAsync(string path, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0)
            return DirectDownloadResumeState.Restart;

        EntityTagHeaderValue? validator = null;
        var etagPath = path + ".etag";
        try
        {
            if (File.Exists(etagPath)
                && EntityTagHeaderValue.TryParse((await File.ReadAllTextAsync(etagPath, ct).ConfigureAwait(false)).Trim(), out var tag)
                && IsWireEntityTag(tag))
                validator = tag;
        }
        catch (IOException)
        {
            // A missing or unreadable validator only prevents a range request.
        }

        return new DirectDownloadResumeState(file.Length, IsComplete: false, validator);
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

    internal delegate Task AscfDownloadConsumer(Stream input, IAscfStreamDecodeScheduler scheduler, long? encodedLength,
        CancellationToken token);

    internal enum DownloadWireKind
    {
        Direct,
        ResumableDirect,
        QueuedBlock,
    }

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
        CancellationToken ct,
        FileTransferConnection connection,
        DownloadWireKind wireKind = DownloadWireKind.Direct,
        TimeSpan? readIdleTimeout = null,
        DirectDownloadResumeState? preparedResume = null,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? streamConsumer = null,
        AscfDownloadConsumer? ascfConsumer = null,
        Xubc7DownloadRange? xubc7Range = null)
    {
        const int maxRetries = 5;
        bool queued = wireKind == DownloadWireKind.QueuedBlock;
        bool allowResume = wireKind == DownloadWireKind.ResumableDirect;
        var timingProfile = OperationTimingProfile.Current;
        AdaptiveThrottle? throttle = queued ? null : _shardHealthTracker.GetThrottle(requestUrl, downloadSlot.Routing);
        int retryCount = 0;
        TimeSpan retryDelay = TimeSpan.FromSeconds(2);

        HttpResponseMessage? response = null;
        long resumeFrom = 0;
        bool requestRange = false;
        string? etagPath = null;
        EntityTagHeaderValue? resumeEtag = null;
        bool isXubc7Prefix = false;
        if (allowResume)
        {
            try
            {
                etagPath = destinationFilename + ".etag";
                var saved = preparedResume ?? await ReadSavedResumeAsync(destinationFilename, ct).ConfigureAwait(false);
                resumeEtag = saved.Validator;
                requestRange = saved.Offset > 0 && resumeEtag is not null;
                resumeFrom = requestRange ? saved.Offset : 0;
            }
            catch (IOException)
            {
                resumeFrom = 0;
                requestRange = false;
                resumeEtag = null;
            }
            catch
            {
                downloadSlot.Release();
                throw;
            }
        }

        Action<HttpRequestMessage> configure = request =>
        {
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            if (xubc7Range is { } prefix)
                prefix.Configure(request);
            else if (requestRange)
            {
                request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
                request.Headers.IfRange = new RangeConditionHeaderValue(resumeEtag!);
            }
        };

        while (response is null)
        {
            HttpResponseMessage? candidate = null;
            TimeSpan? retryWait = null;
            try
            {
                if (downloadSlot.Routing is not { HasOriginRateLimit: true } && throttle?.ShouldReject() == true)
                {
                    downloadSlot.Release();
                    // Self-throttle if there's a decent chance that the server will reject it as 429
                    // ("Decent chance" being calculated by the throttler itself from previous responses)
                    var throttleWait = DownloadBackoff.FullJitter(retryCount, _retryBaseDelay, _retryDelayCap);
                    await WaitForServerAsync(throttleWait).ConfigureAwait(false);
                }
                await downloadSlot.AcquireAsync(ct).ConfigureAwait(false);

                var routing = downloadSlot.Routing ??= _shardHealthTracker.BeginTransfer(requestUrl.ToString(),
                    queued ? DownloadRouteKind.Queued : DownloadRouteKind.Cached);
                while (routing.TryStartRequest() is { } cooldown)
                {
                    downloadSlot.Release();
                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("Download origin {host} is still cooling down ({remainingMs}ms remaining)",
                            requestUrl.Authority, cooldown.TotalMilliseconds);
                    await WaitForServerAsync(DownloadBackoff.JitteredFloor(cooldown, _retryDelayCap)).ConfigureAwait(false);
                    await downloadSlot.AcquireAsync(ct).ConfigureAwait(false);
                }
                progress.ReportServerBackoff(null);

                long headersStarted = timingProfile is null ? 0 : OperationTimingProfile.GetTimestamp();
                candidate = !queued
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
                timingProfile?.RecordElapsed("download.http_response_headers", headersStarted);
                var wasRateLimited = candidate.StatusCode == HttpStatusCode.TooManyRequests;
                throttle?.RecordResponse(wasRateLimited);
                TimeSpan? retryAfter = wasRateLimited || (queued && candidate.StatusCode == HttpStatusCode.ServiceUnavailable)
                    ? DownloadBackoff.RetryAfter(candidate.Headers.RetryAfter, _retryDelayCap)
                    : null;
                if (queued && retryAfter is { } queueDelay)
                    throw new QueuedDownloadRetryException(candidate.StatusCode, DownloadBackoff.JitteredFloor(queueDelay, _retryDelayCap));

                if (wasRateLimited)
                {
                    var minimumDelay = TimeSpan.Zero;
                    if (!queued && DownloadBackoff.IsOriginRateLimit(candidate))
                    {
                        minimumDelay = routing.RecordBackoff(retryAfter ?? _retryBaseDelay);
                        ct.ThrowIfCancellationRequested();
                        if (routing.CanRetryOnAnotherShard)
                            throw new HttpRequestException("Download origin is at capacity.", null, HttpStatusCode.TooManyRequests);
                    }
                    if (++retryCount >= maxRetries)
                        throw new HttpRequestException("Download rate-limit retries exhausted.", null, HttpStatusCode.TooManyRequests);

                    ct.ThrowIfCancellationRequested();
                    var wait = DownloadBackoff.ForRetry(retryAfter, retryCount - 1, _retryBaseDelay, _retryDelayCap, minimumDelay);
                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("Download HTTP 429 from {host}. Retrying in {delayMs}ms (retry={retry}, originCooldownMs={originCooldownMs})",
                            requestUrl.Authority, wait.TotalMilliseconds, retryCount, minimumDelay.TotalMilliseconds);
                    retryWait = wait;
                }
                else
                {
                    candidate.EnsureSuccessStatusCode();
                    if (candidate.Headers.TryGetValues("cf-cache-status", out var cfValues))
                        _sessionStats.RecordCfCacheStatus(cfValues.FirstOrDefault());
                    isXubc7Prefix = xubc7Range is not null && candidate.StatusCode == HttpStatusCode.PartialContent;
                    if (isXubc7Prefix)
                        xubc7Range!.Validate(candidate);
                    else
                        ValidateDownloadResponse(candidate, requestRange ? resumeFrom : 0, requestRange ? resumeEtag : null);
                    if (requestRange && candidate.StatusCode == HttpStatusCode.OK)
                    {
                        Logger.LogDebug("Resume ignored for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
                        resumeFrom = 0;
                        requestRange = false;
                    }
                    routing.HeadersReceived();
                    response = candidate;
                }
            }
            catch (HttpRequestException ex) when (requestRange && ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                retryCount = 0;
                resumeFrom = 0;
                requestRange = false;
                Logger.LogDebug("Resume range not satisfiable for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
            }
            catch (Exception ex) when (ex is HttpRequestException request && (request.InnerException is TimeoutException || request.StatusCode is null)
                || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                if (StorageFailureClassifier.IsDiskFull(ex) || downloadSlot.Routing?.CanRetryOnAnotherOrigin == true
                    || !queued && connection.GetDownloadFallback(requestUrl, ex, ct) is not null) throw;
                retryCount++;

                if (retryCount >= maxRetries)
                {
                    Logger.LogError(ex, "Download request failed for {requestUrl} after {attempts} attempts",
                        SanitizeDirectUrl(requestUrl.ToString()), retryCount);
                    throw;
                }

                var wait = retryCount == 1 && FileTransferOrchestrator.IsTransientNetworkException(ex)
                    ? TimeSpan.FromMilliseconds(200)
                    : retryDelay;
                if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.LogDebug(ex, "Retrying download from {host} after {delayMs}ms (retry={retry}, maximum={maximum})",
                        requestUrl.Authority, wait.TotalMilliseconds, retryCount, maxRetries - 1);
                retryWait = wait;
            }
            finally
            {
                if (response is null)
                {
                    try { candidate?.Dispose(); }
                    catch (Exception ex) { Logger.LogDebug(ex, "Could not close the rejected download response."); }
                    finally { downloadSlot.Release(); }
                }
            }

            if (retryWait is { } backoff)
                await WaitForServerAsync(backoff).ConfigureAwait(false);
        }

        Task WaitForServerAsync(TimeSpan wait)
        {
            progress.ReportServerBackoff(wait);
            return Task.Delay(wait, ct);
        }

        const int bufferSize = 64 * 1024;
        EntityTagHeaderValue? responseTag = null;
        int bufferedLength = 0;
        long bytesTransferred = 0;
        byte[]? buffer = null;
        ProgressiveDownloadPipeline? downloadPipeline = null;
        try
        {
            bool bodyCompleted = false;

            try
            {
                long? advertisedTotal = isXubc7Prefix ? response.Content.Headers.ContentLength
                    : response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength;
                long? expectedBodyLength = advertisedTotal - resumeFrom;
                progress.BeginAttempt(resumeFrom, advertisedTotal is > 0 ? advertisedTotal : null);
                responseTag = allowResume ? response.Headers.ETag : null;

                if (isXubc7Prefix && xubc7Range!.ConsumeBufferedAsync is not null &&
                    expectedBodyLength is > 0 and <= _maxBufferedXubc7Bytes &&
                    TryReserveBufferedDownload(ref _bufferedXubc7Downloads, _maxBufferedXubc7Downloads))
                {
                    bufferedLength = (int)expectedBodyLength.Value;
                }
                else if (!isXubc7Prefix && ascfConsumer is not null && allowResume && !requestRange &&
                    expectedBodyLength is > 0 and <= bufferSize && !File.Exists(destinationFilename) &&
                    TryReserveBufferedDownload(ref _bufferedAscfDownloads, _maxBufferedAscfDownloads))
                {
                    bufferedLength = (int)expectedBodyLength.Value;
                }

                int readCapacity = bufferedLength switch { 0 => bufferSize, < bufferSize => bufferedLength + 1, _ => bufferedLength };
                buffer = ArrayPool<byte>.Shared.Rent(readCapacity);

                if (bufferedLength == 0 && allowResume && !requestRange && etagPath is not null)
                    File.Delete(etagPath);

                FileStream? output = bufferedLength > 0 ? null
                    : new FileStream(destinationFilename, requestRange ? FileMode.Append : FileMode.Create,
                        FileAccess.Write, !isXubc7Prefix && (streamConsumer is not null || ascfConsumer is not null)
                            ? FileShare.Read : FileShare.None,
                        bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

                await using (output)
                {
                    if (requestRange && output!.Position != resumeFrom)
                        throw new IOException("The partial download changed before it could be resumed.");

                    if (output is not null && !requestRange && etagPath is not null && IsWireEntityTag(responseTag))
                        await File.WriteAllTextAsync(etagPath, responseTag!.ToString(), ct).ConfigureAwait(false);

                    var stream = new ThrottledDownloadBody(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false),
                        _orchestrator.DownloadBandwidth);

                    if (output is not null)
                    {
                        Func<ProgressiveFileReadStream, CancellationToken, Task>? spoolConsumer = isXubc7Prefix ? null : streamConsumer;
                        if (!isXubc7Prefix && spoolConsumer is null && ascfConsumer is not null)
                            spoolConsumer = (input, token) => ConsumeSpooledAscfAsync(input, ascfConsumer, advertisedTotal, token);

                        if (spoolConsumer is not null)
                        {
                            int recentByteCapacity = allowResume && ascfConsumer is not null && expectedBodyLength is long receivedLength
                                && receivedLength > 0 && receivedLength > bufferSize - resumeFrom
                                && receivedLength <= ProgressiveFileReadStream.MaxRecentByteCapacity - resumeFrom
                                ? (int)receivedLength : 0;
                            downloadPipeline = new ProgressiveDownloadPipeline(destinationFilename,
                                resumeFrom, spoolConsumer, _downloadDecodeLimiter.AcquireContextAsync, ct, recentByteCapacity);
                        }
                    }

                    CancellationToken transferToken = downloadPipeline?.TransferToken ?? ct;
                    TimeSpan noProgressTimeout = readIdleTimeout ?? FileHttpResponseReader.NoProgressTimeout;
                    bool useReadDeadline = noProgressTimeout > TimeSpan.Zero;
                    CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(transferToken);
                    long transferStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    int bufferedBytes = 0;

                    try
                    {
                        while (true)
                        {
                            transferToken.ThrowIfCancellationRequested();

                            int readOffset = bufferedBytes;
                            Memory<byte> readBuffer = readOffset == readCapacity
                                ? new byte[1]
                                : buffer.AsMemory(readOffset, Math.Min(bufferSize, readCapacity - readOffset));
                            ValueTask<int> read = stream.ReadAsync(readBuffer, readCts.Token);
                            bool readPending = !read.IsCompleted;
                            bool deadlineArmed = readPending && useReadDeadline;
                            if (deadlineArmed)
                                readCts.CancelAfter(noProgressTimeout);

                            if (readPending && output is not null && downloadPipeline is not null && readOffset > 0)
                            {
                                bufferedBytes = 0;
                                try
                                {
                                    await output.WriteAsync(buffer.AsMemory(0, readOffset), transferToken).ConfigureAwait(false);
                                    downloadPipeline.Publish(output.Position, buffer.AsSpan(0, readOffset));
                                }
                                catch
                                {
                                    await CancelPendingReadAsync(readCts, read).ConfigureAwait(false);
                                    throw;
                                }
                            }

                            int bytesRead;
                            try
                            {
                                bytesRead = await read.ConfigureAwait(false);
                            }
                            catch (OperationCanceledException ex) when (deadlineArmed && readCts.IsCancellationRequested
                                && !transferToken.IsCancellationRequested)
                            {
                                throw new TimeoutException($"Download stalled for {noProgressTimeout}.", ex);
                            }

                            if (bytesRead == 0)
                            {
                                if (expectedBodyLength is { } bodyLength && bytesTransferred != bodyLength)
                                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "Download body ended before its declared length.");

                                long bodyEnded = System.Diagnostics.Stopwatch.GetTimestamp();
                                TimeSpan bodyDuration = System.Diagnostics.Stopwatch.GetElapsedTime(transferStarted, bodyEnded);
                                downloadSlot.Routing?.Complete(bytesTransferred, bodyDuration, stream.WasBandwidthLimited);
                                downloadSlot.Release();
                                if (timingProfile is not null && bodyEnded > transferStarted)
                                    timingProfile.RecordTicks("download.http_body", bodyEnded - transferStarted);
                                break;
                            }

                            if (deadlineArmed)
                                FileHttpResponseReader.ResetReadDeadline(ref readCts, transferToken);

                            if (readOffset != bufferedBytes)
                                buffer.AsSpan(readOffset, bytesRead).CopyTo(buffer);

                            if (expectedBodyLength is { } limitBytes && bytesTransferred > limitBytes - bytesRead)
                                throw new HttpRequestException(HttpRequestError.InvalidResponse, "Download body exceeded its size limit.");

                            if (queued)
                                MungeBuffer(buffer.AsSpan(bufferedBytes, bytesRead));
                            bufferedBytes += bytesRead;
                            long pacingDeadline = stream.GetPacingDeadline(bytesRead);
                            if (output is not null && (bufferedBytes == readCapacity || (pacingDeadline != 0
                                && downloadPipeline?.WouldUnblockReader(output.Position + bufferedBytes) == true)))
                            {
                                int writeLength = bufferedBytes;
                                bufferedBytes = 0;
                                await output.WriteAsync(buffer.AsMemory(0, writeLength), transferToken).ConfigureAwait(false);
                                downloadPipeline?.Publish(output.Position, buffer.AsSpan(0, writeLength));
                            }

                            bytesTransferred += bytesRead;
                            progress.Report(bytesRead);
                            if (pacingDeadline != 0)
                                await stream.WaitForPacingAsync(pacingDeadline, transferToken).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        readCts.Dispose();

                        if (output is not null && bufferedBytes > 0 && !transferToken.IsCancellationRequested)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, bufferedBytes), transferToken).ConfigureAwait(false);
                            downloadPipeline?.Publish(output.Position, buffer.AsSpan(0, bufferedBytes));
                        }
                    }

                    if (output is not null)
                        await output.FlushAsync(transferToken).ConfigureAwait(false);
                    else
                        transferToken.ThrowIfCancellationRequested();

                    progress.CompleteAttempt(output?.Position ?? bytesTransferred);
                }
                bodyCompleted = true;
            }
            finally
            {
                try
                {
                    using (response)
                        progress.Flush();
                }
                catch (Exception ex) when (!bodyCompleted)
                {
                    Logger.LogDebug(ex, "Could not close the failed download response.");
                }
                finally
                {
                    downloadSlot.Release();
                }
            }

            if (bufferedLength == 0)
                return new(bytesTransferred, downloadPipeline?.CompleteAsync() ?? Task.CompletedTask, isXubc7Prefix, IsBuffered: false);

            var input = new BufferedDownloadInput(this, buffer, bufferedLength, isXubc7Prefix);
            Task completion = ConsumeBufferedDownloadAsync(input,
                ascfConsumer, isXubc7Prefix ? xubc7Range!.ConsumeBufferedAsync : null, ct);
            buffer = null;
            bufferedLength = 0;
            return new(bytesTransferred, completion, isXubc7Prefix, IsBuffered: true);
        }
        catch (Exception ex)
        {
            Exception? abortFailure = null;
            if (downloadPipeline is not null)
            {
                try { await downloadPipeline.AbortAsync(ex).ConfigureAwait(false); }
                catch (Exception failure) { abortFailure = failure; }
            }

            try
            {
                var failure = abortFailure ?? ex;
                bool preservePartial = allowResume && ShouldPreservePartialDownload(failure, ct);
                if (preservePartial && bufferedLength > 0)
                {
                    preservePartial = bytesTransferred > 0 && buffer is not null &&
                        await TrySaveBufferedAscfPrefixAsync(destinationFilename, etagPath, responseTag,
                            buffer.AsMemory(0, (int)bytesTransferred), ct).ConfigureAwait(false);
                }

                if (!preservePartial)
                    TryDeleteDownloadArtifacts(destinationFilename);
                else if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.LogDebug("Preserving partial download for {url} after failure ({type})",
                        SanitizeDirectUrl(requestUrl.AbsoluteUri), failure.GetType().Name);
            }
            catch
            {
                // preserve the original transfer error
            }

            if (abortFailure is not null)
                ExceptionDispatchInfo.Throw(abortFailure);
            throw;
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
            if (bufferedLength > 0)
                ReleaseBufferedDownload(isXubc7Prefix);
        }
    }

    private static bool TryReserveBufferedDownload(ref int active, int maximum)
    {
        if (Interlocked.Increment(ref active) <= maximum)
            return true;

        Interlocked.Decrement(ref active);
        return false;
    }

    private static async Task ConsumeBufferedDownloadAsync(BufferedDownloadInput input, AscfDownloadConsumer? ascfConsumer,
        Func<Stream, CancellationToken, Task>? prefixConsumer, CancellationToken token)
    {
        await using (input.ConfigureAwait(false))
        {
            if (prefixConsumer is not null)
            {
                await Task.Yield();
                await prefixConsumer(input.Stream, token).ConfigureAwait(false);
                return;
            }

            await input.AcquireContextAsync(token).ConfigureAwait(false);
            await ascfConsumer!(input.Stream, input, input.Stream.Length, token).ConfigureAwait(false);
        }
    }

    private sealed class BufferedDownloadInput(FileDownloadManager owner, byte[] body, int length, bool isPrefix)
        : IAscfStreamDecodeScheduler, IAsyncDisposable
    {
        private MemoryStream? _stream = new(body, 0, length, writable: false);
        private byte[]? _body = body;
        private IAsyncDisposable? _context;

        public Stream Stream => _stream ?? throw new ObjectDisposedException(nameof(BufferedDownloadInput));

        public ArrayPool<byte> GetScratchPool(int minimumLength)
            => AscfDownloadBufferPool.ForSize(minimumLength);

        public async ValueTask AcquireContextAsync(CancellationToken token)
            => _context = await owner._downloadDecodeLimiter.AcquireContextAsync(token).ConfigureAwait(false);

        public ValueTask WaitForBytesAsync(long encodedLength, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (encodedLength > length)
                throw new EndOfStreamException("ASCF payload exceeded the downloaded body.");

            return ValueTask.CompletedTask;
        }

        public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken token)
            => owner._downloadDecodeLimiter.AcquireAsync(token);

        public ValueTask DisposeAsync()
        {
            if (_body is not { } buffer)
                return ValueTask.CompletedTask;

            _stream!.Dispose();
            _stream = null;
            _body = null;
            ArrayPool<byte>.Shared.Return(buffer);
            owner.ReleaseBufferedDownload(isPrefix);
            var context = _context;
            _context = null;
            return context?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }

    private static async Task<bool> TrySaveBufferedAscfPrefixAsync(
        string path, string? etagPath, EntityTagHeaderValue? tag, ReadOnlyMemory<byte> prefix, CancellationToken token)
    {
        if (etagPath is null || !IsWireEntityTag(tag))
            return false;

        try
        {
            File.Delete(etagPath);
            await File.WriteAllBytesAsync(path, prefix, token).ConfigureAwait(false);
            await File.WriteAllTextAsync(etagPath, tag!.ToString(), token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    private void ReleaseBufferedDownload(bool isXubc7Prefix)
        => Interlocked.Decrement(ref (isXubc7Prefix ? ref _bufferedXubc7Downloads : ref _bufferedAscfDownloads));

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

    private static void ValidateDownloadResponse(HttpResponseMessage response, long offset, EntityTagHeaderValue? savedTag)
    {
        var headers = response.Content.Headers;
        bool valid = FileHttpResponseReader.HasArchiveContentEncoding(headers, allowWrappedLz4: true);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            valid = valid
                && offset > 0
                && savedTag is not null
                && IsWireEntityTag(response.Headers.ETag)
                && string.Equals(savedTag.Tag, response.Headers.ETag!.Tag, StringComparison.Ordinal)
                && FileHttpResponseReader.GetSinglePartByteRange(headers) is { } range
                && range.From == offset
                && range.Length > offset
                && range.To == range.Length - 1
                && (!headers.ContentLength.HasValue || headers.ContentLength == range.Length - offset);
        }
        else
        {
            valid = valid && response.StatusCode == HttpStatusCode.OK && headers.ContentRange is null;
        }

        if (!valid)
            throw new HttpRequestException("Download response does not match the requested representation and byte range.", null, response.StatusCode);
    }

    private Task StartCompletedDownloadConsumer(
        string path,
        AscfDownloadConsumer? consumer,
        CancellationToken token)
    {
        return consumer is null
            ? Task.CompletedTask
            : ConsumeCompletedDownloadAsync(path, consumer, token);
    }

    private async Task ConsumeCompletedDownloadAsync(
        string path,
        AscfDownloadConsumer consumer,
        CancellationToken token)
    {
        long length = new FileInfo(path).Length;
        var pipeline = new ProgressiveDownloadPipeline(path, length,
            (input, decodeToken) => ConsumeSpooledAscfAsync(input, consumer, length, decodeToken),
            _downloadDecodeLimiter.AcquireContextAsync, token);
        await pipeline.CompleteAsync().ConfigureAwait(false);
    }

    private Task ConsumeSpooledAscfAsync(
        ProgressiveFileReadStream input, AscfDownloadConsumer consumer, long? encodedLength, CancellationToken token)
        => consumer(input, new DownloadAscfDecodeScheduler(input, 0, _downloadDecodeLimiter), encodedLength, token);

    private async Task WaitForDownloadReady(
        DownloadSession session,
        string statusKey,
        QueuedDownloadRequest request,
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
            await waitCancellation.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.WhenAll(readySignal, fallback).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _orchestrator.ClearDownloadRequest(requestId);

            if (!ready)
            {
                // Tell the server we've given up
                _ = TryCancelQueueRequestAsync(session, request.Origin, requestId);
            }
        }

        async Task PollQueueAsync()
        {
            Uri checkUri = LightlessFiles.WithFileFormat(
                LightlessFiles.RequestCheckQueueFullPath(request.Origin, requestId),
                FileTransferOrchestrator.GetDownloadFormat(session.Connection));
            while (true)
            {
                await Task.Delay(_queueReadyFallbackPollInterval, waitCancellation.Token).ConfigureAwait(false);
                JsonElement state;
                try
                {
                    using var response = await SendQueueRequestAsync(session, statusKey, checkUri,
                        request, waitCancellation.Token).ConfigureAwait(false);
                    state = await ReadJsonResponseAsync<JsonElement>(response, "Queue readiness", waitCancellation.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!waitCancellation.IsCancellationRequested && IsTransientQueueCheckFailure(ex))
                {
                    Logger.LogDebug(ex, "Temporary failure checking download queue request {requestId}", requestId);
                    continue;
                }

                if (state.ValueKind == JsonValueKind.True
                    || state.ValueKind == JsonValueKind.Object && state.Deserialize<RequestQueueStateDto>(JsonSerializerOptions.Web)?.Ready == true)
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
        Uri queueOrigin,
        Guid requestId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var resp = await _orchestrator.SendRequestAsync(
                session.Connection,
                HttpMethod.Get,
                LightlessFiles.RequestCancelFullPath(queueOrigin, requestId),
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
        string format = FileTransferOrchestrator.GetDownloadFormat(session.Connection);
        QueuedDownloadRequest? request = null;
        Uri? enqueueUri = null;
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
                request ??= new(transfers, session.Connection.Capabilities.SupportsAscfDownload);
                enqueueUri ??= LightlessFiles.RequestEnqueueFullPath(request.Origin, format);
                using var response = await SendQueueRequestAsync(session, statusKey, enqueueUri, request, ct, downloadSlot)
                    .ConfigureAwait(false);
                requestId = await ReadRequestIdResponseAsync(response, request.Count, ct).ConfigureAwait(false);
            }

            Logger.LogDebug("Queued download {requestId} on {uri} for {count} files", requestId, request.Origin, request.Count);
            using (OperationTimingProfile.MeasureCurrent("download.batch.ready_wait"))
                await WaitForDownloadReady(session, statusKey, request, requestId, ct).ConfigureAwait(false);

            SetStatus(session, statusKey, DownloadStatus.Downloading);
            Uri requestUrl = LightlessFiles.CacheGetFullPath(request.Origin, requestId, format);
            try
            {
                var transfer = await DownloadFileThrottled(
                        requestUrl,
                        tempPath,
                        progress,
                        downloadSlot,
                        ct,
                        session.Connection,
                        DownloadWireKind.QueuedBlock,
                        streamConsumer: streamConsumer)
                    .ConfigureAwait(false);
                return new DownloadConsumerCompletion(transfer.ConsumerCompletion);
            }
            catch (HttpRequestException ex) when (attempt < maxQueueGetAttempts
                && (ex.StatusCode == HttpStatusCode.BadRequest || ex is QueuedDownloadRetryException))
            {
                retryDelay = (ex as QueuedDownloadRetryException)?.Delay;
                progress.BeginAttempt(0);
                Logger.LogDebug(
                    ex,
                    "Queued download request {requestId} for {count} files could not start; requesting a new queue slot.",
                    requestId,
                    request.Count);
            }
        }

        throw new InvalidOperationException("Queued download attempts ended without a result.");
    }

    private async Task DecompressBlockStreamAsync(
        DownloadSession session,
        QueuedDownloadBatch chunk,
        ProgressiveFileReadStream fileBlockStream,
        TextureDownloadOptimizationSession textureOptimization,
        string downloadLabel,
        EncodedFileFormat encodedFormat,
        CancellationToken ct,
        bool skipDecimation)
    {
        using var timing = OperationTimingProfile.MeasureCurrent("download.batch.decompress");
        var status = session.Status[chunk.StatusKey];
        status.BeginProcessing();
        var pending = chunk.Items.ToDictionary(static item => item.Hash, StringComparer.OrdinalIgnoreCase);
        var failed = false;

        try
        {
            var blockReader = new QueuedBlockStreamReader(fileBlockStream, QueuedBlockStreamReader.XorMask);
            while (await blockReader.ReadNextAsync(ct).ConfigureAwait(false) is { } header)
            {
                var (responseHash, fileLengthBytes) = header;
                var payloadStart = blockReader.Position;
                if (!pending.Remove(responseHash, out var requested))
                {
                    await blockReader.DrainEntryAsync(payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                    continue;
                }

                var fileHash = requested.Hash;
                try
                {
                    if (!session.Assets.TryGetValue(fileHash, out var repl))
                    {
                        failed = true;
                        Logger.LogWarning("{dlName}: No replacement mapping for {fileHash}", downloadLabel, fileHash);
                        CompleteOwnedDownload(session, fileHash, DownloadExecutionResult.TransferFailed);
                        await blockReader.DrainEntryAsync(payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                        continue;
                    }

                    var target = GetDownloadTarget(fileHash, repl);
                    var persisted = await DecodeAndPersistQueuedBlockEntryAsync(
                        target, blockReader, fileLengthBytes, session.Downloads[fileHash].ExpectedRawSize,
                        textureOptimization, downloadLabel, encodedFormat,
                        new DownloadAscfDecodeScheduler(fileBlockStream, payloadStart, _downloadDecodeLimiter),
                        session.OptimizationPriority, skipDecimation, ct).ConfigureAwait(false);
                    failed |= !persisted;
                    CompleteOwnedDownload(session, fileHash,
                        persisted ? DownloadExecutionResult.Completed : DownloadExecutionResult.TransferFailed);
                }
                catch (EndOfStreamException)
                {
                    failed = true;
                    Logger.LogWarning("{dlName}: Failure to extract file {fileHash}, stream ended prematurely", downloadLabel, fileHash);
                    CompleteOwnedDownload(session, fileHash, DownloadExecutionResult.TransferFailed);
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failed = true;
                    CompleteOwnedDownload(session, fileHash, ClassifyDownloadFailure(session, e));
                    await TryDrainBlockEntryAsync(blockReader, payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                    Logger.LogWarning(e, "{dlName}: Error during decompression", downloadLabel);
                }
                finally
                {
                    bool transferred = fileLengthBytes > 0 && blockReader.Position - payloadStart == fileLengthBytes;
                    if (transferred)
                        _sessionStats.RecordQueuedSuccess();
                    status.MarkFileProcessed(transferred);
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
            status.DownloadStatus = DownloadStatus.Cancelled;
            throw;
        }
        catch (Exception ex)
        {
            failed = true;
            Logger.LogError(ex, "{dlName}: Error during block file read", downloadLabel);
            if (StorageFailureClassifier.IsDiskFull(ex))
                throw;
            session.RecordFailure(DownloadExecutionFailureKind.Transfer);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                SetStatus(session, chunk.StatusKey, failed || pending.Count != 0 ? DownloadStatus.Failed : DownloadStatus.Completed);
        }
    }

    private async Task<bool> DecodeAndPersistQueuedBlockEntryAsync(
        DownloadFileTarget target,
        Stream fileBlockStream,
        long fileLengthBytes,
        long expectedRawSize,
        TextureDownloadOptimizationSession textureOptimization,
        string downloadLabel,
        EncodedFileFormat encodedFormat,
        IAscfStreamDecodeScheduler scheduler,
        AssetProcessingPriority priority,
        bool skipDecimation,
        CancellationToken ct)
    {
        var stagingPath = CreateCacheStagingPath(target.Hash);
        await using var compression = encodedFormat == EncodedFileFormat.Ascf
            ? textureOptimization.TryBeginDownload(target.Hash, ct) : null;
        try
        {
            ClientAscfCodec.DecodedFile decoded;
            using (OperationTimingProfile.MeasureCurrent("download.batch.decode_file"))
            {
                decoded = await ClientAscfCodec.DecodeBlockPayloadToFileAsync(fileBlockStream, fileLengthBytes, stagingPath,
                    target.Hash, MungeBuffer, encodedFormat, scheduler, ct, compression is null ? null : compression.WriteAsync,
                    expectedRawSize).ConfigureAwait(false);
            }

            if (!AcceptsRawSize(expectedRawSize, decoded.RawSize))
            {
                Logger.LogWarning(
                    "{dlName}: Decompressed size mismatch for {fileHash} (expected {expected}, got {actual})",
                    downloadLabel, target.Hash, expectedRawSize, decoded.RawSize);
                return false;
            }

            if (compression is not null)
                await compression.PrepareAsync(stagingPath, ct).ConfigureAwait(false);

            return await PersistFileToStorageAsync(target, stagingPath, textureOptimization, priority, skipDecimation, ct,
                decoded, compression).ConfigureAwait(false);
        }
        finally
        {
            _fileDbManager.TryDeleteCacheFile(stagingPath);
        }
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
        Func<string, bool>? requiresOriginal = null,
        bool preferXubc7 = false,
        DownloadStateSignal.Observation? observedState = null)
    {
        var state = observedState ?? ObserveDownloadState(ownerUid);
        var assets = BuildAssetPlan(fileReplacement, allowTextureDownscale, requiresOriginal, ct, preferXubc7);
        return PrepareAssetPlanAsync(state, gameObjectHandler, assets, knownTransfersByHash, ct, ownerUid, preferXubc7);
    }

    private async Task<DownloadPreparationResult> PrepareAssetPlanAsync(DownloadStateSignal.Observation observedState, GameObjectHandler? gameObjectHandler,
        Dictionary<string, DownloadAssetRequest> assets, IReadOnlyDictionary<string, DownloadFileTransfer>? knownTransfersByHash,
        CancellationToken ct, string? ownerUid, bool preferXubc7 = false)
    {
        if (IsBlacklisted(ownerUid))
        {
            Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", ownerUid);
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.WaitForStateChange,
                DownloadPreparationWaitReason.MetadataUnavailable,
                [],
                [],
                observedState,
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
                observedState,
                null);
        }

        FileTransferConnection connection = _orchestrator.GetConnection();
        List<DownloadFileTransfer> knownTransfers = new(Math.Min(hashes.Count, knownTransfersByHash?.Count ?? 0));
        DownloadFileTransfer[] discoveredTransfers = [];
        List<string>? missingHashes = null;
        var shouldResolvePending = false;
        int ownerTransferHits;

        using (LightlessProfiler.Measure(ProfileZone.DownloadCacheLookup))
        {
            foreach (var hash in hashes)
            {
                if (knownTransfersByHash?.TryGetValue(hash, out var knownTransfer) == true)
                    knownTransfers.Add(knownTransfer);
                else
                    (missingHashes ??= new(hashes.Count)).Add(hash);
            }

            ownerTransferHits = knownTransfersByHash is not null && missingHashes is not null
                ? ReuseOwnerTransfers(ownerUid, missingHashes, knownTransfers)
                : 0;
            if (ownerTransferHits > 0)
            {
                Interlocked.Add(ref _ownerTransferReuseHits, ownerTransferHits);
            }
        }

        if (missingHashes is { Count: > 0 })
        {
            var derivedAssets = ShouldUseDirectDownloads() && ShouldRequestXubc7DerivedMetadata(connection, preferXubc7) ? assets : null;
            var metadata = await CollectDownloadMetadataAsync(connection, missingHashes, derivedAssets, ct)
                .ConfigureAwait(false);
            if (metadata.AddedForbidden)
            {
                shouldResolvePending = true;
            }

            discoveredTransfers = [.. metadata.TransfersByHash.Values];
        }

        if (!ReferenceEquals(observedState.Signal, DownloadState) && observedState.HasChanged)
            return WaitForOwner(observedState);

        var transferCount = knownTransfers.Count + discoveredTransfers.Length;
        if (transferCount > 0)
        {
            if (ownerTransferHits == transferCount && ObserveOwnerDownloads(ownerUid) is { } ownerState)
                return WaitForOwner(ownerState);

            IReadOnlyList<DownloadFileTransfer> transfers = knownTransfers.Count == 0 ? discoveredTransfers : knownTransfers;
            if (knownTransfers.Count > 0 && discoveredTransfers.Length > 0)
                transfers = [.. knownTransfers, .. discoveredTransfers];

            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ExecuteTransfers,
                DownloadPreparationWaitReason.None,
                transfers,
                discoveredTransfers,
                observedState,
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
                discoveredTransfers,
                observedState,
                connection);
        }

        if (ObserveOwnerDownloads(ownerUid) is { } activeOwner)
            return WaitForOwner(activeOwner);

        return new DownloadPreparationResult(
            DownloadPreparationDisposition.WaitForStateChange,
            DownloadPreparationWaitReason.MetadataUnavailable,
            [],
            discoveredTransfers,
            observedState,
            connection);

        DownloadPreparationResult WaitForOwner(DownloadStateSignal.Observation activeState)
            => new(DownloadPreparationDisposition.WaitForStateChange, DownloadPreparationWaitReason.DownloadInProgress,
                [], discoveredTransfers, ReferenceEquals(observedState.Signal, DownloadState) ? activeState : observedState, connection);
    }

    private enum DownloadMetadataMode { Original, Xubc7, Xubc7MipRanges }

    private async Task<(Dictionary<string, DownloadFileTransfer> TransfersByHash, bool AddedForbidden)> CollectDownloadMetadataAsync(
        FileTransferConnection connection,
        IReadOnlyList<string> missingHashes,
        IReadOnlyDictionary<string, DownloadAssetRequest>? assets,
        CancellationToken ct)
    {
        Dictionary<string, DownloadFileTransfer> transfers = new(missingHashes.Count, StringComparer.OrdinalIgnoreCase);
        string? preferredRegion = connection.Session.Server.PreferredDownloadRegionId;
        Dictionary<DownloadMetadataMode, List<DownloadMetadataCache.Request>>? owned = null;
        List<Task<DownloadMetadata?>>? joinedRequests = null;
        var trackDerivedInterest = connection.Capabilities.DownloadPlanVersion == DownloadPlanDto.ContractVersion;
        var addedForbidden = false;
        var cacheHits = 0;
        var joinedCount = 0;
        var fetchedCount = 0;
        Task? fetch = null;

        try
        {
            foreach (var hash in missingHashes)
            {
                ct.ThrowIfCancellationRequested();
                var mode = assets?.GetValueOrDefault(hash) switch
                {
                    { CanUseXubc7: true, OutputPolicy.IsFull: false } when trackDerivedInterest => DownloadMetadataMode.Xubc7MipRanges,
                    { CanUseXubc7: true } => DownloadMetadataMode.Xubc7,
                    _ => DownloadMetadataMode.Original,
                };
                bool derived = mode != DownloadMetadataMode.Original;
                DownloadMetadataCache.Key metadataCacheKey = new(hash, connection.Id,
                    derived ? connection.Capabilities.Xubc7DerivedProfile : null, mode == DownloadMetadataMode.Xubc7MipRanges);

                var lookup = _downloadMetadata.GetOrCreate(metadataCacheKey, preferredRegion, derived && trackDerivedInterest ? ct : null);
                if (lookup.Metadata is { } cachedMetadata)
                {
                    cacheHits++;
                    ConsumeDownloadMetadata(connection, cachedMetadata, transfers, ref addedForbidden);
                    continue;
                }

                if (lookup.OwnedRequest is { } request)
                {
                    ref var batch = ref CollectionsMarshal.GetValueRefOrAddDefault(owned ??= [], mode, out _);
                    (batch ??= []).Add(request);
                    continue;
                }

                joinedCount++;
                (joinedRequests ??= []).Add(lookup.SharedCompletion!);
            }

            if (owned is not null)
            {
                fetch = FetchOwnedDownloadMetadataAsync(connection, owned, ct);
                await fetch.WaitAndObserveAsync(ct).ConfigureAwait(false);
                foreach (var batch in owned.Values)
                {
                    foreach (var request in batch)
                    {
                        if (await request.Completion.ConfigureAwait(false) is not { } metadata)
                            continue;

                        fetchedCount++;
                        ConsumeDownloadMetadata(connection, metadata, transfers, ref addedForbidden);
                    }
                }
            }
        }
        finally
        {
            if (fetch is null && owned is not null) ReleaseMetadataClaims(owned);
        }

        if (joinedRequests is not null)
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

        if (addedForbidden)
        {
            DownloadState.Publish();
        }

        return (transfers, addedForbidden);
    }

    private async Task FetchOwnedDownloadMetadataAsync(
        FileTransferConnection connection,
        Dictionary<DownloadMetadataMode, List<DownloadMetadataCache.Request>> owned,
        CancellationToken ct)
    {
        try
        {
            if (owned.Count == 1)
            {
                var (mode, requests) = owned.First();
                await FetchOwnedDownloadMetadataBatchAsync(connection, requests, mode, ct).ConfigureAwait(false);
                return;
            }

            using var fetchCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var fetches = owned.Select(batch =>
                FetchOwnedDownloadMetadataBatchAsync(connection, batch.Value, batch.Key, fetchCancellation.Token)).ToArray();
            try
            {
                await foreach (var fetch in Task.WhenEach(fetches).ConfigureAwait(false))
                    await fetch.ConfigureAwait(false);
            }
            catch
            {
                await Task.WhenAll(fetchCancellation.CancelAsync(), Task.WhenAll(fetches))
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
        }
        finally
        {
            ReleaseMetadataClaims(owned);
        }
    }

    private static void ReleaseMetadataClaims(Dictionary<DownloadMetadataMode, List<DownloadMetadataCache.Request>> owned)
    {
        foreach (var batch in owned.Values)
            foreach (var request in batch)
                request.Dispose();
    }

    private async Task FetchOwnedDownloadMetadataBatchAsync(
        FileTransferConnection connection,
        List<DownloadMetadataCache.Request> ownedHashes,
        DownloadMetadataMode mode,
        CancellationToken ct)
    {
        var hashes = new List<string>(ownedHashes.Count);
        var unresolved = new Dictionary<string, DownloadMetadataCache.Request>(ownedHashes.Count, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, DownloadFileInterest>? interests = null;
        foreach (var request in ownedHashes)
        {
            var hash = request.Hash;
            hashes.Add(hash);
            unresolved.Add(hash, request);
            if (request.Interest is { } interest)
                (interests ??= new(StringComparer.OrdinalIgnoreCase)).Add(hash, interest);
        }
        using var snapshotLifetime = interests is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(connection.Session.Lifetime)
            : null;
        snapshotLifetime?.CancelAfter(FileHttpResponseReader.NoProgressTimeout);
        var fetchedResponse = await FetchFileMetadataAsync(
                    connection,
                    new DownloadPlanRequestDto(hashes, ownedHashes[0].PreferredRegion)
                    {
                        Xubc7MipRanges = mode == DownloadMetadataMode.Xubc7MipRanges,
                    },
                    snapshotLifetime?.Token ?? ct,
                    requestDerivedMetadata: mode != DownloadMetadataMode.Original,
                    streamUpdates: interests is not null,
                    interests: interests)
            .ConfigureAwait(false);
        foreach (var dto in fetchedResponse.Files)
        {
            if (string.IsNullOrWhiteSpace(dto.Hash) || !unresolved.Remove(dto.Hash, out var request))
                continue;

            var pendingRoute = fetchedResponse.PendingRoutes?.GetValueOrDefault(dto.Hash)?.Task;
            request.Complete(dto, fetchedResponse.Routing, pendingRoute);
        }

        foreach (var request in unresolved.Values)
            request.Complete(null);
    }

    private async Task DownloadFilesInternal(DownloadRequest request, FileDownloadDeduplicator.Demand demand)
    {
        var session = request.Session;
        var ct = demand.Token;
        var sharedDownloads = await DownloadOwnedFilesAsync(request, demand).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        request.TransfersFinished?.TrySetResult();

        if (sharedDownloads is not null)
        {
            DownloadExecutionResult[] outcomes;
            using (OperationTimingProfile.MeasureCurrent("download.manager.dedup_wait"))
                outcomes = await Task.WhenAll(sharedDownloads).WaitAsync(ct).ConfigureAwait(false);
            var failed = 0;
            foreach (var result in outcomes)
            {
                session.RecordFailure(result.FailureKind);
                if (!result.NoFailureRecorded) failed++;
            }

            if (failed > 0)
                Logger.LogWarning("Download session {session} for {name} had {failed} of {total} shared downloads fail",
                    session.Id, session.ObjectName, failed, outcomes.Length);
        }

        ClearDownload(session);
    }

    private async Task<List<Task<DownloadExecutionResult>>?> DownloadOwnedFilesAsync(
        DownloadRequest request, FileDownloadDeduplicator.Demand demand)
    {
        var session = request.Session;
        var ct = demand.Token;
        var skipDecimation = request.SkipDecimation;

        var allowDirectDownloads = ShouldUseDirectDownloads();
        var allowDerivedDownloads = allowDirectDownloads && ShouldRequestXubc7DerivedMetadata(session.Connection);

        List<DirectDownload>? directDownloads = null;
        List<DownloadFileTransfer>? batchDownloads = null;
        List<(DownloadFileTransfer File, Task<DownloadDerivedRoute?> Route, Xubc7TextureOutputPolicy Policy)>? pendingDownloads = null;
        List<Task<DownloadExecutionResult>>? waitTasks = null;
        long expectedStorageBytes = 0;
        int cached = 0;

        foreach (var (hash, file) in session.Downloads)
        {
            if (ct.IsCancellationRequested) break;
            var download = file.Transfer;
            bool hasAsset = session.Assets.TryGetValue(hash, out var asset);
            Task<DownloadDerivedRoute?>? pendingRoute = null;
            DownloadFileDerivedDto? derivedFile = null;
            if (asset.CanUseXubc7 && (allowDerivedDownloads || allowDirectDownloads && asset.PreferXubc7
                    && ShouldRequestXubc7DerivedMetadata(session.Connection, preferXubc7: true)))
            {
                var route = download.GetCompletedDerivedRoute(out pendingRoute);
                if (pendingRoute is null)
                {
                    download = download.WithDerivedRoute(route);
                    derivedFile = FindXubc7DirectFile(session.Connection, download);
                }
            }

            string claimKey = hasAsset ? asset.GetClaimKey(hash, pendingRoute is not null || derivedFile is not null) : hash;
            var claim = _downloadDeduplicator.Claim(claimKey, demand);
            if (claim.IsRetiring)
            {
                try
                {
                    claim = await _downloadDeduplicator.ClaimAfterRetirementAsync(claimKey, demand, claim).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
            if (!claim.IsOwner)
            {
                (waitTasks ??= []).Add(claim.Completion);
                continue;
            }

            var extension = string.IsNullOrWhiteSpace(asset.Extension) ? null : asset.Extension;
            session.OwnedDownloads[hash] = new(claimKey, extension, claim);
            if (extension is not null)
                _assetReadinessService.MarkInFlight(hash, extension);

            if (request.RecheckLocalCache && hasAsset && FindLocalDownload(hash, asset) is not null)
            {
                CompleteOwnedDownload(session, hash, DownloadExecutionResult.Completed);
                cached++;
                continue;
            }

            if (pendingRoute is not null)
                (pendingDownloads ??= []).Add((download, pendingRoute, asset.OutputPolicy));
            else if (allowDirectDownloads && (derivedFile is not null || HasCanonicalDirectDownloadCandidate(download)))
                (directDownloads ??= []).Add(new(download, derivedFile is null ? null : new(derivedFile, asset.OutputPolicy)));
            else if (HasQueuedDownloadRoute(download))
                (batchDownloads ??= []).Add(download);
            else
            {
                CompleteOwnedDownload(session, hash, DownloadExecutionResult.TransferFailed);
                continue;
            }

            expectedStorageBytes = StorageCapacityPolicy.AddDownloadWorkingSet(expectedStorageBytes, download.Total, file.ExpectedRawSize);
        }

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            var shared = waitTasks?.Count ?? 0;
            var direct = directDownloads?.Count ?? 0;
            var queued = batchDownloads?.Count ?? 0;
            var pending = pendingDownloads?.Count ?? 0;
            var unroutable = session.Downloads.Count - direct - queued - pending - shared - cached;
            LogDownloadPlan(Logger, session.Id, session.ObjectName, direct, queued, pending, shared, unroutable);
        }

        if (session.OwnedDownloads.IsEmpty)
        {
            PublishDownloadStarted(session);
            return waitTasks;
        }

        session.ExpectedStorageBytes = expectedStorageBytes;
        IDisposable? storageReservation = null;
        if (session.ExpectedStorageBytes > 0
            && !_storageCapacity.TryReserve(session.ExpectedStorageBytes, out storageReservation))
        {
            Logger.LogWarning(
                "Download blocked because storage capacity is insufficient ({requiredBytes} estimated bytes)",
                session.ExpectedStorageBytes);
            session.RecordFailure(DownloadExecutionFailureKind.StorageUnavailable);
            CompleteUnfinishedDownloads(session, DownloadExecutionResult.StorageUnavailable);
            return null;
        }

        using var storageReservationScope = storageReservation;
        if (directDownloads is not null)
            OrderDirectDownloadsBySize(directDownloads);

        var slots = TransferConcurrencyLimits.ClampParallelDownloads(_configService.Current.ParallelDownloads);
        var batchChunks = batchDownloads is null ? [] : QueuedDownloadBatch.Create(batchDownloads, slots);

        session.Status.Clear();
        session.Progress.Clear();

        foreach (var download in CollectionsMarshal.AsSpan(directDownloads))
            session.Status[GetDirectDownloadStatusKey(download.File)] = new(session.Progress, DownloadStatus.WaitingForSlot, download.Size, 1);

        foreach (var pending in CollectionsMarshal.AsSpan(pendingDownloads))
            session.Status[GetDirectDownloadStatusKey(pending.File)] = new(session.Progress, DownloadStatus.Initializing, pending.File.Total, 1);

        foreach (var chunk in batchChunks)
            session.Status[chunk.StatusKey] = new(session.Progress, DownloadStatus.WaitingForQueue,
                chunk.Items.Sum(static file => file.Total), chunk.Items.Count);

        PublishDownloadStarted(session);

        var textureOptimization = _textureDownloadOptimizationService.CreateSession(
            request.Replacements, !request.SkipDownscale, session.OptimizationPriority, session.Assets);

        // allow some extra workers so downloads can continue while earlier items decompress.
        var workers = new ParallelOptions
        {
            MaxDegreeOfParallelism = TransferConcurrencyLimits.GetDownloadDispatchWindow(slots),
        };
        var transferCompletions = new TrackedTaskCollection(ignoreCanceled: true);
        var profile = OperationTimingProfile.Current;
        var dispatchStarted = profile is null ? 0 : OperationTimingProfile.GetTimestamp();

        // batch downloads
        Task batchTask = batchChunks.Length == 0
            ? Task.CompletedTask
            : Parallel.ForEachAsync(batchChunks, workers, (chunk, _) => RunQueuedBatchAsync(chunk));

        // direct downloads
        Task directTask = directDownloads is null
            ? Task.CompletedTask
            : Parallel.ForEachAsync(directDownloads, workers, (item, _) => RunDirectAsync(item));

        Task pendingTask = pendingDownloads is null
            ? Task.CompletedTask
            : Parallel.ForEachAsync(Task.WhenEach(pendingDownloads.Select(ResolvePendingRouteAsync)), workers,
                async (ready, _) =>
                {
                    if (await ready.ConfigureAwait(false) is { } item)
                        await RunDirectAsync(item).ConfigureAwait(false);
                });

        try
        {
            await (batchDownloads is null && pendingDownloads is null
                    ? directTask
                    : Task.WhenAll((ReadOnlySpan<Task>)[batchTask, directTask, pendingTask]))
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                profile?.RecordElapsed("download.manager.transfer", dispatchStarted);
                using var processingTiming = profile?.Measure("download.manager.processing_wait") ?? default;
                await transferCompletions.DrainAsync().ConfigureAwait(false);
            }
            finally
            {
                textureOptimization.Flush(ct);
            }
        }

        ct.ThrowIfCancellationRequested();
        CompleteUnfinishedDownloads(session, DownloadExecutionResult.TransferFailed);
        return waitTasks;

        async ValueTask RunQueuedBatchAsync(QueuedDownloadBatch chunk)
        {
            var lifetime = new FileDownloadDeduplicator.BatchLifetime(chunk.Items.Count);
            var token = lifetime.Token;
            foreach (var file in chunk.Items)
                session.OwnedDownloads[file.Hash].Claim.Operation!.JoinBatch(lifetime);
            try
            {
                await ProcessBatchChunkAsync(session, chunk, textureOptimization, transferCompletions, token,
                    skipDecimation, lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // This body has no remaining viewers.
            }
        }

        async ValueTask RunDirectAsync(DirectDownload item)
        {
            var token = session.OwnedDownloads[item.File.Hash].Claim.WorkToken;
            try
            {
                token.ThrowIfCancellationRequested();
                await ProcessDirectAsync(session, item, textureOptimization, transferCompletions, token, skipDecimation)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                SetStatus(session, GetDirectDownloadStatusKey(item.File), DownloadStatus.Cancelled);
                CompleteOwnedDownload(session, item.File.Hash, DownloadExecutionResult.TransferFailed);
            }
        }

        async Task<DirectDownload?> ResolvePendingRouteAsync(
            (DownloadFileTransfer File, Task<DownloadDerivedRoute?> Route, Xubc7TextureOutputPolicy Policy) pending)
        {
            var token = session.OwnedDownloads[pending.File.Hash].Claim.WorkToken;
            try
            {
                var route = await pending.Route.WaitAsync(token).ConfigureAwait(false);
                var download = pending.File.WithDerivedRoute(route);
                return new(download, FindXubc7DirectFile(session.Connection, download) is { } derived ? new(derived, pending.Policy) : null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                SetStatus(session, GetDirectDownloadStatusKey(pending.File), DownloadStatus.Cancelled);
                CompleteOwnedDownload(session, pending.File.Hash, DownloadExecutionResult.TransferFailed);
                return null;
            }
        }
    }

    private void PublishDownloadStarted(DownloadSession session)
    {
        lock (session.DisplaySync)
        {
            if (session.DisplayState != DownloadDisplayState.Pending || string.IsNullOrWhiteSpace(session.SessionKey))
                return;

            session.DisplayState = DownloadDisplayState.Started;
            Mediator.Queue(new DownloadStartedMessage(session.SessionKey, session.Handler, session.ObjectName,
                session.Status, session.Progress, session.OwnerUid), executionGuard: null);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, SkipEnabledCheck = true,
        Message = "Download session {session} planned for {name} (direct={direct}, queued={queued}, pendingRoute={pendingRoute}, shared={shared}, unroutable={unroutable})")]
    private static partial void LogDownloadPlan(ILogger logger, Guid session, string name, int direct, int queued,
        int pendingRoute, int shared, int unroutable);

    private async Task ProcessBatchChunkAsync(
        DownloadSession session,
        QueuedDownloadBatch chunk,
        TextureDownloadOptimizationSession textureOptimization,
        TrackedTaskCollection transferCompletions,
        CancellationToken ct,
        bool skipDecimation,
        FileDownloadDeduplicator.BatchLifetime? lifetime = null)
    {
        using var timing = OperationTimingProfile.MeasureCurrent("download.batch.transfer");
        var statusKey = chunk.StatusKey;
        string? blockPath = null;
        var downloadLabel = statusKey;
        var encodedFormat = session.Connection.Capabilities.SupportsAscfDownload
            ? EncodedFileFormat.Ascf
            : EncodedFileFormat.WrappedLz4;

        var decompressionQueued = false;
        var unfinishedResult = DownloadExecutionResult.TransferFailed;

        try
        {
            var blockFile = blockPath = _fileDbManager.GetDownloadArtifactPath(Guid.NewGuid().ToString("N"), "blk");
            downloadLabel = Path.GetFileName(blockFile);
            var progress = CreateDownloadProgress(session, statusKey);

            var decompression = await DownloadQueuedBlockFileAsync(
                    session,
                    statusKey,
                    chunk.Items,
                    blockFile,
                    progress,
                    (stream, token) => DecompressBlockStreamAsync(session, chunk, stream, textureOptimization,
                        downloadLabel, encodedFormat, token, skipDecimation),
                    ct)
                .ConfigureAwait(false);

            transferCompletions.Add(ObserveCompletionAsync(decompression.Completion));
            decompressionQueued = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(session, statusKey, DownloadStatus.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            unfinishedResult = ClassifyDownloadFailure(session, ex);
            session.RecordFailure(unfinishedResult.FailureKind);
            Logger.LogWarning(ex, "{dlName}: Error during batch chunk processing", downloadLabel);
            foreach (var item in chunk.Items)
                _sessionStats.RecordQueuedFailure(item.Hash, ex.GetType().Name, ex.Message);
            SetStatus(session, statusKey, DownloadStatus.Failed);
        }
        finally
        {
            if (!decompressionQueued)
            {
                if (session.Status.TryGetValue(statusKey, out var status)
                    && status.DownloadStatus is not (DownloadStatus.Failed or DownloadStatus.Cancelled))
                {
                    status.DownloadStatus = DownloadStatus.Failed;
                }
                await FinishBatchAsync(unfinishedResult).ConfigureAwait(false);
            }
        }

        async Task ObserveCompletionAsync(Task completion)
        {
            var result = DownloadExecutionResult.TransferFailed;
            try
            {
                await completion.ConfigureAwait(false);
            }
            catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
            {
                result = ClassifyDownloadFailure(session, ex);
                session.RecordFailure(result.FailureKind);
            }
            finally
            {
                await FinishBatchAsync(result).ConfigureAwait(false);
            }
        }

        async ValueTask FinishBatchAsync(DownloadExecutionResult result)
        {
            _fileDbManager.TryDeleteCacheFile(blockPath);
            foreach (var item in chunk.Items)
                CompleteOwnedDownload(session, item.Hash, result);
            if (lifetime is not null)
                await lifetime.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<DownloadConsumerCompletion> DownloadDirectWithShardFailoverAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        string statusKey,
        string tempFilename,
        DownloadProgress progress,
        CancellationToken ct,
        AscfDownloadConsumer? ascfConsumer = null)
    {
        using var timing = OperationTimingProfile.MeasureCurrent("download.direct.transfer");
        IReadOnlyList<DownloadRouteCandidate> alternatives = [];
        string? preferredRegion = session.Connection.Session.Server.PreferredDownloadRegionId;
        string format = FileTransferOrchestrator.GetDownloadFormat(session.Connection);
        HashSet<Uri>? attempted = null;
        List<string>? gatewayUrls = null;
        Exception? lastFailure = null;

        (FileGenerationSnapshot File, DirectDownloadResumeState State)? verifiedResume = null;
        async ValueTask<DirectDownloadResumeState> PrepareResumeAsync()
        {
            var saved = await ReadSavedResumeAsync(tempFilename, ct).ConfigureAwait(false);
            if (saved.Offset == 0)
                return saved;

            if (!string.Equals(format, LightlessFiles.FileFormatAscf, StringComparison.Ordinal))
                return saved.Validator is null ? DirectDownloadResumeState.Restart : saved;

            var hasGeneration = FileGenerationIdentityReader.TryRead(tempFilename, out var generation, verifiedResume?.File.Identity);
            if (hasGeneration && generation.Length != saved.Offset)
                return DirectDownloadResumeState.Restart;

            if (hasGeneration && verifiedResume is { } verified && generation == verified.File
                && Equals(saved.Validator, verified.State.Validator))
                return verified.State;

            verifiedResume = null;
            var state = await TryPrepareAscfResumeStateAsync(tempFilename, saved, directDownload.Hash, ct).ConfigureAwait(false);
            if (hasGeneration && state.Offset == saved.Offset)
            {
                if (!generation.IsCurrent(tempFilename))
                    return DirectDownloadResumeState.Restart;

                if (!state.IsComplete)
                    verifiedResume = (generation, state);
            }

            return state;
        }

        async Task<DownloadConsumerCompletion?> TryCandidatesAsync(List<DownloadRouteCandidate> candidates, DownloadRouteKind kind,
            int? maxAttempts = null, bool preferredOnly = false)
        {
            int remaining = candidates.Count;
            if (attempted is not null)
                foreach (var candidate in candidates)
                    if (attempted.Contains(candidate.RequestUri)) --remaining;

            var attempts = 0;
            while (remaining > 0)
            {
                if (maxAttempts.HasValue && attempts >= maxAttempts.Value)
                    break;
                DownloadRouteSelection selection = new(directDownload.Total, kind, directDownload.Routing, preferredRegion)
                {
                    Attempted = attempted,
                };
                if (preferredOnly && !_shardHealthTracker.HasPreferredCandidates(candidates, selection)) return null;

                var resume = await PrepareResumeAsync().ConfigureAwait(false);
                progress.BeginAttempt(resume.Offset);
                if (resume.IsComplete)
                {
                    progress.CompleteAttempt(resume.Offset);
                    Logger.LogDebug("{hash}: Reusing complete ASCF direct download temp file ({bytes} bytes)",
                        directDownload.Hash, resume.Offset);
                    return new DownloadConsumerCompletion(StartCompletedDownloadConsumer(tempFilename, ascfConsumer, ct));
                }

                SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                await using var downloadSlot = await AcquireSlotAsync(session, ct).ConfigureAwait(false);
                var reservation = preferredOnly
                    ? _shardHealthTracker.TryReservePreferred(candidates, selection, alternatives)
                    : _shardHealthTracker.Reserve(candidates, selection, alternatives);
                if (reservation is null) return null;
                downloadSlot.Routing = reservation;
                var candidate = reservation.Candidate;
                --remaining;
                attempts++;

                var requestUri = candidate.RequestUri;

                try
                {
                    DownloadTransferResult transfer = await DownloadFileThrottled(
                                requestUri,
                                tempFilename,
                                progress,
                                downloadSlot,
                                ct,
                                session.Connection,
                                DownloadWireKind.ResumableDirect,
                                preparedResume: resume,
                                ascfConsumer: ascfConsumer)
                            .ConfigureAwait(false);
                    _sessionStats.RecordDirectSuccess(transfer.BytesTransferred);
                    return new DownloadConsumerCompletion(transfer.ConsumerCompletion);
                }
                catch (Exception ex)
                {
                    if (!ShouldRecordDirectDownloadFailure(ex, ct) || StorageFailureClassifier.IsDiskFull(ex))
                        throw;

                    lastFailure = ex;
                    if (session.Connection.GetDownloadFallback(requestUri, ex, ct) is { } gateway)
                        (gatewayUrls ??= []).Add(gateway.ToString());
                    RecordDirectRouteFailure(directDownload.Hash, candidate, ex, ct);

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

                    (attempted ??= []).Add(requestUri);

                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("Direct download attempt for {hash} failed on {host} (route={route}, status={status}, error={error})",
                            directDownload.Hash, requestUri.Authority, kind, (ex as HttpRequestException)?.StatusCode, ex.GetType().Name);
                }
            }

            return null;
        }

        async Task<DownloadConsumerCompletion?> TryRoutesAsync()
        {
            var hasCandidates = BuildCandidates(directDownload.HasFileDirectUrls, format);
            var pullCandidates = BuildCandidates(directDownload.PullThroughDirectUrls, format);
            alternatives = hasCandidates is not null && pullCandidates is not null
                ? [.. hasCandidates, .. pullCandidates]
                : hasCandidates ?? pullCandidates ?? (IReadOnlyList<DownloadRouteCandidate>)[];

            if (preferredRegion is not null && directDownload.Routing is not null)
            {
                if (hasCandidates is not null
                    && await TryCandidatesAsync(hasCandidates, DownloadRouteKind.Cached, preferredOnly: true).ConfigureAwait(false) is { } cached)
                    return cached;
                if (pullCandidates is not null
                    && await TryCandidatesAsync(pullCandidates, DownloadRouteKind.PullThrough, preferredOnly: true).ConfigureAwait(false) is { } pull)
                    return pull;
            }

            if (hasCandidates is not null && pullCandidates is not null)
            {
                if (!_shardHealthTracker.HasAvailableCandidate(hasCandidates) && _shardHealthTracker.HasAvailableCandidate(pullCandidates))
                {
                    var completion = await TryCandidatesAsync(pullCandidates, DownloadRouteKind.PullThrough).ConfigureAwait(false);
                    if (completion is not null) return completion.Value;
                }

                var seedPercent = GetPullThroughSeedPercent(hasCandidates.Count, pullCandidates.Count);
                if (Random.Shared.Next(100) < seedPercent && _shardHealthTracker.HasAvailableCandidate(pullCandidates))
                {
                    var completion = await TryCandidatesAsync(pullCandidates, DownloadRouteKind.PullThrough, maxAttempts: 1).ConfigureAwait(false);
                    if (completion is not null) return completion.Value;
                }
            }

            if (hasCandidates is not null)
            {
                var completion = await TryCandidatesAsync(hasCandidates, DownloadRouteKind.Cached).ConfigureAwait(false);
                if (completion is not null)
                    return completion.Value;
            }

            if (pullCandidates is not null)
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
            return gateways is null ? null : await TryCandidatesAsync(gateways, DownloadRouteKind.Cached).ConfigureAwait(false);
        }

        var result = await TryRoutesAsync().ConfigureAwait(false);
        if (result is not null) return result.Value;

        if (attempted is not null
            && await RefreshDirectDownloadRoutesAsync(session.Connection, directDownload.Hash, attempted, ct).ConfigureAwait(false) is { } refreshed)
        {
            directDownload = refreshed;
            result = await TryRoutesAsync().ConfigureAwait(false);
            if (result is not null) return result.Value;
        }

        if (lastFailure != null)
            throw lastFailure;

        throw new InvalidDataException("No direct download candidates were available.");
    }

    private static bool HasCanonicalDirectDownloadCandidate(DownloadFileTransfer download)
        => !string.IsNullOrEmpty(download.DirectDownloadUrl)
            || download.HasFileDirectUrls.Count > 0
            || download.PullThroughDirectUrls.Count > 0;

    private static bool HasQueuedDownloadRoute(DownloadFileTransfer download)
        => Uri.TryCreate(download.QueueDownloadUrl, UriKind.Absolute, out var uri) && LightlessFiles.IsDownloadUri(uri);

    internal static void OrderDirectDownloadsBySize(List<DirectDownload> downloads)
    {
        downloads.Sort(static (left, right) =>
        {
            int sizeOrder = right.Size.CompareTo(left.Size);
            return sizeOrder != 0 ? sizeOrder : StringComparer.OrdinalIgnoreCase.Compare(left.File.Hash, right.File.Hash);
        });
    }

    private static DownloadFileDerivedDto? FindXubc7DirectFile(FileTransferConnection connection, DownloadFileTransfer transfer,
        DownloadFileDerivedDto? completedFile = null)
    {
        var file = transfer.FindDerivedFile(LightlessFiles.Derived_Xubc7, connection.Capabilities.Xubc7DerivedProfile, completedFile)
            ?? transfer.FindDerivedFile(LightlessFiles.Derived_Xubc7, string.Empty, completedFile);
        return file is { Size: > 0, DirectUrls.Count: > 0 } ? file : null;
    }

    private async Task ProcessDirectAsync(
        DownloadSession session,
        DirectDownload item,
        TextureDownloadOptimizationSession textureOptimization,
        TrackedTaskCollection transferCompletions,
        CancellationToken ct,
        bool skipDecimation)
    {
        var directDownload = item.File;
        var directStatusKey = GetDirectDownloadStatusKey(directDownload);
        if (!session.Assets.TryGetValue(directDownload.Hash, out var repl))
        {
            Logger.LogWarning("{hash}: No replacement data found for direct download.", directDownload.Hash);
            SetStatus(session, directStatusKey, DownloadStatus.Failed);
            CompleteOwnedDownload(session, directDownload.Hash, DownloadExecutionResult.TransferFailed);
            return;
        }

        bool allowDirect = ShouldUseDirectDownloads();
        bool hasCanonicalRoute = allowDirect && HasCanonicalDirectDownloadCandidate(directDownload);
        if (allowDirect && item.Derived is { } derived && ShouldRequestXubc7DerivedMetadata(session.Connection, repl.PreferXubc7))
        {
            SetStatus(session, directStatusKey, DownloadStatus.WaitingForSlot);
            await ProcessXubc7WithFallbackAsync(session, directDownload, derived, textureOptimization,
                transferCompletions, ProcessOriginalAsync, ct).ConfigureAwait(false);
            return;
        }

        await ProcessOriginalAsync().ConfigureAwait(false);

        Task ProcessOriginalAsync()
        {
            if (hasCanonicalRoute)
                return ProcessCanonicalDirectAsync(session, directDownload, repl, textureOptimization, transferCompletions, ct,
                    skipDecimation, directStatusKey);

            if (!HasQueuedDownloadRoute(directDownload))
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.LogDebug("Download session {session} has no usable original route for {hash} (directEnabled={directEnabled})",
                        session.Id, directDownload.Hash, allowDirect);
                SetStatus(session, directStatusKey, DownloadStatus.Failed);
                CompleteOwnedDownload(session, directDownload.Hash, DownloadExecutionResult.TransferFailed);
                return Task.CompletedTask;
            }

            SetStatus(session, directStatusKey, DownloadStatus.WaitingForQueue);
            return ProcessBatchChunkAsync(session, new QueuedDownloadBatch(directStatusKey, [directDownload]), textureOptimization,
                transferCompletions, ct, skipDecimation);
        }
    }

    private async Task ProcessCanonicalDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        DownloadAssetRequest repl,
        TextureDownloadOptimizationSession textureOptimization,
        TrackedTaskCollection transferCompletions,
        CancellationToken ct,
        bool skipDecimation,
        string directStatusKey)
    {
        var progress = CreateDownloadProgress(session, directStatusKey);
        string? artifactPath = null;
        var completionDeferred = false;
        Exception? terminalFailure = null;
        var unfinishedResult = DownloadExecutionResult.TransferFailed;

        try
        {
            var tempFilename = artifactPath = _fileDbManager.GetDownloadArtifactPath(session.OwnedDownloads[directDownload.Hash].Key,
                GetDirectDownloadTempExtension(session.Connection));
            var target = GetDownloadTarget(directDownload.Hash, repl);
            AscfDownloadConsumer? streamConsumer = session.Connection.Capabilities.SupportsAscfDownload
                ? (encodedStream, scheduler, _, token) => DecodeAndPersistStreamedDirectAsync(session, target, directStatusKey,
                    encodedStream, scheduler, textureOptimization, skipDecimation, token)
                : null;
            var transfer = await DownloadDirectWithShardFailoverAsync(
                    session, directDownload, directStatusKey, tempFilename, progress, ct, streamConsumer)
                .ConfigureAwait(false);

            Task processing = transfer.Completion;
            if (streamConsumer is null)
            {
                BeginProcessing(session, directStatusKey);
                processing = Task.Run(DecodeDownloadedFileAsync, ct);
            }

            transferCompletions.Add(ObserveDirectCompletionAsync(processing, session, directDownload.Hash,
                directStatusKey, tempFilename, ct));
            completionDeferred = true;

            async Task DecodeDownloadedFileAsync()
            {
                using var timing = OperationTimingProfile.MeasureCurrent("download.direct.decode_file");
                ct.ThrowIfCancellationRequested();
                var stagingFilename = CreateCacheStagingPath(directDownload.Hash);
                try
                {
                    ClientAscfCodec.DecodedFile decodedFile;
                    await using (await _downloadDecodeLimiter.AcquireContextAsync(ct).ConfigureAwait(false))
                    await using (await _downloadDecodeLimiter.AcquireAsync(ct).ConfigureAwait(false))
                    {
                        decodedFile = await ClientAscfCodec
                            .DecodeDownloadToFileAsync(tempFilename, stagingFilename, directDownload.Hash, ct)
                            .ConfigureAwait(false);
                    }

                    ValidateDecodedDirect(session.Downloads[target.Hash], decodedFile);
                    await PersistDecodedDirectAsync(session, target, directStatusKey, stagingFilename, textureOptimization,
                        skipDecimation, decodedFile, ct).ConfigureAwait(false);
                }
                finally
                {
                    _fileDbManager.TryDeleteCacheFile(stagingFilename);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(session, directStatusKey, DownloadStatus.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            terminalFailure = ex;
            unfinishedResult = ClassifyDownloadFailure(session, ex);
            if (IsExpectedDownloadFailure(ex))
            {
                Logger.LogWarning("{hash}: Direct download unavailable: {reason}", directDownload.Hash, ex.Message);
                transferCompletions.Add(FinishAfterCooldownAsync());
                completionDeferred = true;
            }
            else
            {
                Logger.LogWarning(ex, "{hash}: Direct download failed.", directDownload.Hash);
            }
        }
        finally
        {
            if (!completionDeferred)
                FinishUnprocessedDownload();
        }

        async Task FinishAfterCooldownAsync()
        {
            var delay = DownloadBackoff.JitteredFloor(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
            await Task.Delay(delay, _time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            FinishUnprocessedDownload();
        }

        void FinishUnprocessedDownload()
        {
            if (terminalFailure is not null)
                SetStatus(session, directStatusKey, DownloadStatus.Failed);
            if (artifactPath is not null && (terminalFailure is null || !ShouldPreservePartialDownload(terminalFailure, ct)))
                TryDeleteDownloadArtifacts(artifactPath);
            CompleteOwnedDownload(session, directDownload.Hash, unfinishedResult);
        }
    }

    private async Task DecodeAndPersistStreamedDirectAsync(
        DownloadSession session,
        DownloadFileTarget target,
        string statusKey,
        Stream encodedStream,
        IAscfStreamDecodeScheduler scheduler,
        TextureDownloadOptimizationSession textureOptimization,
        bool skipDecimation,
        CancellationToken token)
    {
        BeginProcessing(session, statusKey);
        var source = session.Downloads[target.Hash];
        var stagingFilename = CreateCacheStagingPath(target.Hash);
        await using var compression = textureOptimization.TryBeginDownload(target.Hash, token);
        var spool = encodedStream as ProgressiveFileReadStream;
        FileStream? original = null;
        bool firstChunk = true;

        try
        {
            ClientAscfCodec.DecodedFile decodedFile;
            Func<CancellationToken, Task>? replayOriginal = null;
            using (OperationTimingProfile.MeasureCurrent("download.direct.decode_stream"))
            {
                if (spool is not null && compression is { CanDeferOriginal: true })
                {
                    try
                    {
                        decodedFile = await ClientAscfCodec.DecodeAscfStreamAsync(spool, null, Stream.Null, target.Hash,
                            null, scheduler, token, ConsumeTextureAsync, source.ExpectedRawSize).ConfigureAwait(false);
                        if (original is null)
                            replayOriginal = ReplayOriginalAsync;
                    }
                    finally
                    {
                        if (original is not null)
                            await original.DisposeAsync().ConfigureAwait(false);
                    }
                }
                else
                {
                    decodedFile = await ClientAscfCodec
                        .DecodeAscfDownloadStreamToFileAsync(encodedStream, stagingFilename, target.Hash,
                            scheduler, token, compression is null ? null : compression.WriteAsync, source.ExpectedRawSize)
                        .ConfigureAwait(false);
                }
            }

            ValidateDecodedDirect(source, decodedFile);
            if (scheduler is BufferedDownloadInput buffered)
                await buffered.DisposeAsync().ConfigureAwait(false);
            if (compression is not null)
                await compression.PrepareAsync(stagingFilename, token).ConfigureAwait(false);
            await PersistDecodedDirectAsync(session, target, statusKey, stagingFilename, textureOptimization,
                skipDecimation, decodedFile, token, compression, replayOriginal).ConfigureAwait(false);
        }
        finally
        {
            _fileDbManager.TryDeleteCacheFile(stagingFilename);
        }

        async ValueTask ConsumeTextureAsync(ReadOnlyMemory<byte> bytes, long rawSize, CancellationToken cancellationToken)
        {
            if (firstChunk)
            {
                firstChunk = false;
                await compression.WriteAsync(bytes, rawSize, cancellationToken).ConfigureAwait(false);
                if (!compression.CanDeferOriginal)
                {
                    original = new FileStream(stagingFilename, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        ClientAscfCodec.GetOutputBufferSize(source.ExpectedRawSize), FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await original.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            if (original is not null)
                await original.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await compression.WriteAsync(bytes, rawSize, cancellationToken).ConfigureAwait(false);
        }

        async Task ReplayOriginalAsync(CancellationToken cancellationToken)
        {
            await using var context = await _downloadDecodeLimiter.AcquireContextAsync(cancellationToken).ConfigureAwait(false);
            await using var replay = spool.OpenReplay();
            var decoded = await ClientAscfCodec.DecodeAscfDownloadStreamToFileAsync(replay, stagingFilename, target.Hash,
                new DownloadAscfDecodeScheduler(replay, 0, _downloadDecodeLimiter), cancellationToken,
                expectedRawSize: source.ExpectedRawSize).ConfigureAwait(false);
            ValidateDecodedDirect(source, decoded);
        }
    }

    private async Task PersistDecodedDirectAsync(
        DownloadSession session,
        DownloadFileTarget target,
        string statusKey,
        string stagingFilename,
        TextureDownloadOptimizationSession textureOptimization,
        bool skipDecimation,
        ClientAscfCodec.DecodedFile decodedFile,
        CancellationToken token,
        TextureDownscaleService.DownloadCompression? compression = null,
        Func<CancellationToken, Task>? replayOriginal = null)
    {
        var persisted = await PersistFileToStorageAsync(target, stagingFilename, textureOptimization,
            session.OptimizationPriority, skipDecimation, token, decodedFile, compression, replayOriginal).ConfigureAwait(false);

        if (!persisted)
            throw new InvalidDataException($"{target.Hash}: Direct download failed persistence validation.");

        CompleteDirectFileProgress(session, statusKey);
    }

    private static bool AcceptsRawSize(long expected, long decoded) => expected <= 0 || decoded == expected;

    private static void ValidateDecodedDirect(SessionDownload source, ClientAscfCodec.DecodedFile decodedFile)
    {
        if (!AcceptsRawSize(source.ExpectedRawSize, decodedFile.RawSize))
            throw new InvalidDataException(
                $"{source.Transfer.Hash}: Decompressed size mismatch (expected {source.ExpectedRawSize}, got {decodedFile.RawSize})");
    }

    private async Task ObserveDirectCompletionAsync(
        Task completion,
        DownloadSession session,
        string hash,
        string statusKey,
        string tempFilename,
        CancellationToken token)
    {
        var result = DownloadExecutionResult.TransferFailed;
        try
        {
            await completion.ConfigureAwait(false);
            result = DownloadExecutionResult.Completed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            result = ClassifyDownloadFailure(session, ex);
            Logger.LogWarning(ex, "{hash}: Direct download decode/persist failed.", hash);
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
            CompleteOwnedDownload(session, hash, result);
        }
    }

    internal static string GetDirectDownloadStatusKey(DownloadFileTransfer download)
        => $"direct:{download.Hash}";

    private async Task<DownloadFileTransfer?> RefreshDirectDownloadRoutesAsync(
        FileTransferConnection connection,
        string hash,
        IReadOnlySet<Uri> attempted,
        CancellationToken ct)
    {
        HashSet<string> avoidHosts = new(StringComparer.OrdinalIgnoreCase);
        foreach (Uri uri in attempted) AddAvoidHosts(avoidHosts, uri);

        DownloadMetadataResponse refreshed = await FetchFileMetadataAsync(connection,
            new([hash], connection.Session.Server.PreferredDownloadRegionId), ct, avoidHosts).ConfigureAwait(false);
        var dto = refreshed.Files.FirstOrDefault(file => string.Equals(file.Hash, hash, StringComparison.OrdinalIgnoreCase));
        string format = FileTransferOrchestrator.GetDownloadFormat(connection);
        if (dto is not { FileExists: true, IsForbidden: false }
            || !(IsUntried(dto.CDNDownloadUrl) || dto.HasFileDirectUrls?.Any(IsUntried) == true
                || dto.PullThroughDirectUrls?.Any(IsUntried) == true))
        {
            return null;
        }

        return new DownloadFileTransfer(dto, refreshed.Routing);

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
        Uri uri = AppendAvoidHostsToUri(LightlessFiles.ServerFilesGetSizesFullPath(connection.FilesServiceUri,
            FileTransferOrchestrator.GetDownloadFormat(connection), requestDerivedMetadata ? LightlessFiles.Derived_Xubc7 : null),
            avoidHosts);
        HttpResponseMessage response = await _orchestrator.SendJsonRequestAsync(connection, HttpMethod.Post, uri,
            hashes, ct, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
        {
            response.Dispose();
            response = await _orchestrator.SendJsonRequestAsync(connection, HttpMethod.Get, uri,
                hashes, ct, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        }

        using (response)
        using (CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, connection.Session.Lifetime))
        {
            return await ReadJsonResponseAsync<List<DownloadFileDto>>(
                response, $"FilesGetSizes for {hashes.Count} hashes", lifetime.Token).ConfigureAwait(false) ?? [];
        }
    }

    internal async Task<DownloadMetadataResponse> FetchFileMetadataAsync(
        FileTransferConnection connection, DownloadPlanRequestDto request, CancellationToken ct,
        IReadOnlyCollection<string>? avoidHosts = null, bool requestDerivedMetadata = false, bool streamUpdates = false,
        IReadOnlyDictionary<string, DownloadFileInterest>? interests = null)
    {
        if (connection.Capabilities.DownloadPlanVersion != DownloadPlanDto.ContractVersion)
            return new(await FilesGetSizes(connection, request.Hashes, ct, avoidHosts, requestDerivedMetadata).ConfigureAwait(false), null);

        Uri requestUri = AppendAvoidHostsToUri(LightlessFiles.ServerFilesDownloadPlanFullPath(connection.FilesServiceUri,
            FileTransferOrchestrator.GetDownloadFormat(connection), requestDerivedMetadata ? LightlessFiles.Derived_Xubc7 : null),
            avoidHosts);
        Uri uri = streamUpdates
            ? new(string.Concat(requestUri, string.IsNullOrEmpty(requestUri.Query) ? "?" : "&",
                interests is { Count: > 0 } ? "planUpdates=1&planRelease=1" : "planUpdates=1",
                requestDerivedMetadata && request.Xubc7MipRanges ? "&waitForMipIndex=1" : string.Empty))
            : requestUri;
        var response = await _orchestrator.SendJsonRequestAsync(connection, HttpMethod.Post, uri,
            request, ct, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        bool readingUpdates = false;
        try
        {
            if (streamUpdates && response.IsSuccessStatusCode && string.Equals(response.Content.Headers.ContentType?.MediaType,
                    PlanUpdatesMediaType, StringComparison.OrdinalIgnoreCase))
            {
                var snapshot = await ReadDownloadPlanUpdatesAsync(response, connection, ct, interests).ConfigureAwait(false);
                readingUpdates = snapshot.PendingRoutes is not null;
                return snapshot;
            }

            DownloadPlanDto plan = await FileTransferOrchestrator.ReadDownloadPlanAsync(response, connection, ct).ConfigureAwait(false);
            return new(plan.CreateTransfers(), new DownloadRoutingContext(plan));
        }
        finally
        {
            if (!readingUpdates)
                response.Dispose();
        }
    }

    private bool ShouldRequestXubc7DerivedMetadata()
        => _orchestrator.SupportsXubc7DerivedDownload
            && _textureDerivedCacheService.ShouldRequestXubc7Downloads;

    private bool ShouldRequestXubc7DerivedMetadata(FileTransferConnection connection, bool preferXubc7 = false)
        => connection.Capabilities.SupportsXubc7DerivedDownload
            && (preferXubc7 ? _textureDerivedCacheService.CanDecodeXubc7() : _textureDerivedCacheService.ShouldRequestXubc7Downloads);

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

    private DownloadFileTarget GetDownloadTarget(string hash, DownloadAssetRequest asset)
        => new(hash, _fileDbManager.GetCacheFilePath(hash, asset.Extension), asset);

    private async Task<bool> PersistFileToStorageAsync(
        DownloadFileTarget target,
        string stagingPath,
        TextureDownloadOptimizationSession textureOptimization,
        AssetProcessingPriority priority,
        bool skipDecimation,
        CancellationToken cancellationToken,
        ClientAscfCodec.DecodedFile decoded,
        TextureDownscaleService.DownloadCompression? compression = null,
        Func<CancellationToken, Task>? replayOriginal = null)
    {
        using var timing = OperationTimingProfile.MeasureCurrent("download.persist");
        var (fileHash, filePath, replacement) = target;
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

            while (true)
            {
                if (prepared is null && replayOriginal is not null)
                    await replayOriginal(cancellationToken).ConfigureAwait(false);
                string outputPath = prepared?.Path ?? stagingPath;

                using (OperationTimingProfile.MeasureCurrent("download.persist.compaction"))
                    await _fileCompactor.CompactWrittenFileAsync(outputPath, cancellationToken).ConfigureAwait(false);

                await using var mutation = await _assetReadinessService
                    .AcquireMutationLeaseAsync(fileHash, replacement.Extension, cancellationToken).ConfigureAwait(false);
                if (prepared.HasValue && !textureOptimization.CanReplaceOriginal(fileHash, compression!))
                {
                    prepared = null;
                    continue;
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
                                priority);
                        }
                    }
                }

                break;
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

    private static DownloadProgress CreateDownloadProgress(DownloadSession session, string statusKey)
        => session.Status.TryGetValue(statusKey, out var status)
            ? new DownloadProgress(status)
            : throw new InvalidOperationException($"Missing download status for {statusKey}.");

    internal sealed class TrackedTaskCollection(bool ignoreCanceled = false)
    {
        private readonly Lock _lock = new();
        private List<Task>? _tasks;

        public void Add(Task task)
        {
            if (task.IsCompletedSuccessfully)
                return;

            lock (_lock)
            {
                (_tasks ??= []).Add(task);
            }
        }

        public async Task RunUntilHandoffAsync(ByteBudgetLimiter budget, Func<Action<long>, Task> run)
        {
            var handoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IAsyncDisposable? reservation = null;
            var completion = FinishAsync();
            if (await Task.WhenAny(completion, handoff.Task).ConfigureAwait(false) == handoff.Task)
                Add(completion);
            else
                await completion.ConfigureAwait(false);

            void TryHandoff(long bytes)
            {
                if (reservation is null && budget.TryAcquire(bytes, out reservation))
                    handoff.TrySetResult();
            }

            async Task FinishAsync()
            {
                try { await run(TryHandoff).ConfigureAwait(false); }
                finally
                {
                    if (reservation is not null)
                        await reservation.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        public async Task DrainAsync()
        {
            ExceptionDispatchInfo? failure = null;
            while (TakePending() is { } pending)
            {
                var completion = Task.WhenAll(CollectionsMarshal.AsSpan(pending));
                try { await completion.ConfigureAwait(false); }
                catch (OperationCanceledException) when (ignoreCanceled && completion.IsCanceled) { }
                catch (Exception ex) { failure ??= ExceptionDispatchInfo.Capture(ex); }
            }

            failure?.Throw();
        }

        private List<Task>? TakePending()
        {
            lock (_lock)
            {
                var pending = _tasks;
                _tasks = null;
                return pending;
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
        internal event Action<TimeSpan?>? ServerBackoffChanged;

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

        public void ReportServerBackoff(TimeSpan? wait)
        {
            _status.ReportServerBackoff(wait);
            ServerBackoffChanged?.Invoke(wait);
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
