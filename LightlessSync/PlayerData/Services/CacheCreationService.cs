using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Services;

/// <summary>
/// Runs local captures one at a time and publishes completed snapshots to
/// <see cref="LocalCharacterDataSnapshotStore"/>.
/// </summary>
internal sealed class CacheCreationService : DisposableMediatorSubscriberBase, ILocalFullCaptureEnvironment
{
    private static readonly TimeSpan FullCaptureRetryBaseDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MaxCacheRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CaptureAdmissionRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly RuntimeScopeWorkTracker _workers = new();
    private readonly LocalCaptureActorState _captureActorState;
    private readonly LocalCaptureActorWorker _captureWorker;
    private readonly IReadOnlyList<CharacterFieldIntegration> _captureSources;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly PlayerDataFactory _playerDataFactory;
    private readonly LocalCapturePipeline _capturePipeline;
    private readonly LocalPairModStateCache _localPairModStateCache;
    private readonly TransientResourceManager _transientResourceManager;
    private readonly CharacterSyncAlgebra _syncAlgebra;
    private readonly LocalCharacterDataSnapshotStore _outboundState;
    private readonly Dictionary<ObjectKind, GameObjectHandler> _playerRelatedObjects = [];
    private readonly Dictionary<ObjectKind, LocalModCaptureSidecar> _modSidecars = [];

    private int _resourcesDisposed;
    private volatile bool _haltCharaDataCreation;
    private volatile bool _isZoning;

