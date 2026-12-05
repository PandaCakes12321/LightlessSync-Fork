using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Sound;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler : DisposableMediatorSubscriberBase, IPairHandler, IPairTargetEffectAdmission
{
    private readonly Pair _pair;
    private readonly IFramework _framework;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ActorObjectService _actorObjectService;
    private readonly ActorDrawReadinessService _actorDrawReadiness;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly IpcManager _ipcManager;
    private readonly FileDownloadManager _downloadManager;
    private readonly FileCacheManager _fileCacheManager;
    private readonly BlacklistService _blacklist;
    private readonly SoundActivityMonitor _soundActivityMonitor;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly XivDataAnalyzer _xivDataAnalyzer;
    private readonly PairProcessingLimiter _pairProcessingLimiter;
    private readonly ServerConfigurationManager _serverConfigManager;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly PapAnimationService _papAnimationService;
    private readonly CharacterSyncAlgebra _characterSyncAlgebra;
    private readonly PenumbraIntegration _penumbraIntegration;
    private readonly PulsarIntegration _pulsarIntegration;

    private readonly PairModAssetPreparer _modAssetPreparer;
    private readonly PairPlayerReconciler _playerReconciler;
    private readonly IPairAnimationPolicy _animationPolicy;
    private readonly PairApplyChangeSetResolver _applyChangeSetResolver;
    private readonly PairRedrawManager _pairRedrawManager;
    private readonly PairApplyMetricsTracker _applyMetricsTracker;
    private readonly PairOwnedObjectSyncCoordinator _ownedObjectSyncCoordinator;
    private readonly PairInboundFilterPolicy _inboundFilterPolicy;
    private readonly PairHandlerRealizationLease _realizationHandlerLease = new(Guid.NewGuid());
    private PairTarget? _playerRealizationTarget;
    private readonly PairIntegrationCleanupRunner _integrationCleanupRunner;
    private readonly PairIntegrationApplyRunner _integrationApplyRunner;
    private readonly IReadOnlyDictionary<ObjectKind, PairOwnedObjectHandler> _ownedObjectHandlers;
    private readonly PairIntegrationEffectReceipts _effectReceipts = new();
    private readonly PairPenumbraSession _penumbraSession;
    private readonly PairChangeType _allPlayerFieldTypes;
    private readonly Lock _pauseTransitionGate = new();
    private readonly Lock _realizationTargetGate = new();
    private readonly Lock _desiredPublicationGate = new();
    private readonly PairCleanupQuiescenceGate _cleanupQuiescenceGate = new();

    private readonly SemaphoreSlim _integrationLifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCancellationTokenSource = new();
    private readonly PairPlayerReplacementWorker _visibleReplacement;

    private nint _currentTrackedAddress;
    private long _nextPlayerTargetIncarnation;
    private int _realizationLifetimeRetired;
    private PairTargetIncarnationLease? _activePlayerTargetEffect;
    private GameObjectHandler? _deferredPlayerTargetBind;
    private PairTargetIncarnationLease? _deferredPlayerTargetRetire;

    private bool _pendingLastKnownAdopt;
    private nint _lastKnownAddress = nint.Zero;
    private string? _lastKnownName;

    private CancellationTokenSource? _pauseCancellationTokenSource;

    private PairCleanupQuiescenceGate.ClosureLease? _pauseQuiescenceLease;
    private Task _pauseTransitionTask = Task.CompletedTask;
    private bool _wasRevertedOnPause;
    private volatile bool _isPaused;
    private int _pauseRevertInProgress;
    private volatile bool _isVisible;
    private int _disposing;
    private int _terminalDisposalStarted;
    private string _retirementReason = "dispose";
    private CancellationToken _retirementCancellationToken;
    private Task _retirementAppearanceRelease = Task.CompletedTask;

    private readonly TaskCompletionSource _terminalDisposalCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTime _nextActorLookupUtc = DateTime.MinValue;
    private long _dormantSinceUtcTicks;
    private AnimationValidationSnapshotBuilder? _pendingSnapshotBuilder;

    private const int PlayerReadyWaitTimeoutMs = 60000;
    private const int PlayerReadyStepTimeoutMs = 1000;

    private const string RuntimeUnavailableReason =
        "Cannot apply character data: you are in GPose, a Cutscene or Penumbra/Glamourer is not available";
    private static readonly TimeSpan OwnedObjectRenderApplyPollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ActorLookupInterval = TimeSpan.FromSeconds(1);

    public string Ident { get; }
    public bool Initialized { get; private set; }
    private int _scheduledForDeletion;

    public bool ScheduledForDeletion
    {
        get => Volatile.Read(ref _scheduledForDeletion) != 0;
        set => Volatile.Write(ref _scheduledForDeletion, value ? 1 : 0);
    }

    public bool IsVisible => _isVisible;
    public long LastAppliedDataBytes { get; private set; } = -1;
    public long LastAppliedApproximateVRAMBytes { get; set; } = -1;
    public long LastAppliedApproximateEffectiveVRAMBytes { get; set; } = -1;
    public int MissingCriticalMods => _playerReconciler.MissingCriticalMods;
    public int MissingNonCriticalMods => _playerReconciler.MissingNonCriticalMods;
    public int MissingForbiddenMods => _playerReconciler.MissingForbiddenMods;
    public int MissingInvalidMods => _playerReconciler.MissingInvalidMods;
    public DateTime? LastDataReceivedAt => _pair.LastDataReceivedAt;
    public DateTime? LastApplyAttemptAt => _playerReconciler.LastApplyAttemptAt;
    public DateTime? LastSuccessfulApplyAt => _playerReconciler.LastSuccessfulApplyAt;
    public string? LastDownloadCancelReason { get; private set; }

    public DateTime? LastDownloadCancelAt { get; private set; }

    public string? LastVisibilityLossReason { get; private set; }

    public DateTime? LastVisibilityLossAt { get; private set; }

    internal DateTime? DormantSince
    {
        get
        {
            var ticks = Volatile.Read(ref _dormantSinceUtcTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    public string? LastFailureReason { get; private set; }

    public IReadOnlyList<string> LastBlockingConditions { get; private set; } = Array.Empty<string>();

    public bool IsApplying => _playerReconciler.IsApplying;
    public bool IsDownloading => _downloadManager.IsDownloadingFor(GetRuntimeKey());
    public int PendingDownloadCount => _downloadManager.GetPendingDownloadCount(GetRuntimeKey());
    public int ForbiddenDownloadCount => _downloadManager.ForbiddenTransferCount;

    public PairApplyMetricsInfo GetApplyMetrics() => _applyMetricsTracker.GetSnapshot();

    public Dictionary<string, object?>? GetDownloadManagerDiagnostics() => _downloadManager.GetDiagnosticInfo();

    public PairHeightThresholdDebugInfo GetHeightThresholdDebugInfo()
    {
        var diagnostic = _playerPerformanceService.GetHeightThresholdDiagnostic(_pair.UserData.UID);
        return diagnostic is { } value
            ? new PairHeightThresholdDebugInfo(
                true,
                value.Status.ToString(),
                value.Disposition.ToString(),
                value.UnavailableReason == PlayerHeightUnavailableReason.None ? null : value.UnavailableReason.ToString(),
                string.IsNullOrEmpty(value.Details) ? null : value.Details,
                value.EvaluatedAtUtc,
                value.InputFingerprint)
            : PairHeightThresholdDebugInfo.Empty;
    }

    public AnimationValidationSnapshot? LastAnimationValidationSnapshot { get; private set; }

    /// <summary>
    /// Captures rendered skeleton data and builds (or rebuilds) the animation validation snapshot.
    /// Called lazily from the debug animation validation explorer UI.
    /// </summary>
    public async Task RefreshRenderedSkeletonSnapshotAsync()
    {
        var handler = CurrentGameObjectHandler;
        if (handler == null || !IsVisible)
        {
            return;
        }

        var existingSnapshot = LastAnimationValidationSnapshot;
        var builder = _pendingSnapshotBuilder;

        if (existingSnapshot == null && builder == null)
        {
            return;
        }

        try
        {
            var renderedPartials = await _dalamudUtil
                                       .RunOnFrameworkAsync(() =>
                                           AnimationSkeletonUtility.GetRenderedPartialSkeletons(handler),
                                           _disposeCancellationTokenSource.Token)
                                       .ConfigureAwait(false) ??
                                   [];

            if (builder != null)
            {
                LastAnimationValidationSnapshot = builder.Build(renderedPartials);
            }
            else if (existingSnapshot != null)
            {
                LastAnimationValidationSnapshot = new AnimationValidationSnapshot
                {
                    PairDataSkeletons = existingSnapshot.PairDataSkeletons,
                    PairDataBodyBoneCount = existingSnapshot.PairDataBodyBoneCount,
                    PairDataBodyBucket = existingSnapshot.PairDataBodyBucket,
                    RenderedPartials = renderedPartials,
                    BlockedPaps = existingSnapshot.BlockedPaps,
                    ValidatedPaps = existingSnapshot.ValidatedPaps,
                    CapturedAtUtc = DateTime.UtcNow,
                };
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to refresh rendered skeleton for {handler}", GetLogIdentifier());
        }
    }

    public PairHandler(
        ILogger<PairHandler> logger,
        LightlessMediator mediator,
        Pair pair,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        IpcManager ipcManager,
        FileDownloadManager transferManager,
        PluginWarningNotificationService pluginWarningNotificationManager,
        DalamudUtilService dalamudUtil,
        IFramework framework,
        ActorObjectService actorObjectService,
        ActorDrawReadinessService actorDrawReadiness,
        FileCacheManager fileDbManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PlayerPerformanceService playerPerformanceService,
        XivDataAnalyzer xivDataAnalyzer,
        PairProcessingLimiter pairProcessingLimiter,
        ServerConfigurationManager serverConfigManager,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        PairAssetResolver assetResolver,
        PairAssetOptimizationScheduler assetOptimizationScheduler, PapAnimationService papAnimationService,
        PapRebuildArtifactProcessScope papRebuildProcessScope,
        LightlessConfigService configService,
        BlacklistService blacklist,
        SoundActivityMonitor soundActivityMonitor, PairInboundFilterPolicy inboundFilterPolicy,
        PairRedrawEventTracker redrawEventTracker, PenumbraIntegration penumbraIntegration,
        PulsarIntegration pulsarIntegration, PairIntegrationApplyRunner integrationApplyRunner,
        PairIntegrationCleanupFactory integrationCleanupFactory, CharacterSyncAlgebra characterSyncAlgebra) : base(logger,
        mediator)
    {
        // core services
        _pair = pair;
        Ident = pair.Ident;
        _isPaused = pair.IsEffectivelyPaused;
        if (_isPaused)
        {
            _pauseQuiescenceLease = _cleanupQuiescenceGate.Acquire();
        }

        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _ipcManager = ipcManager;
        _downloadManager = transferManager;
        _fileCacheManager = fileDbManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtil = dalamudUtil;
        _framework = framework;
        _actorObjectService = actorObjectService;
        _actorDrawReadiness = actorDrawReadiness;
        _lightlessConfigService = configService;
        _playerPerformanceService = playerPerformanceService;
        _xivDataAnalyzer = xivDataAnalyzer;
        _pairProcessingLimiter = pairProcessingLimiter;
        _serverConfigManager = serverConfigManager;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _papAnimationService = papAnimationService;
        _blacklist = blacklist;
        _soundActivityMonitor = soundActivityMonitor;
        _inboundFilterPolicy = inboundFilterPolicy;
        _characterSyncAlgebra = characterSyncAlgebra;
        _allPlayerFieldTypes = characterSyncAlgebra.PlayerFieldTypes;
        _penumbraIntegration = penumbraIntegration;
        _pulsarIntegration = pulsarIntegration;
        _penumbraSession = new PairPenumbraSession();
        _integrationCleanupRunner = integrationCleanupFactory.CreatePlayerRunner();
        var ownedIntegrationCleanupRunner = integrationCleanupFactory.CreateOwnedObjectRunner();

        // pair runtime
        _applyMetricsTracker = new PairApplyMetricsTracker(Logger, GetLogIdentifier(), configService);
        _animationPolicy = new PairAnimationPolicy(Logger, _papAnimationService, configService, papRebuildProcessScope,
            GetLogIdentifier);
        _pairRedrawManager = new PairRedrawManager(Logger, _ipcManager, _dalamudUtil, redrawEventTracker);

        // apply pipeline
        _applyChangeSetResolver = new PairApplyChangeSetResolver(_characterSyncAlgebra);
        _integrationApplyRunner = integrationApplyRunner;

        // owned object sync
        _ownedObjectHandlers = CreateOwnedObjectHandlers(ownedIntegrationCleanupRunner);
        _ownedObjectSyncCoordinator = new PairOwnedObjectSyncCoordinator(_ownedObjectHandlers, IsBlacklisted);
        _modAssetPreparer = new PairModAssetPreparer(Logger, Mediator, _downloadManager, fileDbManager, assetResolver,
            _playerPerformanceService, assetOptimizationScheduler, playerPerformanceConfigService, _lightlessConfigService,
            _textureDownscaleService, _pairProcessingLimiter, this,
            _disposeCancellationTokenSource.Token);
        _visibleReplacement = new PairPlayerReplacementWorker(CleanupVisibleReplacementAsync,
            DispatchVisibleReplacementAsync, BindLatestPlayerReplacement, CompleteVisibleReplacement,
            exception => Logger.LogWarning(exception, "Visible replacement failed for {handler}", GetLogIdentifier()),
            _disposeCancellationTokenSource.Token);
        _playerReconciler = new PairPlayerReconciler(this);
        Mediator.Subscribe<StorageCapacityRecoveredMessage>(this,
            _ => _playerReconciler.Wake(PairChangeType.ModdedPaths));
        RefreshOwnedObjectParentState();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Initialized)
        {
            return;
        }

        _soundActivityMonitor.Register(this);
        await _dalamudUtil.RunOnFrameworkAsync(TryBootstrapActorBindingForOnlineInit, cancellationToken)
            .ConfigureAwait(false);
        Initialized = true;
    }

    private Dictionary<ObjectKind, PairOwnedObjectHandler> CreateOwnedObjectHandlers(
        PairIntegrationCleanupRunner cleanupRunner)
    {
        Dictionary<ObjectKind, PairOwnedObjectHandler> handlers = [];
        foreach (var objectKind in PairTrackedObjectKinds.Owned)
        {
            handlers.Add(objectKind,
                new PairOwnedObjectHandler(Logger, Mediator, objectKind, _characterSyncAlgebra, Ident,
                    _actorObjectService, _dalamudUtil, _ipcManager, _cleanupQuiescenceGate, _realizationHandlerLease,
                    _penumbraSession, _integrationApplyRunner, cleanupRunner, _disposeCancellationTokenSource.Token));
        }

        return handlers;
    }

    private void RefreshOwnedObjectParentState()
    {
        var handler = CurrentGameObjectHandler;
        var playerAddress = handler?.Address ?? nint.Zero;
        var state = new PairOwnedObjectParentState(IsVisiblePlayerRuntimeOpen() && playerAddress != nint.Zero, playerAddress,
            handler?.EntityId ?? 0, CanApplyNow());
        _ownedObjectSyncCoordinator.UpdateParentState(state);
    }

    private void RequestOwnedObjectBootstrap()
    {
        RefreshOwnedObjectParentState();
        _ownedObjectSyncCoordinator.RequestBootstrap();
    }

    private DownloadPriority GetDownloadPriority()
    {
        if (!_lightlessConfigService.Current.PrioritizeDirectAndPreferredPairDownloads)
            return DownloadPriority.Normal;

        return _pair.IsDirectlyPaired || _pair.UserPair.OwnPermissions.IsSticky()
            ? DownloadPriority.High
            : DownloadPriority.Normal;
    }

    private void ClearDownloadState()
    {
        _downloadManager.ClearCharacterDownloads(GetRuntimeKey());
    }

    private string GetRuntimeKey()
    {
        var uid = _pair.UserData.UID;
        return !string.IsNullOrWhiteSpace(uid) ? uid : Ident;
    }

    bool IPairPerformanceSubject.IsPaused => IsPaused();

    bool IPairPerformanceSubject.IsDirectlyPaired => _pair.IsDirectlyPaired;

    bool IPairPerformanceSubject.HasStickyPermissions => _pair.UserPair.OwnPermissions.HasFlag(UserPermissions.Sticky);

    UserData IPairPerformanceSubject.UserData => _pair.UserData;

    string IPairPerformanceSubject.PlayerName => PlayerName ?? GetPrimaryAliasOrUid();

    bool IPairPerformanceSubject.IsCurrentHeightThresholdState(string? inputFingerprint)
    {
        if (ScheduledForDeletion || IsHandlerDisposing() || !_pair.TryLeaseCachedPlayer(out var lease))
        {
            return false;
        }

        using (lease)
        {
            if (!ReferenceEquals(lease.Handler, this) || !TryCreateEffectiveDesired(out var desired))
            {
                return false;
            }

            if (inputFingerprint is null)
            {
                return true;
            }

            var currentFingerprint = PlayerHeightThresholdService.CreateInputFingerprint(
                _characterSyncAlgebra.ExportFull(desired.Snapshot));
            return string.Equals(currentFingerprint, inputFingerprint, StringComparison.Ordinal);
        }
    }

    bool IPairPerformanceSubject.ShouldUseOriginalTexture(string hash) => _pair.ShouldUseOriginalTexture(hash);

    bool IPairPerformanceSubject.ShouldUseOriginalModel(string hash) => _pair.ShouldUseOriginalModel(hash);

    public nint PlayerCharacter => CurrentGameObjectHandler?.Address ?? nint.Zero;
    public uint PlayerCharacterId => CurrentGameObjectHandler?.EntityId ?? uint.MaxValue;
    public ulong PlayerObjectId => CurrentGameObjectHandler?.GameObjectId ?? ulong.MaxValue;

    public Guid PenumbraCollectionId =>
        _penumbraSession.Current?.CollectionId ?? Guid.Empty;

    public ushort LastKnownObjectIndex { get; private set; } = ushort.MaxValue;

    public IReadOnlyDictionary<string, string>? LastAppliedModPaths =>
        _penumbraSession.Current?.ModPaths;

    public string? LastAppliedManipulationData =>
        _penumbraSession.Current?.Manipulation;
    public string? PlayerName { get; private set; }
    public string PlayerNameHash => Ident;
    internal GameObjectHandler? CurrentGameObjectHandler { get; private set; }

    private bool IsIdentHash(string? hash)
    {
        return string.Equals(hash, Ident, StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString()
    {
        var alias = GetPrimaryAliasOrUid();
        return $"{alias}:{PlayerName ?? string.Empty}:{(PlayerCharacter != nint.Zero ? "HasChar" : "NoChar")}";
    }

    public void SetUploading(bool uploading)
    {
        var runtimeKey = GetRuntimeKey();
        Mediator.Publish(new PlayerUploadingMessage(runtimeKey, CurrentGameObjectHandler, uploading, runtimeKey));
    }

    private bool IsPaused()
    {
        return _isPaused;
    }

    private bool IsPauseBlockingRuntimeWork()
    {
        return IsPaused() || Volatile.Read(ref _pauseRevertInProgress) != 0;
    }

    private bool IsVisiblePlayerRuntimeOpen()
    {
        return IsVisible && !IsPauseBlockingRuntimeWork() && !_visibleReplacement.IsReplacing;
    }

    private UserPermissions GetCombinedPermissions()
    {
        return _pair.UserPair.OwnPermissions | _pair.UserPair.OtherPermissions;
    }

    private void NotifyPerformanceMetricsChanged()
    {
        Mediator.Publish(new PairPerformanceMetricsChangedMessage());
    }

    private CharacterSyncSnapshot ProjectBlockedPapForDiff(CharacterSyncSnapshot snapshot)
    {
        var replacements = snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player);
        if (replacements.IsDefaultOrEmpty)
        {
            return snapshot;
        }

        var projected = replacements.Where(replacement =>
                string.IsNullOrWhiteSpace(replacement.Hash) ||
                !_animationPolicy.IsBlockedPapHash(replacement.Hash) ||
                !replacement.GamePaths.Any(AssetPathClassifier.IsPapPath))
            .ToImmutableArray();
        if (projected.Length == replacements.Length)
        {
            return snapshot;
        }

        var builder = new CharacterSyncBuilder(snapshot);
        builder.SetFiles(PairChangeType.ModdedPaths, ObjectKind.Player, projected);
        return builder.Build();
    }

    private bool CanApplyNow()
    {
        return _dalamudUtil is
               {
                   ShouldBlockPairApplyDuringLoadScreen: false,
                   IsInCombat: false,
                   IsPerforming: false,
                   IsInInstance: false,
                   IsInCutscene: false,
                   IsInGpose: false
               }
               && _ipcManager.Penumbra.APIAvailable
               && _ipcManager.Glamourer.APIAvailable;
    }

    private bool HasDesiredState => _pair.HasReceivedState;

    private void InvalidateAppliedState()
    {
        _playerReconciler.ClearAcknowledged();
    }

    private bool CanStartPlayerReconciliation(out DateTimeOffset? retryAt)
    {
        var applyBlockRemaining = _dalamudUtil.PairApplyBlockRemaining;
        retryAt = PlayerReconciliationSchedule.RetryAtForRuntimeBlock(applyBlockRemaining, DateTimeOffset.UtcNow);
        if (applyBlockRemaining is not { } remaining || remaining > TimeSpan.Zero)
        {
            return false;
        }

        return IsVisiblePlayerRuntimeOpen() && CanApplyNow() && !IsHandlerDisposing();
    }

    private bool TryCreateEffectiveDesired(out PairEffectiveDesiredState desired)
    {
        if (!_pair.TryCaptureReceivedState(out var received))
        {
            desired = default!;
            return false;
        }

        var rawPatch = received.Authority;
        var projected = _inboundFilterPolicy.Project(rawPatch, GetCombinedPermissions(), PlayerCharacterId);
        var snapshot = _characterSyncAlgebra.ApplyPatch(CharacterSyncAlgebra.Empty, projected).Snapshot;
        var authoritativePatch = _characterSyncAlgebra.CreatePatch(snapshot, rawPatch.Fields);
        var playerTypes = rawPatch.Fields
            .Where(static field => field.ObjectKind == ObjectKind.Player || field.Type == PairChangeType.ModdedPaths)
            .Aggregate(PairChangeType.None, static (types, field) => types | field.Type);
        desired = new PairEffectiveDesiredState(snapshot, authoritativePatch, playerTypes);
        return true;
    }

    private void RecordFailure(string reason, params string[] conditions)
    {
        LastFailureReason = reason;
        LastBlockingConditions = conditions.Length == 0 ? Array.Empty<string>() : conditions;
    }

    private void ClearFailureState()
    {
        LastFailureReason = null;
        LastBlockingConditions = Array.Empty<string>();
    }

    private async Task<PairIntegrationApplyReport?> ApplyPlayerCustomizationBatchAsync(PairApplyTargetContext targetContext,
        PairChangeType customizationChanges, PulsarPreparationResult pulsarPreparation)
    {
        var handler = GetPlayerHandlerBoundTo(targetContext.Target);
        if (handler is null)
        {
            return null;
        }

        if (customizationChanges.Has(PairChangeType.Manipulation))
        {
            var beforeManipulation = _integrationApplyRunner.HasBeforePenumbraManipulationWork(customizationChanges)
                ? await _dalamudUtil.RunOnFrameworkAsync(() =>
                        _integrationApplyRunner.ExecuteBeforePenumbraManipulationOnFrameworkThread(targetContext),
                        targetContext.CancellationToken)
                    .ConfigureAwait(false)
                : PairIntegrationApplyReport.Empty;
            if (!beforeManipulation.AllowsCharacterCommit)
            {
                return beforeManipulation;
            }

            var manipulation = await _penumbraIntegration.ApplyManipulationAsync(targetContext, GetRuntimeKey())
                .ConfigureAwait(false);
            var manipulationStep = new PairIntegrationApplyStepReport(PairChangeType.Manipulation, manipulation);
            if (!manipulation.AllowsCharacterCommit)
            {
                return new PairIntegrationApplyReport([.. beforeManipulation.Steps, manipulationStep]);
            }

            var hasAfterManipulationWork =
                _integrationApplyRunner.HasPlayerAfterPenumbraManipulationWork(customizationChanges);
            var afterManipulation = hasAfterManipulationWork
                ? await _dalamudUtil.RunOnFrameworkAsync(() =>
                        _integrationApplyRunner.ExecutePlayerAfterPenumbraManipulationOnFrameworkThread(targetContext,
                            pulsarPreparation), targetContext.CancellationToken)
                    .ConfigureAwait(false)
                : PairIntegrationApplyReport.Empty;
            return new PairIntegrationApplyReport(
                [.. beforeManipulation.Steps, manipulationStep, .. afterManipulation.Steps]);
        }

        return await _dalamudUtil.RunOnFrameworkAsync(() =>
                _integrationApplyRunner.ExecutePlayerAllOnFrameworkThread(targetContext, pulsarPreparation),
                targetContext.CancellationToken)
            .ConfigureAwait(false);
    }

    public Task RetireAsync(string reason)
    {
        return RetireAsync(reason, CancellationToken.None);
    }

    public Task RetireAsync(string reason, CancellationToken cancellationToken)
        => RetireAsync(reason, cancellationToken, Task.CompletedTask);

    public Task RetireAsync(string reason, CancellationToken cancellationToken, Task appearanceRelease)
    {
        _retirementAppearanceRelease = appearanceRelease;
        ScheduledForDeletion = true;
        _retirementReason = reason;
        _retirementCancellationToken = cancellationToken;
        Dispose();
        return _terminalDisposalCompletion.Task;
    }

    protected override void Dispose(bool disposing)
    {
        Task cancellationCompletion = Task.CompletedTask;
        if (disposing)
        {
            _ = _cleanupQuiescenceGate.BeginTerminalQuiescence();
            Volatile.Write(ref _disposing, 1);
            cancellationCompletion = _disposeCancellationTokenSource.CancelAsync();
            _ = _visibleReplacement.StopAsync();
        }

        _soundActivityMonitor.Unregister(this);
        base.Dispose(disposing);
        if (Interlocked.Exchange(ref _terminalDisposalStarted, 1) == 0)
        {
            Task cleanupTask;
            try
            {
                cleanupTask = ShutdownSequence.RunAsync(
                    () => cancellationCompletion,
                    () => RunTerminalCleanupAsync(_retirementReason, _retirementCancellationToken));
            }
            catch (Exception exception)
            {
                cleanupTask = Task.FromException(exception);
            }

            _ = CompleteTerminalDisposalAsync(cleanupTask);
        }
    }

    private async Task CompleteTerminalDisposalAsync(Task cleanupTask)
    {
        try
        {
            await DisposeRealizationLifecycleAfterAsync(cleanupTask).ConfigureAwait(false);
            _terminalDisposalCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _terminalDisposalCompletion.TrySetException(exception);
        }
        finally
        {
            _disposeCancellationTokenSource.Dispose();
        }
    }

    private async Task DisposeRealizationLifecycleAfterAsync(Task cleanupTask)
    {
        try
        {
            await cleanupTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Terminal cleanup failed for {handler}", GetLogIdentifier());
        }

        try
        {
            await _playerReconciler.Completion.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Player reconciliation shutdown failed for {handler}", GetLogIdentifier());
        }

        await _visibleReplacement.StopAsync().ConfigureAwait(false);
        try
        {
            await _ownedObjectSyncCoordinator.RetireAsync(_retirementReason, false, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Owned-object retirement failed for {handler}", GetLogIdentifier());
        }

        _ownedObjectSyncCoordinator.Dispose();
        CurrentGameObjectHandler?.Dispose();
        CurrentGameObjectHandler = null;
        PlayerName = null;
        InvalidateAppliedState();
        ResetApplyState();
        if (_penumbraSession.Current is null)
        {
            (_animationPolicy as IDisposable)?.Dispose();
        }

        await _integrationLifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _realizationLifetimeRetired, 1);
            if (_penumbraIntegration.CloseSessionAndRelinquishCollection(_penumbraSession) is { } relinquishedCollection)
            {
                Logger.LogDebug(
                    "Relinquished unreleased Penumbra collection {collectionId} to janitor during terminal disposal of {handler}",
                    relinquishedCollection, GetLogIdentifier());
            }

            _effectReceipts.Clear();
        }
        finally
        {
            _integrationLifecycleGate.Release();
            _integrationLifecycleGate.Dispose();
        }
    }

    private bool IsHandlerDisposing()
    {
        return Volatile.Read(ref _disposing) != 0;
    }

    private bool IsPluginUnloadActive()
    {
        return FrameworkUnloadUtility.IsPluginUnloadActive(_framework);
    }

    private bool IsGameFrameworkExiting()
    {
        return FrameworkUnloadUtility.IsGameFrameworkExiting();
    }

    private bool IsExpectedOperationCancellation(CancellationToken token)
    {
        return token.IsCancellationRequested || IsHandlerDisposing() || IsPluginUnloadActive() || IsGameFrameworkExiting();
    }

    private bool BlockIfBlacklisted(string where, Guid? appBase = null)
    {
        if (!IsBlacklisted())
        {
            return false;
        }

        var user = _pair.UserData;
        var blacklistKey = !string.IsNullOrWhiteSpace(user.UID) ? user.UID : Ident;

        if (appBase.HasValue)
        {
            Logger.LogInformation("[BASE-{appBase}] {handler}: Blocked ({where}) - UID is blacklisted: {uid}", appBase.Value,
                GetLogIdentifier(), where, blacklistKey);
        }
        else
        {
            Logger.LogInformation("{handler}: Blocked ({where}) - UID is blacklisted: {uid}", GetLogIdentifier(), where,
                blacklistKey);
        }

        // stop any in flight work and prevent retries from spinning
        CancelRuntimeOperations($"blacklist ({where})");

        RecordFailure("User is blacklisted", "Blacklisted");
        SetUploading(false);

        return true;
    }

    private bool IsBlacklisted()
    {
        var uid = _pair.UserData.UID;
        return (!string.IsNullOrWhiteSpace(uid) && _blacklist.IsBlacklisted(uid)) ||
               _blacklist.IsBlacklisted(Ident);
    }

    private string GetPrimaryAliasOrUid()
    {
        return string.IsNullOrEmpty(_pair.UserData.AliasOrUID) ? Ident : _pair.UserData.AliasOrUID;
    }

    private string GetLogIdentifier()
    {
        var alias = GetPrimaryAliasOrUid();
        return string.Equals(alias, Ident, StringComparison.Ordinal) ? alias : $"{alias} ({Ident})";
    }

    private void LogDownloadCancellation(string reason)
    {
        LastDownloadCancelReason = reason;
        LastDownloadCancelAt = DateTime.UtcNow;

        var inFlight = _downloadManager.IsDownloadingFor(GetRuntimeKey());
        if (inFlight)
        {
            Logger.LogTrace("{handler}: Cancelling in-flight download ({reason})", GetLogIdentifier(), reason);
        }
    }

    private void CancelPlayerRealization(string reason)
    {
        _playerReconciler.CancelActive(reason);
    }

    private void CancelLivePlayerApply()
    {
        _playerReconciler.CancelLiveApply();
    }

    private void CancelPauseOperation()
    {
        _pauseCancellationTokenSource?.CancelDispose();
        _pauseCancellationTokenSource = null;
    }

    private void CancelRuntimeOperations(string downloadReason)
    {
        CancelPlayerRealization(downloadReason);
        CancelPauseOperation();
    }

    private CancellationTokenSource CreateOperationCancellation()
    {
        return CancellationTokenSource.CreateLinkedTokenSource(_disposeCancellationTokenSource.Token);
    }

    internal void RoutePenumbraInitialized(PenumbraRuntimeSession runtimeSession)
    {
        _penumbraIntegration.ActivateRuntimeSession(_penumbraSession, runtimeSession);
        if (!IsVisible && CurrentGameObjectHandler is not null)
        {
            PlayerName = string.Empty;
            Mediator.Publish(new RefreshUiMessage(_pair.UserData.UID));
            CurrentGameObjectHandler.Dispose();
            CurrentGameObjectHandler = null;
        }

        // A Penumbra restart invalidates collection handles even while this pair is
        // paused or invisible. EnableSync retries the data when apply is allowed again.
        _playerReconciler.InvalidateAndWake(PairChangeType.ModdedPaths | PairChangeType.Manipulation);
        EnableSync();
    }

    internal void RoutePenumbraDisposed(PenumbraRuntimeSession runtimeSession)
    {
        _penumbraIntegration.InvalidateRuntimeSession(_penumbraSession, runtimeSession);
    }

    internal void RoutePenumbraCollectionsChanged(PenumbraRuntimeSession runtimeSession)
    {
        if (!IsVisiblePlayerRuntimeOpen() || IsHandlerDisposing() ||
            _penumbraSession.Current is not { Assignment: { } target, IsQuiesced: false } collection ||
            !collection.Handle.BelongsTo(runtimeSession))
            return;

        ExecutePlayerTargetEffectOnFrameworkThread(target, admitted =>
        {
            if (_ipcManager.Penumbra.IsCollectionAssignedOnFrameworkThread(collection.Handle, admitted.ObjectIndex) == false)
                _playerReconciler.InvalidateAndWake(PairChangeType.ModdedPaths | PairChangeType.Manipulation);
        }, _disposeCancellationTokenSource.Token, true);
    }

    internal void RouteCriticalPluginsReady()
    {
        // This message only retries desired data. Penumbra-specific messages
        // handle collection invalidation when Penumbra restarts.
        RequestOwnedObjectBootstrap();
        EnableSync();
    }

    internal void RouteZoneSwitchEnd()
    {
        if (IsHandlerDisposing() || IsPauseBlockingRuntimeWork())
        {
            return;
        }

        if (IsVisible)
        {
            RequestOwnedObjectBootstrap();
            _playerReconciler.NotifyRuntimeMayApply();
            return;
        }

        _ = RepairActorBindingAfterZoneSwitchAsync();
    }

    private async Task RepairActorBindingAfterZoneSwitchAsync()
    {
        try
        {
            await _dalamudUtil.RunOnFrameworkAsync(
                    RepairActorBindingAfterZoneSwitchOnFrameworkThread, _disposeCancellationTokenSource.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeCancellationTokenSource.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Failed to repair the actor binding after a zone switch for {handler}",
                GetLogIdentifier());
        }
    }

    private void RepairActorBindingAfterZoneSwitchOnFrameworkThread()
    {
        if (IsHandlerDisposing() || IsPauseBlockingRuntimeWork() || IsVisible)
        {
            return;
        }

        if (_actorObjectService.HooksActive)
        {
            _ = TryBootstrapFromTrackerSnapshot();
            return;
        }

        TryAdoptLastKnownAddress();
        TryResolveActorOnDemand();
    }

    internal void RouteClassJobChanged(ClassJobChangedMessage message)
    {
        if (message.GameObjectHandler == CurrentGameObjectHandler)
        {
            _pairRedrawManager.QueueNextApplyPlayerRedraw(PairRedrawDecision.HardRedraw);
        }
    }

    internal void RouteConfiguredRuntimePauseStart()
    {
        RefreshOwnedObjectParentState();
        CancelLivePlayerApply();
    }

    internal void RouteConfiguredRuntimePauseEnd()
    {
        RequestOwnedObjectBootstrap();
        _playerReconciler.NotifyRuntimeMayApply();
    }

    internal void RouteDelayedFrameworkUpdate()
    {
        if (_dalamudUtil.IsZoning)
        {
            return;
        }

        if (_actorObjectService.HooksActive)
        {
            return;
        }

        TryAdoptLastKnownAddress();
        TryResolveActorOnDemand();
    }

    private void Initialize(string name, nint address)
    {
        // Replace the game-object handler with one for the newly tracked address.
        UpdateResolvedPlayerName(name);
        UpdateLastKnownActor(address, name);
        CurrentGameObjectHandler?.Dispose();
        CurrentGameObjectHandler = null;
        CurrentGameObjectHandler =
            _gameObjectHandlerFactory.CreateOnFramework(ObjectKind.Player, GetValidatedActorAddress, false);
        BindPlayerRealizationTarget(CurrentGameObjectHandler);
        var resolvedName = !string.IsNullOrWhiteSpace(CurrentGameObjectHandler.Name) ? CurrentGameObjectHandler.Name : name;
        UpdateResolvedPlayerName(resolvedName);
        UpdateLastKnownActor(CurrentGameObjectHandler.Address, resolvedName);

        var user = _pair.UserData;
        if (!string.IsNullOrEmpty(user.UID))
        {
            _serverConfigManager.AutoPopulateNoteForUid(user.UID, name);
        }
    }

    private bool BindPlayerRealizationTarget(GameObjectHandler handler)
    {
        var address = handler.Address;
        var objectIndex = handler.ObjectIndex;
        if (!IsCurrentPlayerHandler(handler))
        {
            return false;
        }

        lock (_realizationTargetGate)
        {
            if (_activePlayerTargetEffect is not null)
            {
                if (!_deferredPlayerTargetRetire.HasValue)
                {
                    _deferredPlayerTargetBind = handler;
                }

                return true;
            }

            if (!IsCurrentPlayerHandler(handler) || handler.Address != address || handler.ObjectIndex != objectIndex)
            {
                return false;
            }

            var previous = _playerRealizationTarget;
            _playerRealizationTarget = new PairTarget(ObjectKind.Player, address, objectIndex, Ident,
                new PairTargetIncarnationLease(_realizationHandlerLease.SessionId, ObjectKind.Player,
                    checked(++_nextPlayerTargetIncarnation)));
            InvalidateTriangles();
            _playerReconciler.ClearAcknowledged();
            if (previous is { } retired)
            {
                _ = ReleasePulsarTargetAsync(retired.Lease);
            }
        }

        _playerReconciler.Wake(_allPlayerFieldTypes);
        return true;
    }

    private void BeginPlayerTargetEffectUnsafe(PairTargetIncarnationLease lease)
    {
        if (_activePlayerTargetEffect.HasValue)
        {
            throw new InvalidOperationException("Nested player target effects are not supported.");
        }

        _activePlayerTargetEffect = lease;
    }

    private (GameObjectHandler? Handler, PairTargetIncarnationLease? Lease) CompletePlayerTargetEffectUnsafe(
        PairTargetIncarnationLease lease)
    {
        if (_activePlayerTargetEffect != lease)
        {
            throw new InvalidOperationException("The completed player target effect does not match the active lease.");
        }

        (GameObjectHandler? Handler, PairTargetIncarnationLease? Lease) transition = _deferredPlayerTargetRetire.HasValue
            ?
            (Handler: null, Lease: _deferredPlayerTargetRetire)
            : _deferredPlayerTargetBind is { } handler
                ? (Handler: handler, Lease: lease)
                : default;

        _activePlayerTargetEffect = null;
        _deferredPlayerTargetBind = null;
        _deferredPlayerTargetRetire = null;
        return transition;
    }

    private void ApplyDeferredPlayerTargetTransition(
        (GameObjectHandler? Handler, PairTargetIncarnationLease? Lease) transition)
    {
        if (transition.Handler is { } handler)
        {
            if (!BindPlayerRealizationTarget(handler))
            {
                RetirePlayerRealizationTarget(transition.Lease);
            }
        }
        else if (transition.Lease.HasValue)
        {
            RetirePlayerRealizationTarget(transition.Lease);
        }
    }

    private bool TryCaptureCurrentPlayerRealization(GameObjectHandler handler, out PairTarget target)
    {
        if (!IsCurrentPlayerHandler(handler) || !EnsurePlayerRealizationTarget(handler))
        {
            target = default;
            return false;
        }

        PairTarget? captured;
        lock (_realizationTargetGate)
        {
            captured = _playerRealizationTarget;
        }

        if (captured is not { IsValid: true } currentTarget ||
            !IsHandlerBoundToTarget(handler, currentTarget) ||
            !IsRealizationLifetimeCurrent(_realizationHandlerLease) ||
            !IsCurrentPlayerHandler(handler))
        {
            target = default;
            return false;
        }

        target = currentTarget;
        return true;
    }

    private bool IsCurrentPlayerRealizationTarget(PairTarget target)
    {
        lock (_realizationTargetGate)
        {
            return _playerRealizationTarget == target &&
                   target.IsValid &&
                   IsHandlerBoundToTarget(CurrentGameObjectHandler, target) &&
                   IsRealizationLifetimeCurrent(_realizationHandlerLease);
        }
    }

    private GameObjectHandler? GetPlayerHandlerBoundTo(PairTarget target)
    {
        var handler = CurrentGameObjectHandler;
        return IsHandlerBoundToTarget(handler, target) ? handler : null;
    }

    private static bool IsHandlerBoundToTarget(GameObjectHandler? handler, PairTarget target)
    {
        return handler is not null && handler.Address == target.Address && handler.ObjectIndex == target.ObjectIndex;
    }

    private bool IsCurrentPlayerHandler([NotNullWhen(true)] GameObjectHandler? handler)
    {
        return handler is { Address: not 0 } && ReferenceEquals(handler, CurrentGameObjectHandler);
    }

    private bool IsRealizationLifetimeCurrent(PairHandlerRealizationLease lease)
    {
        return Volatile.Read(ref _realizationLifetimeRetired) == 0 && lease.IsValid && lease == _realizationHandlerLease;
    }

    private bool EnsurePlayerRealizationTarget(GameObjectHandler handler)
    {
        if (handler.Address == nint.Zero)
        {
            return false;
        }

        lock (_realizationTargetGate)
        {
            if (_playerRealizationTarget is { } current && IsHandlerBoundToTarget(handler, current))
            {
                return true;
            }
        }

        // Covers a handler whose address arrived after construction as well as
        // an in-place address/object-index replacement.
        return BindPlayerRealizationTarget(handler);
    }

    private bool ExecutePlayerApplyTargetOnFrameworkThread(PairTarget target, Func<PairTarget, bool> action,
        CancellationToken cancellationToken, out bool actionSucceeded)
    {
        var succeeded = false;
        var executed = ExecutePlayerTargetEffectOnFrameworkThread(
            target, admitted => succeeded = action(admitted), cancellationToken, true);
        actionSucceeded = succeeded;
        return executed;
    }

    private bool ExecutePlayerTargetEffectOnFrameworkThread(PairTarget target, Action<PairTarget> action,
        CancellationToken cancellationToken, bool requireVisible)
    {
        _dalamudUtil.EnsureIsOnFramework();
        (GameObjectHandler? Handler, PairTargetIncarnationLease? Lease) transition = default;
        try
        {
            lock (_realizationTargetGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!CanExecutePlayerTargetEffectUnsafe(target, requireVisible))
                {
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                BeginPlayerTargetEffectUnsafe(target.Lease);
                try
                {
                    action(target);
                    return true;
                }
                finally
                {
                    transition = CompletePlayerTargetEffectUnsafe(target.Lease);
                }
            }
        }
        finally
        {
            ApplyDeferredPlayerTargetTransition(transition);
        }
    }

    private bool CanExecutePlayerTargetEffectUnsafe(PairTarget target, bool requireVisible)
    {
        if (_playerRealizationTarget != target)
        {
            return false;
        }

        // Cleanup may run after the visible binding is gone. Apply additionally
        // requires the pair to remain visible and bound to this target.
        if (requireVisible &&
            (!IsVisible || IsPauseBlockingRuntimeWork() || !IsHandlerBoundToTarget(CurrentGameObjectHandler, target)))
        {
            return false;
        }

        if (!_dalamudUtil.TryGetCharacterAddressByObjectIndex(target.ObjectIndex, out var indexedAddress) ||
            indexedAddress != target.Address)
        {
            return false;
        }

        return _dalamudUtil.TryGetHashedCIDFromAddress(target.Address, out var currentIdentity) &&
               IsIdentHash(currentIdentity);
    }

    private void RetirePlayerRealizationTarget(PairTargetIncarnationLease? expectedLease = null)
    {
        lock (_realizationTargetGate)
        {
            if (_activePlayerTargetEffect is { } active)
            {
                _deferredPlayerTargetBind = null;
                _deferredPlayerTargetRetire = expectedLease ?? active;
                return;
            }

            if (_playerRealizationTarget is not { } current || (expectedLease is { } expected && current.Lease != expected))
            {
                return;
            }

            _playerRealizationTarget = null;
            InvalidateTriangles();
            _playerReconciler.ClearAcknowledged();
            _ = ReleasePulsarTargetAsync(current.Lease);
        }
    }

    private async Task ReleasePulsarTargetAsync(PairTargetIncarnationLease lease)
    {
        if (IsGameFrameworkExiting())
        {
            return;
        }

        try
        {
            // for Pulsar, playback isn't *actually* bound to an in-game object; the API just pretends it is...
            // which was probably a mistake. but, here we are. so anyway, we need to clean up Pulsar ourselves,
            // for sure, rather than assuming Pulsar will do it.
            var result = await _pulsarIntegration.ReleaseTargetAsync(_effectReceipts, lease).ConfigureAwait(false);
            if (!result.IsSuccessful)
            {
                Logger.LogWarning("Pulsar target release deferred for {handler}: {reason}",
                    GetLogIdentifier(), result.Reason);
            }
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Pulsar target release failed for {handler}", GetLogIdentifier());
        }
    }

    private bool TryCapturePlayerCleanupTarget(out PairTarget target)
    {
        lock (_realizationTargetGate)
        {
            if (_playerRealizationTarget is not { } captured)
            {
                target = default;
                return false;
            }

            target = captured;
            return true;
        }
    }

    private async ValueTask<bool> ExecutePlayerCleanupTargetAsync(PairTarget target, Action<PairTarget> action,
        CancellationToken cancellationToken)
    {
        // Check cancellation in the framework callback before validating the target.
        // Once validated, finish the synchronous IPC and receipt update together.
        return await _dalamudUtil
            .RunOnFrameworkAsync(() => ExecutePlayerTargetEffectOnFrameworkThread(target, action, cancellationToken, false),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private void ResetApplyState()
    {
        _pairRedrawManager.Reset();
        _ownedObjectSyncCoordinator.Reset();
        _playerReconciler.ResetDiagnostics();
    }

    internal void RouteZoneSwitchStart()
    {
        HandleVisibilityLoss("zone switch start");
    }

    internal void RouteTemporaryApplyGateClosed()
    {
        RefreshOwnedObjectParentState();
        CancelLivePlayerApply();
    }

    internal void RouteTemporaryApplyGateOpened()
    {
        RequestOwnedObjectBootstrap();
        EnableSync();
    }

    internal void RoutePluginReady(PairChangeType types)
    {
        RefreshOwnedObjectParentState();
        _ownedObjectSyncCoordinator.RequestPluginReady(types);
        _playerReconciler.InvalidateAndWake(types);
    }

    private Task<bool> WaitForPlayerReadyAsync(
        Guid applicationId, GameObjectHandler handler, CancellationToken token)
    {
        return PairActorReadyWait.WaitAsync(Logger, _dalamudUtil, _actorDrawReadiness,
            new PairActorReadyWaitRequest(applicationId, handler, PlayerReadyWaitTimeoutMs, PlayerReadyStepTimeoutMs,
                "initial apply", OwnedObjectRenderApplyPollInterval, true), token);
    }

    private void LogApplyCharacterDataState(Guid applicationBase, bool forceReplay)
    {
        Logger.LogDebug("[BASE-{appbase}] Applying data for {player}, forceReplay: {forceReplay}", applicationBase,
            GetLogIdentifier(), forceReplay);
    }

    private bool TryDeferForRuntimeState(Guid applicationBase, UserData user)
    {
        if (_dalamudUtil.IsInCombat || _dalamudUtil.IsPerforming || _dalamudUtil.IsInInstance)
        {
            const string reason =
                "Cannot apply character data while a configured combat, performance, or instance/duty pause is active; deferring application";
            Mediator.Publish(
                new EventMessage(new Event(PlayerName, user, nameof(PairHandler), EventSeverity.Warning, reason)));
            Logger.LogDebug(
                "[BASE-{appBase}] Received data while a configured combat, performance, or instance/duty pause is active",
                applicationBase);
            SetUploading(false);
            LogApplyCheckState(applicationBase, "ConfiguredRuntimePause");
            return true;
        }

        var unavailableCondition = _dalamudUtil.IsInCutscene || _dalamudUtil.IsInGpose ? "CutsceneOrGpose" : null;
        if (unavailableCondition is null && _dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
        {
            Logger.LogDebug("[BASE-{appBase}] Deferring apply for {handler}: load screen still active", applicationBase,
                GetLogIdentifier());
            LogApplyCheckState(applicationBase, "LoadScreen");
            RecordFailure("Load screen active", "LoadScreen");
            SetUploading(false);
            return true;
        }

        if (unavailableCondition is null && _ipcManager.Penumbra.APIAvailable && _ipcManager.Glamourer.APIAvailable)
        {
            return false;
        }

        unavailableCondition ??= "PluginUnavailable";
        Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandler), EventSeverity.Warning,
            RuntimeUnavailableReason)));
        Logger.LogInformation(
            "[BASE-{appbase}] Application of data for {player} while in cutscene/gpose or Penumbra/Glamourer unavailable, returning",
            applicationBase, GetLogIdentifier());
        RecordFailure(RuntimeUnavailableReason, unavailableCondition);
        SetUploading(false);
        LogApplyCheckState(applicationBase, unavailableCondition);
        return true;
    }

    private void HandleUnavailableHandlerApply(Guid applicationBase, UserData user)
    {
        var actorNotReady = HasTrackedActorCandidate();
        if (!actorNotReady)
        {
            Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandler), EventSeverity.Warning,
                "Cannot apply character data: Receiving Player is in an invalid state, deferring application")));
        }

        Logger.LogDebug(
            "[BASE-{appBase}] Deferring apply for {handler}: {condition} (charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull})",
            applicationBase, GetLogIdentifier(),
            actorNotReady ? "tracked actor is present but handler is not ready" : "player is in an invalid state",
            CurrentGameObjectHandler is null, PlayerCharacter == IntPtr.Zero);
        var condition = actorNotReady ? "ActorNotReady" : "InvalidState";
        LogApplyCheckState(applicationBase, condition);
        RecordFailure(actorNotReady ? "Actor not ready" : "Invalid state", condition);
        SetUploading(false);
    }

    private void LogApplyCheckState(Guid applicationBase, string stage)
    {
        if (!Logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        Logger.LogDebug(
            "[BASE-{appBase}] Apply gate {stage} for {handler}: visible={visible} paused={paused} applying={applying} downloading={downloading} hasCached={cached} charaHandlerNull={charaNull} playerPtrZero={ptrZero} canApplyNow={canApplyNow} combat={combat} performing={performing} instance={instance} cutscene={cutscene} gpose={gpose} zoning={zoning} penumbra={penumbra} glamourer={glamourer} hooks={hooks} tracked=0x{tracked:X} lastKnown=0x{lastKnown:X}",
            applicationBase,
            stage,
            GetLogIdentifier(),
            IsVisible,
            IsPaused(),
            IsApplying, IsDownloading, HasDesiredState, CurrentGameObjectHandler == null,
            PlayerCharacter == IntPtr.Zero,
            CanApplyNow(),
            _dalamudUtil.IsInCombat,
            _dalamudUtil.IsPerforming,
            _dalamudUtil.IsInInstance,
            _dalamudUtil.IsInCutscene,
            _dalamudUtil.IsInGpose,
            _dalamudUtil.IsZoning,
            _ipcManager.Penumbra.APIAvailable,
            _ipcManager.Glamourer.APIAvailable,
            _actorObjectService.HooksActive, (long)_currentTrackedAddress, (long)_lastKnownAddress);
    }

    public void ApplyLastReceivedData(bool forced = false)
    {
        if (!IsSoundSyncEnabled())
        {
            ClearRecentSoundActivity();
        }

        lock (_desiredPublicationGate)
        {
            if (!TryCreateEffectiveDesired(out var desired))
            {
                return;
            }

            RefreshOwnedObjectParentState();
            _ownedObjectSyncCoordinator.ApplyDesired(desired, forced);
            _playerReconciler.SetDesired(desired, forced);
        }
    }

    public void InvalidateRemoteBaseline()
    {
        lock (_desiredPublicationGate)
        {
            _playerReconciler.ClearAll();
            _ownedObjectSyncCoordinator.InvalidateRemoteBaseline();
        }
    }

    private void SetVisibility(bool isVisible, string reason)
    {
        var wasVisible = _isVisible;
        if (wasVisible == isVisible)
        {
            return;
        }

        _isVisible = isVisible;
        InvalidateTriangles();

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("{handler}: visibility {from} -> {to} ({reason})", GetLogIdentifier(), wasVisible, isVisible,
                reason);
        }

        var user = _pair.UserData;
        Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandler), EventSeverity.Informational,
            "User Visibility Changed, now: " + (isVisible ? "Is Visible" : "Is not Visible"))));
        Mediator.Publish(new RefreshUiMessage(user.UID));
        Mediator.Publish(new VisibilityChange());
    }

    public Task SetPaused(bool paused)
    {
        lock (_pauseTransitionGate)
        {
            if (IsHandlerDisposing() || _isPaused == paused)
            {
                return _pauseTransitionTask;
            }

            PairCleanupQuiescenceGate.ClosureLease? transitionLease;
            if (paused)
            {
                transitionLease = _cleanupQuiescenceGate.Acquire();
                _pauseQuiescenceLease = transitionLease;
            }
            else
            {
                transitionLease = _pauseQuiescenceLease;
                _pauseQuiescenceLease = null;
            }

            _isPaused = paused;
            if (paused)
            {
                RefreshOwnedObjectParentState();
            }
            _pauseTransitionTask = _pauseTransitionTask
                .ContinueWith(
                    _ => paused
                        ? PauseInternalAsync(transitionLease ??
                                             throw new InvalidOperationException(
                                                 "A pause transition must own a mutation closure."))
                        : ResumeInternalAsync(transitionLease), TaskScheduler.Default)
                .Unwrap();
            return _pauseTransitionTask;
        }
    }

    internal void RouteFrameworkUpdate()
    {
        if (IsHandlerDisposing())
        {
            return;
        }

        if (_actorObjectService.HooksActive && !IsVisible)
        {
            return;
        }

        if (!_actorObjectService.HooksActive && string.IsNullOrEmpty(PlayerName) && CurrentGameObjectHandler is null)
        {
            var now = DateTime.UtcNow;
            if (now < _nextActorLookupUtc)
            {
                return;
            }

            _nextActorLookupUtc = now + ActorLookupInterval;
            _ = TryResolveActorOnDemand();
        }

        TryHandleVisibilityUpdate();
    }

    private void TryHandleVisibilityUpdate()
    {
        if (IsHandlerDisposing())
        {
            return;
        }

        if (_actorObjectService.HooksActive)
        {
            return;
        }

        if (CurrentGameObjectHandler?.Address != nint.Zero && !IsVisible && !IsPauseBlockingRuntimeWork())
        {
            HandleVisibilityGain();
        }
        else if (CurrentGameObjectHandler?.Address == nint.Zero && IsVisible)
        {
            HandleVisibilityLoss();
        }
    }

    private void HandleVisibilityGain()
    {
        if (IsHandlerDisposing())
        {
            return;
        }

        if (BlockIfBlacklisted(nameof(TryHandleVisibilityUpdate)))
            return;

        MarkActorRendered();
        SetVisibility(true, _dalamudUtil.IsZoning ? "visibility gain while zoning" : "visibility gain");
        RequestCurrentVisibleTargetReplay();
    }

    private void RequestCurrentVisibleTargetReplay()
    {
        RequestOwnedObjectBootstrap();
        _playerReconciler.Wake(_allPlayerFieldTypes);
    }

    private void HandleVisibilityLoss(string? cancellationReason = null)
    {
        if (IsHandlerDisposing())
        {
            return;
        }

        _visibleReplacement.Withdraw();
        CancelRuntimeOperations(cancellationReason ?? "visibility lost");
        var now = DateTime.UtcNow;
        if (Interlocked.CompareExchange(ref _dormantSinceUtcTicks, now.Ticks, 0) == 0)
        {
            LastVisibilityLossReason = cancellationReason;
            LastVisibilityLossAt = now;
        }

        SetVisibility(false, cancellationReason ?? "visibility loss");
        RefreshOwnedObjectParentState();
        RetirePlayerRealizationTarget();
        CurrentGameObjectHandler?.Invalidate();
        _currentTrackedAddress = nint.Zero;
        _pendingLastKnownAdopt = _lastKnownAddress != nint.Zero;
        LastAnimationValidationSnapshot = null;
        _pendingSnapshotBuilder = null;
        _ownedObjectSyncCoordinator.Reset();
    }

    private void MarkActorRendered()
    {
        Volatile.Write(ref _dormantSinceUtcTicks, 0);
    }

    private async Task PauseInternalAsync(PairCleanupQuiescenceGate.ClosureLease pauseLease)
    {
        var pauseOperationToken = default(CancellationToken);
        try
        {
            Logger.LogTrace("Pausing handler {handler}", GetLogIdentifier());
            CancelRuntimeOperations("pause");
            _wasRevertedOnPause = false;
            await pauseLease.Drain.ConfigureAwait(false);

            var hasRenderedHandler = CurrentGameObjectHandler is { Address: not 0 };

            var applicationId = Guid.NewGuid();
            CancelPauseOperation();
            _pauseCancellationTokenSource = CreateOperationCancellation();
            var revertToken = _pauseCancellationTokenSource.Token;
            pauseOperationToken = revertToken;
            Interlocked.Exchange(ref _pauseRevertInProgress, 1);
            PairCleanupReport? cleanupReport = null;
            try
            {
                cleanupReport = await RunPauseCleanupAsync(
                        token => _ownedObjectSyncCoordinator.CleanupCurrentBindingsAsync("pause", token),
                        token => RevertToRestoredAsync(applicationId, "pause", token), revertToken)
                    .ConfigureAwait(false);
                _wasRevertedOnPause = cleanupReport?.AnyEffectCompleted == true;
            }
            finally
            {
                // Cleanup invalidates the record of applied fields, even if cleanup
                // was partial or the pause is canceled. A canceled pause can replay
                // saved desired data; a confirmed pause has already cleared it.
                InvalidateAppliedState();
                Interlocked.Exchange(ref _pauseRevertInProgress, 0);
            }

            if (IsPaused())
            {
                SetVisibility(false, hasRenderedHandler ? "pause" : "pause without rendered handler");
                if (cleanupReport is { RequiresRetry: false })
                {
                    RetirePlayerRealizationTarget();
                }
            }
        }
        catch (OperationCanceledException ex) when (IsExpectedOperationCancellation(pauseOperationToken))
        {
            Logger.LogTrace(ex, "Pause canceled for handler {handler}", GetLogIdentifier());
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to pause handler {handler}", GetLogIdentifier());
        }
    }

    internal static async Task<PairCleanupReport?> RunPauseCleanupAsync(
        Func<CancellationToken, Task> cleanupOwnedObjects,
        Func<CancellationToken, Task<PairCleanupReport?>> cleanupPlayer,
        CancellationToken cancellationToken)
    {
        await cleanupOwnedObjects(cancellationToken).ConfigureAwait(false);
        var report = await cleanupPlayer(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return report;
    }

    private Task ResumeInternalAsync(PairCleanupQuiescenceGate.ClosureLease? pauseLease)
    {
        try
        {
            try
            {
                Logger.LogTrace("Resuming handler {handler}", GetLogIdentifier());
                var admissionReopened = pauseLease?.Release() == true;

                if (IsPaused() ||
                    !admissionReopened ||
                    ScheduledForDeletion ||
                    IsHandlerDisposing() ||
                    IsPauseBlockingRuntimeWork() ||
                    CurrentGameObjectHandler is null ||
                    CurrentGameObjectHandler.Address == nint.Zero)
                {
                    return Task.CompletedTask;
                }

                if (!IsVisible)
                {
                    SetVisibility(true, "resume");
                }

                var forceApply = _wasRevertedOnPause;
                _wasRevertedOnPause = false;

                if (HasDesiredState)
                {
                    ApplyLastReceivedData(forceApply);
                }
                else
                {
                    RequestOwnedObjectBootstrap();
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to resume handler {handler}", GetLogIdentifier());
            }

            return Task.CompletedTask;
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }

    private async Task<PairCleanupReport?> RevertToRestoredAsync(Guid applicationId, string reason,
        CancellationToken cancelToken, PairTarget? capturedCleanupTarget = null)
    {
        try
        {
            return await RunOrderedCleanupAsync(applicationId, reason, PairCleanupMode.RevertAndRetainStructuralSources,
                    CaptureCleanupTarget(capturedCleanupTarget), cancelToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsExpectedOperationCancellation(cancelToken))
        {
            Logger.LogTrace("[{applicationId}] Revert canceled for {handler} during {reason}", applicationId,
                GetLogIdentifier(), reason);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to revert handler {handler} during {reason}", GetLogIdentifier(), reason);
        }

        return null;
    }

    private void EnableSync()
    {
        if (!IsVisible || !_pair.HasReceivedState)
        {
            return;
        }

        _playerReconciler.Wake(_allPlayerFieldTypes);
    }
}
