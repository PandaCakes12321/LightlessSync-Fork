using LightlessSync.API.Data;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace LightlessSync.Services;

public sealed class PairOptimizationService : IHostedService, IDisposable
{
    private static readonly TimeSpan OptimizationWaitTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan OptimizationWorkerRestartDelay = TimeSpan.FromMilliseconds(500);
    private const int OptimizationQueueCapacity = 512;
    private const int OptimizationWorkerCount = 2;

    private readonly ILogger<PairOptimizationService> _logger;
    private readonly PairAssetOptimizationScheduler _assetOptimizationScheduler;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly PairManager _pairManager;
    private readonly Channel<PairUniqueIdentifier> _optimizationQueue;
    private readonly ConcurrentDictionary<PairUniqueIdentifier, PairOptimizationAccumulator> _pendingOptimizationWork = new();
    private readonly ConcurrentDictionary<PairUniqueIdentifier, ManualReprocessState> _manualReprocessStates = new();
    private readonly CancellationTokenSource _optimizationQueueCts = new();
    private readonly Task[] _optimizationWorkers;
    private readonly RuntimeScopeWorkTracker _setupWork = new();
    private readonly Lock _shutdownLock = new();
    private Task? _shutdownTask;
    private int _disposeState;

    public PairOptimizationService(
        ILogger<PairOptimizationService> logger,
        PairAssetOptimizationScheduler assetOptimizationScheduler,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        PairManager pairManager)
    {
        _logger = logger;
        _assetOptimizationScheduler = assetOptimizationScheduler;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _pairManager = pairManager;

        _optimizationQueue = Channel.CreateBounded<PairUniqueIdentifier>(new BoundedChannelOptions(OptimizationQueueCapacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _optimizationWorkers = new Task[OptimizationWorkerCount];
        for (var i = 0; i < _optimizationWorkers.Length; i++)
        {
            var workerIndex = i + 1;
            _optimizationWorkers[i] = RunOptimizationWorkerAsync(workerIndex, _optimizationQueueCts.Token);
        }
    }

    public static bool IsTextureOptimizationEnabled(PlayerPerformanceConfig config)
        => config.EnableTextureDownscale
           || config.EnableUncompressedTextureCompression;

    public void StartPairAssetReprocess(
        PairUniqueIdentifier pairIdent,
        CharacterData data,
        bool textureOptimizationsEnabled,
        bool modelOptimizationsEnabled)
    {
        QueuePairOptimizationOperation(
            "Manual pair reprocess setup",
            () =>
            {
                if (!TryCollectPairAssetTargets(
                        pairIdent,
                        data,
                        "Manual pair reprocess",
                        textureOptimizationsEnabled,
                        modelOptimizationsEnabled,
                        out var targets))
                {
                    return;
                }

                if (!TryBeginManualReprocess(pairIdent, targets.Textures.Count, targets.Models.Count))
                {
                    return;
                }

                StartPairAssetReprocessCore(pairIdent, targets);
            });
    }

    private void StartPairAssetReprocessCore(PairUniqueIdentifier pairIdent, PairAssetOptimizationTargets targets)
    {
        var manualWorkQueued = false;
        var completionStatus = "completed";
        if (!CanProcessPair())
        {
            CompleteManualReprocess(pairIdent, "canceled");
            return;
        }

        try
        {
            SetPairOptimizationOverrideState(pairIdent, targets, useOriginal: false);

            var scheduled = _assetOptimizationScheduler.Schedule(
                targets,
                forceRebuild: true,
                originalAssets: null,
                priority: AssetProcessingPriority.Background,
                cancellationToken: _optimizationQueueCts.Token);

            if (scheduled.TextureWork.Count == 0 && scheduled.ModelWork.Count == 0)
            {
                if (scheduled.MissingTextureSources > 0 || scheduled.MissingModelSources > 0)
                {
                    _logger.LogDebug(
                        "Manual pair reprocess for {PairIdent} found missing local sources (textures: {MissingTextures}, models: {MissingModels}); requesting reapply to redownload originals.",
                        pairIdent,
                        scheduled.MissingTextureSources,
                        scheduled.MissingModelSources);
                    ReapplyPair(pairIdent);
                    completionStatus = "completed (reapply only)";
                }
                else
                {
                    completionStatus = "completed (nothing to schedule)";
                }

                return;
            }

            manualWorkQueued = EnqueueOptimizationWork(pairIdent, scheduled);
            if (!manualWorkQueued)
            {
                completionStatus = "canceled";
            }
        }
        catch (OperationCanceledException) when (_optimizationQueueCts.IsCancellationRequested)
        {
            // shutting down
            completionStatus = "canceled";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start pair asset reprocess for {PairIdent}", pairIdent);
            completionStatus = "failed";
        }
        finally
        {
            if (!manualWorkQueued)
            {
                CompleteManualReprocess(pairIdent, completionStatus);
            }
        }
    }

    private bool EnqueueOptimizationWork(PairUniqueIdentifier pairIdent, PairAssetOptimizationScheduleResult scheduled)
    {
        if (!CanProcessPair())
        {
            return false;
        }

        while (true)
        {
            var accumulator = _pendingOptimizationWork.GetOrAdd(pairIdent, static _ => new PairOptimizationAccumulator());
            var retryWithNewAccumulator = false;
            bool shouldQueue;
            lock (accumulator.SyncRoot)
            {
                if (accumulator.IsRetired)
                {
                    shouldQueue = false;
                    retryWithNewAccumulator = true;
                }
                else
                {
                    foreach (var work in scheduled.TextureWork)
                        accumulator.TextureHashes.Add(work.Hash);
                    foreach (var work in scheduled.ModelWork)
                        accumulator.ModelHashes.Add(work.Hash);

                    shouldQueue = !accumulator.IsQueued && !accumulator.IsProcessing;
                    if (shouldQueue)
                    {
                        accumulator.IsQueued = true;
                    }
                }
            }

            if (retryWithNewAccumulator)
            {
                TryRemoveAccumulatorEntry(pairIdent, accumulator);
                continue;
            }

            if (!shouldQueue)
            {
                return true;
            }

            if (_optimizationQueue.Writer.TryWrite(pairIdent))
            {
                return true;
            }

            if (_setupWork.TryRun(_ => EnqueueOptimizationWorkAsync(pairIdent), out _))
            {
                return true;
            }

            CancelPendingOptimizationWork(pairIdent);
            return false;
        }
    }

    private async Task EnqueueOptimizationWorkAsync(PairUniqueIdentifier pairIdent)
    {
        try
        {
            if (!CanProcessPair())
            {
                CancelPendingOptimizationWork(pairIdent);
                return;
            }

            await _optimizationQueue.Writer.WriteAsync(pairIdent, _optimizationQueueCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CancelPendingOptimizationWork(pairIdent);
        }
        catch (ChannelClosedException)
        {
            CancelPendingOptimizationWork(pairIdent);
        }
    }

    private async Task RunOptimizationWorkerAsync(int workerIndex, CancellationToken queueToken)
    {
        await QueueWorkerSupervisor.RunSupervisedWorkerAsync(
                _logger,
                "Pair optimization",
                workerIndex,
                OptimizationWorkerRestartDelay,
                queueToken,
                (_, token) => ProcessOptimizationQueueAsync(token),
                ShouldStopOptimizationWorkers)
            .ConfigureAwait(false);
    }

    private bool ShouldStopOptimizationWorkers()
        => _optimizationQueueCts.IsCancellationRequested || Volatile.Read(ref _disposeState) != 0;

    private async Task ProcessOptimizationQueueAsync(CancellationToken queueToken)
    {
        try
        {
            while (await _optimizationQueue.Reader.WaitToReadAsync(queueToken).ConfigureAwait(false))
            {
                while (_optimizationQueue.Reader.TryRead(out var pairIdent))
                {
                    await ProcessOptimizationWorkAsync(pairIdent, queueToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (queueToken.IsCancellationRequested)
        {
            // shutting down
        }
        catch (ChannelClosedException)
        {
            // shutting down
        }
    }

    private async Task ProcessOptimizationWorkAsync(PairUniqueIdentifier pairIdent, CancellationToken queueToken)
    {
        if (!_pendingOptimizationWork.TryGetValue(pairIdent, out var accumulator))
        {
            CompleteManualReprocess(pairIdent, "failed (missing accumulator)");
            return;
        }

        if (!CanProcessPair())
        {
            RetireOptimizationWork(pairIdent, accumulator, "canceled");
            return;
        }

        try
        {
            while (true)
            {
                if (!CanProcessPair())
                {
                    RetireOptimizationWork(pairIdent, accumulator, "canceled");
                    return;
                }

                List<string> textureHashes;
                List<string> modelHashes;
                lock (accumulator.SyncRoot)
                {
                    accumulator.IsQueued = false;
                    accumulator.IsProcessing = true;
                    textureHashes = [.. accumulator.TextureHashes];
                    modelHashes = [.. accumulator.ModelHashes];
                    accumulator.TextureHashes.Clear();
                    accumulator.ModelHashes.Clear();
                }

                if (textureHashes.Count == 0 && modelHashes.Count == 0)
                {
                    lock (accumulator.SyncRoot)
                    {
                        if (accumulator.TextureHashes.Count == 0 && accumulator.ModelHashes.Count == 0)
                        {
                            accumulator.IsProcessing = false;
                            TryRetireAccumulator(pairIdent, accumulator);
                            CompleteManualReprocess(pairIdent, "completed");
                            return;
                        }
                    }

                    continue;
                }

                using var optimizationCts = CancellationTokenSource.CreateLinkedTokenSource(queueToken);
                optimizationCts.CancelAfter(OptimizationWaitTimeout);
                var optimizationToken = optimizationCts.Token;

                try
                {
                    await _assetOptimizationScheduler.WaitForJobsAsync(
                        textureHashes.Count == 0 ? null : textureHashes,
                        modelHashes.Count == 0 ? null : modelHashes, optimizationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (optimizationToken.IsCancellationRequested && !queueToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Timed out waiting for pair optimization jobs after {TimeoutMs}ms for {PairIdent}. Proceeding with reapply.",
                        OptimizationWaitTimeout.TotalMilliseconds,
                        pairIdent);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Pair optimization wait failed for {PairIdent}. Proceeding with reapply.", pairIdent);
                }
                finally
                {
                    ReapplyPair(pairIdent);
                }

                if (!CanProcessPair())
                {
                    RetireOptimizationWork(pairIdent, accumulator, "canceled");
                    return;
                }

                lock (accumulator.SyncRoot)
                {
                    if (accumulator.TextureHashes.Count == 0 && accumulator.ModelHashes.Count == 0)
                    {
                        accumulator.IsProcessing = false;
                        TryRetireAccumulator(pairIdent, accumulator);
                        CompleteManualReprocess(pairIdent, "completed");
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (queueToken.IsCancellationRequested)
        {
            lock (accumulator.SyncRoot)
            {
                accumulator.IsQueued = false;
                accumulator.IsProcessing = false;
            }

            TryRetireAccumulator(pairIdent, accumulator);
            CompleteManualReprocess(pairIdent, "canceled");
            throw;
        }
        catch
        {
            lock (accumulator.SyncRoot)
            {
                accumulator.IsQueued = false;
                accumulator.IsProcessing = false;
            }

            TryRetireAccumulator(pairIdent, accumulator);
            CompleteManualReprocess(pairIdent, "failed");
            throw;
        }
    }

    private void TryRetireAccumulator(PairUniqueIdentifier pairIdent, PairOptimizationAccumulator accumulator)
    {
        var canRetire = false;
        lock (accumulator.SyncRoot)
        {
            if (!accumulator.IsQueued
                && !accumulator.IsProcessing
                && accumulator.TextureHashes.Count == 0
                && accumulator.ModelHashes.Count == 0)
            {
                accumulator.IsRetired = true;
                canRetire = true;
            }
        }

        if (!canRetire)
        {
            return;
        }

        TryRemoveAccumulatorEntry(pairIdent, accumulator);
    }

    private void CancelPendingOptimizationWork(PairUniqueIdentifier pairIdent)
    {
        if (_pendingOptimizationWork.TryGetValue(pairIdent, out var accumulator))
        {
            RetireOptimizationWork(pairIdent, accumulator, "canceled");
        }
    }

    private void RetireOptimizationWork(
        PairUniqueIdentifier pairIdent,
        PairOptimizationAccumulator accumulator,
        string status)
    {
        lock (accumulator.SyncRoot)
        {
            accumulator.TextureHashes.Clear();
            accumulator.ModelHashes.Clear();
            accumulator.IsQueued = false;
            accumulator.IsProcessing = false;
            accumulator.IsRetired = true;
        }

        TryRemoveAccumulatorEntry(pairIdent, accumulator);
        CompleteManualReprocess(pairIdent, status);
    }

    private void TryRemoveAccumulatorEntry(PairUniqueIdentifier pairIdent, PairOptimizationAccumulator accumulator)
    {
        _pendingOptimizationWork.TryRemove(
            new KeyValuePair<PairUniqueIdentifier, PairOptimizationAccumulator>(pairIdent, accumulator));
    }

    public void RestorePairOriginalAssets(
        PairUniqueIdentifier pairIdent,
        CharacterData data,
        bool textureOptimizationsEnabled,
        bool modelOptimizationsEnabled)
    {
        QueuePairOptimizationOperation(
            "Restore original pair assets setup",
            () =>
            {
                if (!TryCollectPairAssetTargets(
                        pairIdent,
                        data,
                        "Restore original pair assets",
                        textureOptimizationsEnabled,
                        modelOptimizationsEnabled,
                        out var targets))
                {
                    return;
                }

                RestorePairOriginalAssetsCore(pairIdent, targets);
            });
    }

    private void RestorePairOriginalAssetsCore(PairUniqueIdentifier pairIdent, PairAssetOptimizationTargets targets)
    {
        if (!CanProcessPair())
        {
            return;
        }

        try
        {
            SetPairOptimizationOverrideState(pairIdent, targets, useOriginal: true);
            var sharedTextures = 0;
            var sharedModels = 0;

            foreach (var target in targets.Textures)
            {
                if (IsProcessedAssetReferencedByOtherPair(pairIdent, target.Hash, isTextureAsset: true))
                {
                    sharedTextures++;
                    continue;
                }

                _textureDownscaleService.TryClearDownscaledTexture(target.Hash, deleteFile: true);
            }

            foreach (var target in targets.Models)
            {
                if (IsProcessedAssetReferencedByOtherPair(pairIdent, target.Hash, isTextureAsset: false))
                {
                    sharedModels++;
                    continue;
                }

                _modelDecimationService.TryClearDecimatedModel(target.Hash, deleteFile: true);
            }

            if ((sharedTextures | sharedModels) != 0 && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Retained processed assets shared by other pairs while restoring originals for {pair} (textures={textures}, models={models})",
                    pairIdent, sharedTextures, sharedModels);
            ReapplyPair(pairIdent);
        }
        catch (OperationCanceledException) when (_optimizationQueueCts.IsCancellationRequested)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to restore pair original assets for {PairIdent}", pairIdent);
        }
    }

    private void ReapplyPair(PairUniqueIdentifier pairIdent)
    {
        if (!CanProcessPair())
        {
            return;
        }

        var pair = _pairManager.GetPairByUID(pairIdent.UserId);
        if (pair is null)
        {
            return;
        }

        ReapplyPair(pair);
    }

    internal static void ReapplyPair(Pair pair)
    {
        pair.ApplyLastReceivedData(forced: true);
    }

    private bool TryCollectPairAssetTargets(
        PairUniqueIdentifier pairIdent,
        CharacterData? data,
        string operationLabel,
        bool includeTextures,
        bool includeModels,
        out PairAssetOptimizationTargets targets)
    {
        targets = new PairAssetOptimizationTargets([], []);
        if (data is null)
        {
            return false;
        }

        targets = PairAssetOptimizationTargets.Collect(data, includeTextures, includeModels);
        if (targets.Textures.Count > 0 || targets.Models.Count > 0)
        {
            return true;
        }

        var fallbackData = _pairManager.GetPairByUID(pairIdent.UserId)?.LastReceivedCharacterData;
        if (fallbackData is not null && !ReferenceEquals(fallbackData, data))
        {
            targets = PairAssetOptimizationTargets.Collect(fallbackData, includeTextures, includeModels);
            if (targets.Textures.Count > 0 || targets.Models.Count > 0)
            {
                _logger.LogDebug(
                    "Manual pair optimization for {PairIdent} used handler fallback data because primary pair snapshot had no hash based .tex/.mdl targets.",
                    pairIdent);
                return true;
            }
        }

        _logger.LogDebug(
            "{OperationLabel} skipped for {PairIdent}; no hash based .tex/.mdl targets were found in current pair data.",
            operationLabel,
            pairIdent);
        return false;
    }

    private void QueuePairOptimizationOperation(string operationName, Action operation)
    {
        if (!CanProcessPair())
        {
            return;
        }

        _setupWork.TryRun(
            _ =>
            {
                try
                {
                    if (CanProcessPair())
                    {
                        operation();
                    }
                }
                catch (OperationCanceledException) when (_optimizationQueueCts.IsCancellationRequested)
                {
                    // shutting down
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "{OperationName} failed.", operationName);
                }

                return Task.CompletedTask;
            },
            out _);
    }

    private bool CanProcessPair()
        => Volatile.Read(ref _disposeState) == 0
            && !_optimizationQueueCts.IsCancellationRequested;

    private void SetPairOptimizationOverrideState(
        PairUniqueIdentifier pairIdent,
        PairAssetOptimizationTargets targets,
        bool useOriginal)
    {
        if (!CanProcessPair())
        {
            return;
        }

        var textures = targets.Textures.Select(static target => target.Hash);
        var models = targets.Models.Select(static target => target.Hash);
        if (targets.Textures.Count > 0)
            _textureDownscaleService.SetDownscaleSuppressed(textures, suppressed: false);
        if (targets.Models.Count > 0)
            _modelDecimationService.SetDecimationSuppressed(models, suppressed: false);
        _pairManager.GetPairByUID(pairIdent.UserId)?.SetOriginalAssetOverrides(textures, models, useOriginal);
    }

    private bool IsProcessedAssetReferencedByOtherPair(PairUniqueIdentifier currentPairIdent, string hash, bool isTextureAsset)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        foreach (var pair in _pairManager.EnumeratePairs())
        {
            if (string.Equals(pair.UserData.UID, currentPairIdent.UserId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!pair.ReferencesReceivedFile(hash, isTextureAsset ? ".tex" : ".mdl"))
            {
                continue;
            }

            var usesOriginal = isTextureAsset
                ? pair.ShouldUseOriginalTexture(hash)
                : pair.ShouldUseOriginalModel(hash);
            if (usesOriginal)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private bool TryBeginManualReprocess(PairUniqueIdentifier pairIdent, int textureTargets, int modelTargets)
    {
        var state = new ManualReprocessState(textureTargets, modelTargets, DateTimeOffset.UtcNow);
        if (!_manualReprocessStates.TryAdd(pairIdent, state))
        {
            _logger.LogInformation("Manual pair reprocess already in progress for {PairIdent}, ignoring duplicate request.", pairIdent);
            return false;
        }

        _logger.LogInformation(
            "Manual pair reprocess started for {PairIdent}: texture targets {TextureCount}, model targets {ModelCount}.",
            pairIdent,
            textureTargets,
            modelTargets);

        return true;
    }

    private void CompleteManualReprocess(PairUniqueIdentifier pairIdent, string status)
    {
        if (!_manualReprocessStates.TryRemove(pairIdent, out var state))
        {
            return;
        }

        var elapsedMs = (DateTimeOffset.UtcNow - state.StartedAtUtc).TotalMilliseconds;
        _logger.LogInformation(
            "Manual pair reprocess {Status} for {PairIdent} after {ElapsedMs:0}ms (texture targets {TextureCount}, model targets {ModelCount}).",
            status,
            pairIdent,
            elapsedMs,
            state.TextureTargets,
            state.ModelTargets);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return ShutdownAsync();
    }

    private Task ShutdownAsync()
    {
        lock (_shutdownLock)
        {
            if (_shutdownTask is not null)
            {
                return _shutdownTask;
            }

            Interlocked.Exchange(ref _disposeState, 1);
            _optimizationQueue.Writer.TryComplete();
            Task setupShutdown = _setupWork.ShutdownAsync();
            return _shutdownTask = Task.Run(() => ShutdownCoreAsync(setupShutdown));
        }
    }

    private async Task ShutdownCoreAsync(Task setupShutdown)
    {
        try
        {
            await ShutdownSequence.RunAsync(
                    () => ShutdownSequence.CancelAndDrainAsync(_optimizationQueueCts,
                        Task.WhenAll(_optimizationWorkers)),
                    () => setupShutdown,
                    () =>
                    {
                        _setupWork.Dispose();
                        return Task.CompletedTask;
                    })
                .ConfigureAwait(false);
        }
        finally
        {
            _optimizationQueueCts.Dispose();
        }
    }

    public void Dispose()
    {
        ShutdownAsync().GetAwaiter().GetResult();
    }

    private sealed class PairOptimizationAccumulator
    {
        public object SyncRoot { get; } = new();
        public HashSet<string> TextureHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ModelHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsQueued { get; set; }
        public bool IsProcessing { get; set; }
        public bool IsRetired { get; set; }
    }

    private readonly record struct ManualReprocessState(
        int TextureTargets,
        int ModelTargets,
        DateTimeOffset StartedAtUtc);
}