    public CacheCreationService(ILogger<CacheCreationService> logger, LightlessMediator mediator,
        GameObjectHandlerFactory gameObjectHandlerFactory, PlayerDataFactory playerDataFactory,
        LocalCapturePipeline capturePipeline,
        DalamudUtilService dalamudUtil, LocalPairModStateCache localPairModStateCache,
        TransientResourceManager transientResourceManager,
        CharacterSyncAlgebra syncAlgebra, LocalCharacterDataSnapshotStore outboundState,
        ShutdownParticipants shutdownParticipants) : base(logger, mediator)
    {
        _dalamudUtil = dalamudUtil;
        _playerDataFactory = playerDataFactory;
        _capturePipeline = capturePipeline;
        _localPairModStateCache = localPairModStateCache;
        _transientResourceManager = transientResourceManager;
        _syncAlgebra = syncAlgebra;
        _outboundState = outboundState;
        _captureSources = capturePipeline.Sources;
        _captureActorState = new LocalCaptureActorState(_captureSources,
            FullCaptureRetryBaseDelay, MaxCacheRetryDelay);
        _captureWorker = new LocalCaptureActorWorker(AdvanceCaptureActorAsync);
        _outboundState.ResetRuntime();

        _playerRelatedObjects[ObjectKind.Player] =
            gameObjectHandlerFactory.CreateDeferred(ObjectKind.Player, dalamudUtil.GetPlayerPtr, true);
        _playerRelatedObjects[ObjectKind.MinionOrMount] =
            gameObjectHandlerFactory.CreateDeferred(ObjectKind.MinionOrMount, () => dalamudUtil.GetMinionOrMountPtr(), true);
        _playerRelatedObjects[ObjectKind.Pet] =
            gameObjectHandlerFactory.CreateDeferred(ObjectKind.Pet, () => dalamudUtil.GetPetPtr(), true);
        _playerRelatedObjects[ObjectKind.Companion] =
            gameObjectHandlerFactory.CreateDeferred(ObjectKind.Companion, () => dalamudUtil.GetCompanionPtr(), true);
        _playerRelatedObjects[ObjectKind.FashionAccessory] =
            gameObjectHandlerFactory.CreateDeferred(ObjectKind.FashionAccessory, () => dalamudUtil.GetFashionAccessoryPtr(),
                true);

        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => HandleZoneSwitchStart());
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ => HandleZoneSwitchEnd());
        Mediator.Subscribe<HaltCharaDataCreation>(this, message => HandleHaltCharaDataCreation(message.Resume));
        Mediator.Subscribe<PairOutboundStateSeedRequestedMessage>(this, HandlePairOutboundStateSeedRequested);
        Mediator.Subscribe<TrackedModStateChangedMessage>(this, HandleTrackedModStateChanged);
        _capturePipeline.SubscribeLocalCapture(
            new LocalChangeSubscriptionContext(this, HandleCaptureSlotInvalidated));

        shutdownParticipants.Register(ShutdownAsync);
        if (!_workers.TryRun(_captureWorker.RunAsync, out _))
        {
            throw new InvalidOperationException("Local capture worker admission unexpectedly closed during construction.");
        }

        RequestImmediateFullCapture(PairTrackedObjectKinds.All, "initial local state");
    }

    private void HandleZoneSwitchStart()
    {
        _isZoning = true;
        _captureWorker.Signal();
    }

    private void HandleZoneSwitchEnd()
    {
        _isZoning = false;
        _captureWorker.Signal();
    }

    private void HandleHaltCharaDataCreation(bool resume)
    {
        _haltCharaDataCreation = !resume;
        _captureWorker.Signal();
    }

    private void HandlePairOutboundStateSeedRequested(PairOutboundStateSeedRequestedMessage message)
    {
        if (!message.ForceRefresh && _outboundState.HasObserved)
        {
            return;
        }

        RequestFullCapture(PairTrackedObjectKinds.All, message.Reason, message.Delay);
    }

    private void HandleTrackedModStateChanged(TrackedModStateChangedMessage message)
    {
        if (!_localPairModStateCache.NeedsRefresh(message.Stamp))
        {
            return;
        }

        RequestFullCapture(ObjectKindSet.From(message.ObjectKind), reason: null, TimeSpan.Zero, message);
    }

    private void HandleCaptureSlotInvalidated(LocalCaptureSlot _)
    {
        if (IsDisposed)
        {
            return;
        }

        _captureWorker.Signal();
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        ShutdownAsync().GetAwaiter().GetResult();
        if (Interlocked.Exchange(ref _resourcesDisposed, 1) != 0)
        {
            base.Dispose(disposing);
            return;
        }

        base.Dispose(disposing);

        foreach (var handler in _playerRelatedObjects.Values)
        {
            handler.Dispose();
        }

        try
        {
            _workers.Dispose();
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Source update worker failed during cache creation shutdown");
        }
    }

    private async Task ShutdownAsync()
    {
        var shutdown = _workers.ShutdownAsync();
        UnsubscribeAll();
        _captureWorker.Complete();
        try
        {
            await shutdown.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Source update worker failed during cache creation shutdown");
        }
        finally
        {
            LogModRefreshRequests(_captureActorState.TakeModRefreshRequests(), "shutdown");
        }
    }

    private bool IsDisposed => _workers.IsClosed;

    private async Task ProcessIncrementalCaptureAsync(CancellationToken token)
    {
        if (_isZoning || _haltCharaDataCreation)
        {
            _captureActorState.AbandonIncremental(DateTimeOffset.UtcNow);
            return;
        }

        var baseline = _outboundState.CaptureObserved();
        var baselineModSidecars = _modSidecars;
        LocalIncrementalCaptureResult capture;

        try
        {
            capture = await _capturePipeline.CaptureIncrementalAsync(baseline, baselineModSidecars, this, token)
                .ConfigureAwait(false);
            foreach (var source in capture.RetrySources)
            {
                source.CaptureSlot.RetryActive();
            }

            var changedFields = _syncAlgebra.GetChangedFields(baseline, capture.Snapshot);
            var changedModKinds = ObjectKindSet.Empty;
            foreach (var objectKind in PairTrackedObjectKinds.All)
            {
                if (!GetModSidecar(baselineModSidecars, objectKind)
                        .PhysicalStateEquals(GetModSidecar(capture.ModSidecars, objectKind)))
                {
                    changedModKinds = changedModKinds.Add(objectKind);
                }
            }

            var changedObjectKinds = changedModKinds;
            foreach (var field in changedFields)
            {
                changedObjectKinds = changedObjectKinds.Add(field.ObjectKind);
            }

            var localFileReplacements = changedModKinds.IsEmpty
                ? null
                : BuildLocalFileReplacementMap(capture.ModSidecars);

            CommitObservedModState(capture.PatchedModKinds, capture.ModSidecars);
            if (!changedObjectKinds.IsEmpty)
            {
                if (localFileReplacements is null)
                {
                    _outboundState.CommitObserved(capture.Snapshot);
                }
                else
                {
                    _outboundState.CommitObserved(capture.Snapshot, localFileReplacements);
                }

                PublishLocalOutboundStateCommitted(changedObjectKinds.ToArray(),
                    !changedModKinds.IsEmpty || !capture.PatchedModKinds.IsEmpty);
            }

            var completedAt = DateTimeOffset.UtcNow;
            foreach (var source in _captureSources)
            {
                source.CaptureSlot.CompleteActive(completedAt);
            }

            _captureActorState.CompleteIncremental();
        }
        catch
        {
            _captureActorState.AbandonIncremental(DateTimeOffset.UtcNow);
            throw;
        }

        if (!capture.FullCaptureRequiredKinds.IsEmpty)
        {
            RequestImmediateFullCapture(capture.FullCaptureRequiredKinds, "local capture");
        }
    }

    private LocalCaptureContext CreateCaptureContext(CharacterSyncSnapshot currentSnapshot,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar>? currentModSidecars = null)
    {
        return new LocalCaptureContext(currentSnapshot, _playerRelatedObjects, CaptureTrackedModState,
            currentModSidecars ?? _modSidecars);
    }

    private LocalModCaptureSidecar? CaptureTrackedModState(ObjectKind objectKind)
    {
        var activeTransientPaths = _transientResourceManager.GetActiveTransientResources(objectKind);
        if (_localPairModStateCache.TryCaptureObjectSnapshot(objectKind, activeTransientPaths, out var snapshot, out var stamp))
        {
            return new LocalModCaptureSidecar(snapshot, activeTransientPaths, stamp);
        }

        return null;
    }

    private static LocalModCaptureSidecar GetModSidecar(IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> sidecars,
        ObjectKind objectKind)
    {
        return sidecars.GetValueOrDefault(objectKind) ?? LocalModCaptureSidecar.Empty;
    }

    private Task<LocalFullCaptureResult> CaptureFullOutboundAsync(LocalCaptureActorAttempt attempt,
        CancellationToken cancellationToken)
    {
        var observed = _outboundState.CaptureObserved();
        _playerDataFactory.EnsureCriticalCaptureIntegrationsAvailable();
        return _capturePipeline.CaptureFullAsync(observed, _modSidecars, attempt.FullCaptureKinds, this,
            cancellationToken, deferredSources: attempt.DeferredSources);
    }

    private void CommitFullOutboundCapture(LocalFullCaptureResult capture, ObjectKindSet objectKinds)
    {
        var localFileReplacements = BuildLocalFileReplacementMap(capture.ModSidecars);
        CommitObservedModState(objectKinds, capture.ModSidecars);
        var capturedKinds = objectKinds.ToArray();
        _outboundState.CommitObserved(capture.Snapshot, localFileReplacements, capturedKinds);
        PublishLocalOutboundStateCommitted(capturedKinds, true);
    }

    private async ValueTask<bool> EnsureFullCaptureObjectReadyAsync(ObjectKind objectKind,
        CancellationToken cancellationToken)
    {
        if (!_playerRelatedObjects.TryGetValue(objectKind, out var handler))
        {
            throw new InvalidOperationException($"No tracked local object exists for {objectKind}.");
        }

        return await _playerDataFactory.EnsureCaptureReadyAsync(handler, cancellationToken).ConfigureAwait(false);
    }

    ValueTask<bool> ILocalFullCaptureEnvironment.EnsureReadyAsync(ObjectKind objectKind,
        CancellationToken cancellationToken)
    {
        return EnsureFullCaptureObjectReadyAsync(objectKind, cancellationToken);
    }

    LocalCaptureContext ILocalCaptureEnvironment.CreateContext(CharacterSyncSnapshot snapshot,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars)
    {
        return CreateCaptureContext(snapshot, currentModSidecars);
    }

    private void CommitObservedModState(ObjectKindSet objectKinds,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> modSidecars)
    {
        EnsureModCaptureCurrent(modSidecars, objectKinds);
        _modSidecars.Clear();
        foreach (var (objectKind, sidecar) in modSidecars)
        {
            _modSidecars[objectKind] = sidecar;
        }

        foreach (var objectKind in objectKinds)
        {
            CommitObservedModState(objectKind, modSidecars.GetValueOrDefault(objectKind));
        }
    }

    private static void EnsureModCaptureCurrent(
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> modSidecars, ObjectKindSet objectKinds)
    {
        foreach (var objectKind in objectKinds)
        {
            if (modSidecars.TryGetValue(objectKind, out var sidecar)
                && sidecar.ResourceObservationStamp is { Source.IsCurrent: false })
            {
                throw new LocalCaptureUnavailableException($"The local {objectKind} changed before capture publication");
            }
        }
    }

    private void CommitObservedModState(ObjectKind objectKind, LocalModCaptureSidecar? sidecar)
    {
        if (sidecar?.ResourceObservationStamp is not { } stamp)
        {
            _localPairModStateCache.ClearObjectState(objectKind);
            return;
        }

        _localPairModStateCache.ReplaceObjectState(objectKind, sidecar.ClonePhysicalReplacements(),
            sidecar.ActiveTransientGamePaths, stamp);
    }

    private IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> BuildLocalFileReplacementMap(
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> modSidecars)
    {
        var result = new Dictionary<ObjectKind, List<LocalFileReplacementData>>();
        foreach (var (objectKind, sidecar) in modSidecars.OrderBy(static pair => pair.Key))
        {
            var replacements = sidecar.BuildLocalFileReplacements();
            if (replacements.Count == 0)
            {
                continue;
            }

            result[objectKind] = replacements;
        }

        return result;
    }

    private readonly record struct LocalCaptureAdmission(bool CanCaptureIncrementally, ObjectKindSet DrawingKinds);

    private async Task<DateTimeOffset?> AdvanceCaptureActorAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed || _isZoning || _haltCharaDataCreation)
        {
            return null;
        }

        var hasBaseline = _outboundState.HasObserved;
        var now = DateTimeOffset.UtcNow;
        var dueAt = _captureActorState.GetNextAttemptAt(hasBaseline);
        if (dueAt is null || dueAt > now)
        {
            return dueAt;
        }

        try
        {
            var admission = await ObserveCaptureAdmissionAsync(cancellationToken).ConfigureAwait(false);
            if (IsDisposed || _isZoning || _haltCharaDataCreation)
            {
                return null;
            }

            now = DateTimeOffset.UtcNow;
            var attempt = _captureActorState.TryBegin(now, hasBaseline, admission.CanCaptureIncrementally,
                admission.DrawingKinds);
            if (!attempt.Started)
            {
                var nextAttemptAt = _captureActorState.GetNextAttemptAt(hasBaseline);
                if (nextAttemptAt is { } next && next > now)
                {
                    return next;
                }

                return _captureActorState.HasWork ? now.Add(CaptureAdmissionRetryDelay) : null;
            }

            await ExecuteCaptureAttemptAsync(attempt, cancellationToken).ConfigureAwait(false);
            return DateTimeOffset.UtcNow;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Local capture worker could not evaluate its next attempt");
            return _captureActorState.HasWork
                ? DateTimeOffset.UtcNow.Add(FullCaptureRetryBaseDelay)
                : null;
        }
    }

    private Task<LocalCaptureAdmission> ObserveCaptureAdmissionAsync(CancellationToken cancellationToken)
    {
        return _dalamudUtil.RunOnFrameworkAsync(() =>
        {
            var drawingKinds = ObjectKindSet.Empty;
            foreach (var handler in _playerRelatedObjects.Values)
            {
                if (handler.CurrentDrawCondition is not (GameObjectHandler.DrawCondition.None
                    or GameObjectHandler.DrawCondition.DrawObjectZero
                    or GameObjectHandler.DrawCondition.ObjectZero))
                {
                    drawingKinds = drawingKinds.Add(handler.ObjectKind);
                }
            }

            return new LocalCaptureAdmission(_dalamudUtil.GetIsPlayerPresent(), drawingKinds);
        }, cancellationToken);
    }

    private async Task ExecuteCaptureAttemptAsync(LocalCaptureActorAttempt attempt,
        CancellationToken cancellationToken)
    {
        if (attempt.Kind == LocalCaptureActorAttemptKind.Full)
        {
            LogModRefreshRequests(attempt.ModRefreshRequests, "capture");
            if (_isZoning || _haltCharaDataCreation)
            {
                // Resume/zone-end will wake us up again when necessary
                _captureActorState.CompleteFull(attempt, false, DateTimeOffset.UtcNow, false);
                return;
            }

            await ProcessFullCaptureAttemptAsync(attempt, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await ProcessIncrementalCaptureAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogDebug("Local capture canceled by its owner");
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Local capture batch failed before completion");
        }
    }

    private async Task ProcessFullCaptureAttemptAsync(LocalCaptureActorAttempt attempt, CancellationToken cancellationToken)
    {
        Logger.LogDebug("Creating caches for {objectKinds}", string.Join(", ", attempt.FullCaptureKinds));
        try
        {
            var capture = await CaptureFullOutboundAsync(attempt, cancellationToken).ConfigureAwait(false);
            foreach (var source in capture.SuccessfulSources)
            {
                source.CaptureSlot.MarkActiveCoveredByFull();
            }

            CommitFullOutboundCapture(capture, attempt.FullCaptureKinds);
            _captureActorState.CompleteFull(attempt, true, DateTimeOffset.UtcNow);
            Logger.LogDebug("Cache creation complete");
        }
        catch (Exception exception)
        {
            if (IsDisposed || (exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                _captureActorState.CompleteFull(attempt, false, DateTimeOffset.UtcNow, false);
                Logger.LogDebug("Cache creation canceled by its owner");
                return;
            }

            var retryDelay = _captureActorState.CompleteFull(attempt, false, DateTimeOffset.UtcNow);
            if (exception is LocalCaptureUnavailableException)
            {
                Logger.LogDebug("Deferring full capture for {retryDelay}: {reason}", retryDelay, exception.Message);
                return;
            }
            Logger.LogWarning(exception,
                "Error during cache creation processing; retaining the last good snapshot and retrying in {retryDelay}",
                retryDelay);
        }
    }

    private void RequestImmediateFullCapture(IEnumerable<ObjectKind> objectKinds, string reason)
    {
        RequestFullCapture(objectKinds, reason, TimeSpan.Zero);
    }

    private void RequestFullCapture(IEnumerable<ObjectKind> objectKinds, string reason, TimeSpan delay)
    {
        RequestFullCapture(ObjectKindSet.From(objectKinds), reason, delay);
    }

    private void RequestFullCapture(ObjectKindSet refreshKinds, string? reason, TimeSpan delay,
        TrackedModStateChangedMessage? modRefresh = null)
    {
        if (IsDisposed)
        {
            return;
        }

        if (refreshKinds.IsEmpty)
        {
            return;
        }

        if (reason is not null)
        {
            Logger.LogTrace("Queueing full capture for {reason} in {delay} ({objectKinds})", reason, delay,
                string.Join(", ", refreshKinds));
        }
        var dueAt = DateTimeOffset.UtcNow.Add(delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
        var firstRequest = _captureActorState.InvalidateFull(refreshKinds, dueAt, modRefresh?.Reason);
        if (firstRequest && modRefresh is not null)
        {
            Logger.LogDebug("Queued observed mod refresh for {objectKind}: {reason}, {gamePath} => {filePath}",
                modRefresh.ObjectKind, modRefresh.Reason, modRefresh.GamePath, modRefresh.FilePath);
        }

        _captureWorker.Signal();
    }

    private void LogModRefreshRequests(LocalModRefreshRequests requests, string stage)
    {
        if (requests.IsEmpty || !Logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        Logger.LogDebug(
            "Observed mod refresh requests at {stage}: missing baseline={baselineCount} ({baselineKinds}), " +
            "missing hash={hashCount} ({hashKinds}), mapping changed={mappingCount} ({mappingKinds})",
            stage, requests.MissingBaselineCount, string.Join(", ", requests.MissingBaselineKinds),
            requests.MissingHashCount, string.Join(", ", requests.MissingHashKinds),
            requests.MappingChangedCount, string.Join(", ", requests.MappingChangedKinds));
    }

    private void PublishLocalOutboundStateCommitted(IReadOnlyCollection<ObjectKind> changedObjectKinds,
        bool fileReplacementsInvalidated)
    {
        Mediator.Publish(new LocalOutboundStateCommittedMessage(changedObjectKinds, fileReplacementsInvalidated));
    }
}