using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;

namespace LightlessSync.PlayerData.Pairs;

public sealed class PairManager : DisposableMediatorSubscriberBase, IPairOutboundRecipientSource
{
    private sealed record PairRegistryState(
        Dictionary<string, Pair> PairsByUid,
        Dictionary<string, GroupFullInfoDto> GroupsByGid);

    private sealed record BootstrapPreparation(
        Dictionary<string, GroupFullInfoDto> GroupsByGid,
        Dictionary<string, UserFullPairDto> UserPairsByUid,
        Dictionary<string, OnlineUserIdentDto> OnlineByUid,
        Dictionary<string, Pair> PreparedPairsByUid);

    private sealed record BootstrapCommitResult(
        List<(Pair Pair, bool WasPaused)> PairsToFlush,
        List<Pair> PairsToFinalizeOffline,
        List<(Pair Pair, OnlineUserIdentDto OnlinePair)> OnlinePairs,
        List<string> MissingOnlinePairUids);

    private sealed record PendingPresenceState(OnlineUserIdentDto? OnlineDto, bool SendNotification);

    private sealed record RetiredPair(Pair Pair, DateTime ExpiresAt);

    private sealed class RuntimeActivationRequest(Pair pair)
    {
        public Pair Pair { get; } = pair;
        public bool IsRunning { get; set; }
        public bool Repeat { get; set; }
    }

    private readonly PairFactory _pairFactory;
    private readonly PendingInboundUpdateBuffer _pendingInboundUpdates;
    private readonly LightlessConfigService _configService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly ActorObjectService _actorObjectService;
    private readonly CharacterSyncAlgebra _characterSyncAlgebra;
    private readonly PairRuntimeDisposalService _runtimeDisposalService;
    private readonly IContextMenu _contextMenu;
    private readonly BlacklistService? _blacklist;
    private readonly Lock _registryStateLock = new();
    private readonly Lock _onlinePairIndexLock = new();
    private readonly Lock _pendingOnlineLock = new();
    private readonly Lock _lastAddedUserLock = new();
    private readonly Lock _snapshotRefreshTaskLock = new();
    private readonly Lock _activeRuntimeLock = new();
    private readonly Lock _runtimeActivationLock = new();
    private readonly RuntimeScopeWorkTracker _runtimeActivationWork = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly Queue<RuntimeActivationRequest> _pendingFrameworkRuntimeActivations = new();
    private readonly Dictionary<Pair, RuntimeActivationRequest> _runtimeActivationRequests =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, PendingPresenceState> _pendingPresenceByUid = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RetiredPair> _retiredPairsByUid = new(StringComparer.Ordinal);
    private readonly HashSet<Pair> _activeRuntimes = new(ReferenceEqualityComparer.Instance);
    private Pair[] _activeRuntimeSnapshot = [];
    private readonly PairTriangleRefreshQueue _triangleRefreshQueue;
    private Dictionary<string, Pair> _onlinePairsByIdent = new(StringComparer.OrdinalIgnoreCase);
    private bool _bufferOnlineDuringBootstrap;
    private PairRegistryState _registryState = CreateEmptyRegistryState();
    private Pair? _lastAddedUser;
    private long _lastAddedUserSequence;
    private long _snapshotRefreshVersion;
    private Task? _snapshotRefreshTask;
    private int _snapshotRefreshScheduled;
    private int _pendingGroupCollectionChanged;

    private DateTime _nextRuntimeCleanupAt = DateTime.UtcNow;
    private static readonly TimeSpan RuntimeCleanupInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RuntimeIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DisconnectedPairRetentionPeriod = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SnapshotRefreshInterval = TimeSpan.FromMilliseconds(33);
    private const int BootstrapPreparationParallelism = 4;
    private const int DisconnectOfflineParallelism = 4;
    private const int RuntimeActivationsPerFrameworkUpdate = 2;
    private static readonly int ReconciliationParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8);

    internal PairManager(
        ILogger<PairManager> logger,
        PairFactory pairFactory,
        LightlessConfigService configService,
        ServerConfigurationManager serverConfigurationManager,
        ActorObjectService actorObjectService,
        IContextMenu contextMenu, LightlessMediator mediator, CharacterSyncAlgebra characterSyncAlgebra,
        PairRuntimeDisposalService runtimeDisposalService, BlacklistService? blacklist = null) : base(logger, mediator)
    {
        _pairFactory = pairFactory;
        _pendingInboundUpdates = new PendingInboundUpdateBuffer(logger, characterSyncAlgebra);
        _configService = configService;
        _serverConfigurationManager = serverConfigurationManager;
        _actorObjectService = actorObjectService;
        _characterSyncAlgebra = characterSyncAlgebra;
        _runtimeDisposalService = runtimeDisposalService;
        _contextMenu = contextMenu;
        _blacklist = blacklist;
        _lifetimeToken = _lifetimeCts.Token;
        _triangleRefreshQueue = new(RefreshPairTriangles);

        SubscribeMediatorMessages();

        _contextMenu.OnMenuOpened += DalamudContextMenuOnMenuOpened;
    }

    private void SubscribeMediatorMessages()
    {
        Mediator.Subscribe<DisconnectedMessage>(this, _ => MarkAllPairsOffline());
        Mediator.Subscribe<CutsceneEndMessage>(this, _ => QueuePairReconciliation(true));
        Mediator.Subscribe<GlobalModFilterChangedMessage>(this, _ => QueuePairReconciliation(false));
        Mediator.Subscribe<ActorAddressTrackedMessage>(this, HandleActorAddressTracked);
        Mediator.Subscribe<ActorAddressUntrackedMessage>(this, HandleActorAddressUntracked);
        Mediator.Subscribe<ActorAddressReplacedMessage>(this, HandleActorAddressReplaced);
        Mediator.Subscribe<OwnedObjectSlotChangedMessage>(this, HandleOwnedObjectSlotChanged);
        Mediator.Subscribe<DrawObjectLinkedMessage>(this, HandleDrawObjectLinked);
        Mediator.Subscribe<PenumbraRedrawMessage>(this, HandlePenumbraRedraw);
        // A draw unlink also happens during an ordinary redraw, so it must not remove
        // the handler or its applied state. Actor address events report actual visibility loss.
        Mediator.Subscribe<FrameworkUpdateMessage>(this, _ =>
        {
            ProcessQueuedRuntimeActivations();
            _triangleRefreshQueue.Drain();
            if (!_actorObjectService.HooksActive)
            {
                RouteActivePairHandlers(static handler => handler.RouteFrameworkUpdate());
            }
        });
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => HandleDelayedFrameworkUpdate());
        SubscribeRuntimeMessages();
    }

    private void SubscribeRuntimeMessages()
    {
        Mediator.Subscribe<ActorTrackingResetMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteActorTrackingReset()));
        Mediator.Subscribe<ZoneSwitchEndMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteZoneSwitchEnd()));
        Mediator.Subscribe<PairApplyCooldownEndedMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RoutePairApplyCooldownEnded()));
        Mediator.Subscribe<ClassJobChangedMessage>(this,
            msg => RouteActivePairHandlers(handler => handler.RouteClassJobChanged(msg)));
        Mediator.Subscribe<CombatStartMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteConfiguredRuntimePauseStart()));
        Mediator.Subscribe<PerformanceStartMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteConfiguredRuntimePauseStart()));
        Mediator.Subscribe<InstanceOrDutyStartMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteConfiguredRuntimePauseStart()));
        Mediator.Subscribe<CombatEndMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteConfiguredRuntimePauseEnd()));
        Mediator.Subscribe<PerformanceEndMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteConfiguredRuntimePauseEnd()));
        Mediator.Subscribe<InstanceOrDutyEndMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteConfiguredRuntimePauseEnd()));
        Mediator.Subscribe<CutsceneStartMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteTemporaryApplyGateClosed()));
        Mediator.Subscribe<CutsceneEndMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteTemporaryApplyGateOpened()));
        Mediator.Subscribe<GposeStartMessage>(this,
            _ =>
            {
                _runtimeDisposalService.BeginGpose();
                RouteActivePairHandlers(static handler => handler.RouteTemporaryApplyGateClosed());
            });
        Mediator.Subscribe<GposeTrackingReconciledMessage>(this,
            _ =>
            {
                _runtimeDisposalService.EndGpose();
                RouteActivePairHandlers(static handler => handler.RouteTemporaryApplyGateOpened());
            });
        Mediator.Subscribe<CharacterIntegrationReadyMessage>(this, message => RoutePluginReady(message.Type));
        Mediator.Subscribe<PenumbraInitializedMessage>(this,
            message => RouteActivePairHandlers(handler => handler.RoutePenumbraInitialized(message.Session)));
        Mediator.Subscribe<PenumbraDisposedMessage>(this,
            message => RouteActivePairHandlers(handler => handler.RoutePenumbraDisposed(message.Session)));
        Mediator.Subscribe<PenumbraCollectionsChangedMessage>(this,
            message => RouteActivePairHandlers(handler => handler.RoutePenumbraCollectionsChanged(message.Session)));
        Mediator.Subscribe<CriticalPluginsReadyMessage>(this,
            _ => RouteActivePairHandlers(static handler => handler.RouteCriticalPluginsReady()));
    }

    private void HandleDelayedFrameworkUpdate()
    {
        CleanupIdlePairRuntime();
        _triangleRefreshQueue.Enqueue(SnapshotActiveRuntimes());
        RouteActivePairHandlers(static handler => handler.RouteDelayedFrameworkUpdate());
    }

    internal PairCollectionView GetCollectionView()
    {
        lock (_registryStateLock)
        {
            return CreateCollectionView(_registryState);
        }
    }

    internal ICollection<string> GetJoinedGroupIds()
        => Volatile.Read(ref _registryState).GroupsByGid.Keys;

    internal (Dictionary<string, Pair> PairsByUid,
        Dictionary<string, GroupUserPreferredPermissions> GroupPermissionsByGid) GetPermissionSnapshot()
    {
        lock (_registryStateLock)
        {
            var pairs = new Dictionary<string, Pair>(_registryState.PairsByUid, StringComparer.Ordinal);
            var groups = new Dictionary<string, GroupUserPreferredPermissions>(_registryState.GroupsByGid.Count,
                StringComparer.Ordinal);
            foreach (var (gid, group) in _registryState.GroupsByGid)
            {
                groups.Add(gid, group.GroupUserPermissions);
            }

            return (pairs, groups);
        }
    }

    internal GroupData[] GetManagedGroups(string uid)
    {
        lock (_registryStateLock)
        {
            return [.. GetManagedGroups(_registryState.GroupsByGid.Values, uid)];
        }
    }

    internal static IEnumerable<GroupData> GetManagedGroups(IEnumerable<GroupFullInfoDto> groups, string uid)
    {
        foreach (var group in groups)
            if (CanManageGroup(group, uid))
                yield return group.Group;
    }

    internal static bool CanManageGroup(GroupFullInfoDto group, string uid)
        => string.Equals(group.OwnerUID, uid, StringComparison.Ordinal) || group.GroupUserInfo.IsModerator();

    internal bool CanManageGroup(string gid, string uid)
        => TryGetGroup(gid, out var group) && CanManageGroup(group, uid);

    internal Pair[] GetDirectPairs()
    {
        lock (_registryStateLock)
        {
            return _registryState.PairsByUid.Values
                .Where(static pair => pair.IndividualPairStatus != IndividualPairStatus.None)
                .ToArray();
        }
    }

    internal bool TryGetOnlinePairByIdent(string ident, out Pair pair)
    {
        return Volatile.Read(ref _onlinePairsByIdent).TryGetValue(ident, out pair!);
    }

    internal void ClearPendingSyncWork()
    {
        ClearQueuedRuntimeActivations();
        _pendingInboundUpdates.Clear();
    }

    /// <summary>Stops creating pair runtimes and waits for activations already in progress.</summary>
    internal Task CloseRuntimeActivationAdmissionAsync()
    {
        var shutdown = _runtimeActivationWork.ShutdownAsync();
        ClearQueuedRuntimeActivations();
        return shutdown;
    }

    internal void CancelQueuedRuntimeActivation(Pair pair)
    {
        lock (_runtimeActivationLock)
            _runtimeActivationRequests.Remove(pair);
    }

    internal void QueueCurrentDesiredStateForVisibleRuntimes()
    {
        foreach (var pair in SnapshotPairs())
        {
            if (pair.HasReceivedState && ShouldActivatePairRuntime(pair))
            {
                QueuePairRuntimeActivation(pair);
            }
        }
    }

    internal Pair? GetPairByUID(string uid)
    {
        var snapshot = Volatile.Read(ref _registryState);
        return snapshot.PairsByUid.TryGetValue(uid, out var existingPair) ? existingPair : null;
    }

    internal Pair? GetPairByHashedCID(string hashedCID)
    {
        var snapshot = Volatile.Read(ref _registryState);
        return snapshot.PairsByUid.Values.FirstOrDefault(p => p.MatchesKnownIdent(hashedCID));
    }

    internal GameObjectHandler? GetActiveGameObjectHandler(string? uidOrIdent)
    {
        if (string.IsNullOrWhiteSpace(uidOrIdent))
            return null;

        var snapshot = Volatile.Read(ref _registryState);

        if (snapshot.PairsByUid.TryGetValue(uidOrIdent, out var pairByUid) &&
            TryGetActiveHandlerValue(pairByUid, static handler => handler.CurrentGameObjectHandler, out var activeByUid))
        {
            return activeByUid;
        }

        if (TryGetOnlinePairByIdent(uidOrIdent, out var pairByIdent) &&
            TryGetActiveHandlerValue(pairByIdent, static handler => handler.CurrentGameObjectHandler, out var activeByIdent))
        {
            return activeByIdent;
        }

        return null;
    }

    internal IEnumerable<Pair> EnumeratePairs()
    {
        return Volatile.Read(ref _registryState).PairsByUid.Values;
    }

    internal Pair[] SnapshotPairsForRuntimeCleanup()
    {
        lock (_registryStateLock)
        {
            return
            [
                .. _registryState.PairsByUid.Values,
                .. _retiredPairsByUid.Values.Select(static retired => retired.Pair)
            ];
        }
    }

    internal async Task ClearAllPairRuntimeDataAsync(string reason, PluginShutdownMode shutdownMode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        ClearPendingSyncWork();
        ClearOnlinePairIndex();
        ClearActiveRuntimes();

        var pairs = SnapshotPairsForRuntimeCleanup()
            .DistinctBy(static pair => pair.UserData.UID)
            .ToArray();
        if (pairs.Length == 0)
        {
            return;
        }

        var restoreExternalState = shutdownMode == PluginShutdownMode.RestoreExternalState;
        var cleanupCancellationToken = restoreExternalState ? cancellationToken : new CancellationToken(true);
        var cleanupStarts = pairs
            .Select(pair => (Func<Task>)(() => ClearPairRuntimeDataAsync(pair, reason, cleanupCancellationToken)))
            .ToArray();
        await StartAllRuntimeCleanupsAsync(cleanupStarts).ConfigureAwait(false);
    }

    internal static async Task StartAllRuntimeCleanupsAsync(IReadOnlyList<Func<Task>> cleanupStarts)
    {
        var cleanups = new Task[cleanupStarts.Count];
        for (var index = 0; index < cleanupStarts.Count; index++)
        {
            try
            {
                cleanups[index] = cleanupStarts[index]();
            }
            catch (Exception exception)
            {
                cleanups[index] = Task.FromException(exception);
            }
        }

        await Task.WhenAll(cleanups).ConfigureAwait(false);
    }

    private async Task ClearPairRuntimeDataAsync(Pair pair, string reason, CancellationToken cancellationToken)
    {
        try
        {
            await pair.ClearRuntimeEffectsAsync(reason, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Failed cleaning up pair runtime for {uid} during {reason}", pair.UserData.UID,
                reason);
        }
    }

    private bool TryGetPair(UserData user, out Pair pair)
    {
        return Volatile.Read(ref _registryState).PairsByUid.TryGetValue(user.UID, out pair!);
    }

    private bool TryGetPairByUid(string uid, out Pair pair)
    {
        return Volatile.Read(ref _registryState).PairsByUid.TryGetValue(uid, out pair!);
    }

    private Pair[] SnapshotPairs()
    {
        return [.. Volatile.Read(ref _registryState).PairsByUid.Values];
    }

    private Pair[] SnapshotActiveRuntimes()
    {
        return Volatile.Read(ref _activeRuntimeSnapshot);
    }

    private bool TrackActiveRuntime(Pair pair)
    {
        lock (_activeRuntimeLock)
        {
            if (_activeRuntimes.Add(pair))
            {
                Volatile.Write(ref _activeRuntimeSnapshot, [.. _activeRuntimes]);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// A handler can finish initialization just as the pair becomes invisible. If the same
    /// handler is activated later, its saved desired state must still be sent to it.
    /// </summary>
    internal static bool ShouldReplayStoredDesiredStateAfterActivation(bool handlerCreated,
        bool runtimeNewlyAdmitted)
    {
        return handlerCreated || runtimeNewlyAdmitted;
    }

    private void UntrackActiveRuntime(Pair pair)
    {
        lock (_activeRuntimeLock)
        {
            if (_activeRuntimes.Remove(pair))
            {
                Volatile.Write(ref _activeRuntimeSnapshot, [.. _activeRuntimes]);
            }
        }
    }

    private void ClearActiveRuntimes()
    {
        lock (_activeRuntimeLock)
        {
            _activeRuntimes.Clear();
            Volatile.Write(ref _activeRuntimeSnapshot, []);
        }
    }

    private bool TryGetGroup(string gid, out GroupFullInfoDto group)
    {
        return Volatile.Read(ref _registryState).GroupsByGid.TryGetValue(gid, out group!);
    }

    internal Task WaitForPendingRuntimeCleanupAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _runtimeDisposalService.WaitForIdleAsync().WaitAsync(cancellationToken);
    }

    public void AddGroup(GroupFullInfoDto dto)
    {
        var storedGroup = CloneGroupInfoSnapshot(dto);
        lock (_registryStateLock)
        {
            UpsertGroupInRegistryStateUnsafe(storedGroup);
        }

        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    public void AddGroupPair(GroupPairFullInfoDto dto)
    {
        if (IsBlacklisted(dto.User.UID))
        {
            RemovePairCompletely(dto.User.UID);
            return;
        }

        Pair pair;
        bool added;
        var wasEffectivelyPaused = false;
        lock (_registryStateLock)
        {
            added = !TryGetPair(dto.User, out pair!);
            if (added)
            {
                pair = RestoreOrCreatePairUnsafe(new UserFullPairDto(dto.User, IndividualPairStatus.None,
                    [dto.Group.GID], dto.SelfToOtherPermissions, dto.OtherToSelfPermissions));
                AddPairToRegistryStateUnsafe(pair);
            }
            else
            {
                wasEffectivelyPaused = pair.IsEffectivelyPaused;
                if (!pair.AddPersistentGroup(dto.Group.GID, dto.SelfToOtherPermissions, dto.OtherToSelfPermissions))
                {
                    return;
                }

                pair.UpdateUserData(dto.User);
            }
        }

        if (added)
        {
            FlushPendingInboundUpdates(pair);
            ApplyPendingPresenceState(pair);
        }

        ReconcilePairPermissions(pair, wasEffectivelyPaused);

        if (!added)
        {
            RequestOutboundFullResend(pair, "pair group membership changed");
        }

        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    public void ApplyBootstrapSnapshot(
        IReadOnlyList<GroupFullInfoDto> groups, IReadOnlyList<UserFullPairDto> userPairs,
        IReadOnlyList<OnlineUserIdentDto> onlinePairs)
    {
        var preparation = PrepareBootstrapSnapshot(groups, userPairs, onlinePairs);
        var commitResult = CommitBootstrapSnapshot(preparation);
        FinalizeBootstrapSnapshot(commitResult);
    }

    private BootstrapPreparation PrepareBootstrapSnapshot(
        IReadOnlyList<GroupFullInfoDto> groups, IReadOnlyList<UserFullPairDto> userPairs,
        IReadOnlyList<OnlineUserIdentDto> onlinePairs)
    {
        var groupsByGid = new Dictionary<string, GroupFullInfoDto>(groups.Count, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var clonedGroup = CloneGroupInfoSnapshot(group);
            groupsByGid[clonedGroup.Group.GID] = clonedGroup;
        }

        var userPairsByUid = new Dictionary<string, UserFullPairDto>(StringComparer.Ordinal);
        foreach (var userPair in userPairs)
        {
            if (IsBlacklisted(userPair.User.UID))
            {
                continue;
            }

            userPairsByUid[userPair.User.UID] = userPair;
        }

        var onlineByUid = new Dictionary<string, OnlineUserIdentDto>(StringComparer.Ordinal);
        foreach (var onlinePair in onlinePairs)
        {
            onlineByUid[onlinePair.User.UID] = onlinePair;
        }

        var existingPairsByUid = Volatile.Read(ref _registryState).PairsByUid;
        var missingUserPairs = userPairsByUid.Values.Where(userPair => !existingPairsByUid.ContainsKey(userPair.User.UID))
            .ToArray();

        if (missingUserPairs.Length == 0)
        {
            return new(groupsByGid, userPairsByUid, onlineByUid, new Dictionary<string, Pair>(StringComparer.Ordinal));
        }

        var preparedPairsByUid = new ConcurrentDictionary<string, Pair>(StringComparer.Ordinal);
        Parallel.ForEach(
            missingUserPairs,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(BootstrapPreparationParallelism, missingUserPairs.Length)
            }, userPair => preparedPairsByUid[userPair.User.UID] = _pairFactory.Create(userPair));

        return new BootstrapPreparation(groupsByGid, userPairsByUid, onlineByUid,
            new Dictionary<string, Pair>(preparedPairsByUid, StringComparer.Ordinal));
    }

    private BootstrapCommitResult CommitBootstrapSnapshot(BootstrapPreparation preparation)
    {
        var pairsToFlush = new List<(Pair Pair, bool WasPaused)>(preparation.UserPairsByUid.Count);
        var pairsToFinalizeOffline = new List<Pair>();
        var onlinePairs = new List<(Pair Pair, OnlineUserIdentDto OnlinePair)>(preparation.OnlineByUid.Count);
        var missingOnlinePairUids = new List<string>();
        var offlineUids = new HashSet<string>(StringComparer.Ordinal);

        lock (_registryStateLock)
        {
            var snapshot = Volatile.Read(ref _registryState);
            var nextPairsByUid = new Dictionary<string, Pair>(snapshot.PairsByUid, StringComparer.Ordinal);
            var nextGroupsByGid = new Dictionary<string, GroupFullInfoDto>(preparation.GroupsByGid, StringComparer.Ordinal);
            var allowedUserIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var userPair in preparation.UserPairsByUid.Values)
            {
                if (IsBlacklisted(userPair.User.UID))
                {
                    continue;
                }

                allowedUserIds.Add(userPair.User.UID);
                if (nextPairsByUid.TryGetValue(userPair.User.UID, out var existingPair))
                {
                    var wasPaused = existingPair.IsEffectivelyPaused;
                    existingPair.UpdatePersistentPair(userPair);
                    pairsToFlush.Add((existingPair, wasPaused));
                    continue;
                }

                preparation.PreparedPairsByUid.TryGetValue(userPair.User.UID, out var preparedPair);
                var createdPair = RestoreOrCreatePairUnsafe(userPair, preparedPair);

                nextPairsByUid[userPair.User.UID] = createdPair;
                pairsToFlush.Add((createdPair, false));
            }

            var removedUserIds = nextPairsByUid.Keys.Where(uid => !allowedUserIds.Contains(uid)).ToArray();

            foreach (var removedUid in removedUserIds)
            {
                Pair pair = nextPairsByUid[removedUid];
                if (pair.HasTemporaryConnection)
                {
                    var wasPaused = pair.IsEffectivelyPaused;
                    pair.ClearPersistentConnection();
                    pairsToFlush.Add((pair, wasPaused));
                    continue;
                }

                if (!nextPairsByUid.Remove(removedUid))
                {
                    continue;
                }

                RemoveOnlinePair(pair, pair.Ident);
                RetainDisconnectedPairUnsafe(pair);
                AddOfflinePair(pair);
                ClearLastAddedUserUnsafe(removedUid);

                foreach (var group in nextGroupsByGid.Values)
                {
                    group.GroupPairUserInfos.Remove(removedUid);
                }
            }

            foreach (var pair in nextPairsByUid.Values)
            {
                if (!pair.IsOnline || pair.IsTemporaryOnly || preparation.OnlineByUid.ContainsKey(pair.UserData.UID))
                {
                    continue;
                }

                RemoveOnlinePair(pair, pair.Ident);
                AddOfflinePair(pair);
            }

            ReplaceRegistryStateUnsafe(CreatePreparedRegistryStateUnsafe(nextPairsByUid, nextGroupsByGid.Values));

            foreach (var onlinePair in preparation.OnlineByUid.Values)
            {
                if (nextPairsByUid.TryGetValue(onlinePair.User.UID, out var pair))
                {
                    onlinePairs.Add((pair, onlinePair));
                    continue;
                }

                missingOnlinePairUids.Add(onlinePair.User.UID);
            }
        }

        return new BootstrapCommitResult(pairsToFlush, pairsToFinalizeOffline, onlinePairs, missingOnlinePairUids);

        void AddOfflinePair(Pair pair)
        {
            if (offlineUids.Add(pair.UserData.UID))
            {
                pairsToFinalizeOffline.Add(pair);
            }
        }
    }

    private void FinalizeBootstrapSnapshot(BootstrapCommitResult commitResult)
    {
        foreach (var pair in commitResult.PairsToFinalizeOffline)
        {
            pair.MarkOffline();
        }

        var registrations = new List<(Pair Pair, string PreviousIdent, string CurrentIdent)>(commitResult.OnlinePairs.Count);
        var onlineRegisteredPairs = new List<Pair>(commitResult.OnlinePairs.Count);
        foreach (var (pair, onlinePair) in commitResult.OnlinePairs)
        {
            if (HasPendingPresenceState(pair.UserData.UID))
            {
                Logger.LogDebug(
                    "Skipping bootstrap online state for pair {uid} because a live presence override is buffered",
                    pair.UserData.UID);
                continue;
            }

            Mediator.Publish(new ClearProfileUserDataMessage(onlinePair.User));
            registrations.Add((pair, pair.SetOnlineState(onlinePair), onlinePair.Ident));
            onlineRegisteredPairs.Add(pair);
        }

        if (registrations.Count > 0)
        {
            RegisterOnlinePairs(registrations);
        }

        foreach (var (pair, wasPaused) in commitResult.PairsToFlush)
        {
            ApplyPendingPresenceState(pair);
            if (pair.IsPaired && pair.IsEffectivelyPaused)
            {
                _ = pair.EnterConfirmedPause();
            }
            else
            {
                ReconcilePairPermissions(pair, wasPaused);
            }
            FlushPendingInboundUpdates(pair);
        }

        foreach (var pair in onlineRegisteredPairs)
        {
            if (ShouldActivatePairRuntime(pair))
            {
                QueuePairRuntimeActivation(pair);
            }
        }

        ScheduleCollectionRefreshNotifications(groupChanged: true);

        foreach (var uid in commitResult.MissingOnlinePairUids)
        {
            Logger.LogWarning("Skipping bootstrap online state for unknown pair {uid}", uid);
        }

        foreach (var pair in onlineRegisteredPairs)
        {
            Mediator.Publish(new PairOnlineMessage(pair.UniqueIdent));
        }
    }

    public void AddUserPair(UserPairDto dto, bool addToLastAddedUser = true, long inboundSequence = 0)
    {
        if (IsBlacklisted(dto.User.UID))
        {
            Logger.LogWarning(
                "Dropping server-pushed AddUserPair for blacklisted UID {uid}; pair will be missing from the registry and subsequent updates for this user will fail until they are unblacklisted",
                dto.User.UID);
            RemovePairCompletely(dto.User.UID);
            return;
        }

        Pair pair;
        bool shouldFlushPending;
        var wasEffectivelyPaused = false;
        lock (_registryStateLock)
        {
            shouldFlushPending = !TryGetPair(dto.User, out pair!);
            if (shouldFlushPending)
            {
                pair = RestoreOrCreatePairUnsafe(new UserFullPairDto(dto.User, dto.IndividualPairStatus, [],
                    dto.OwnPermissions, dto.OtherPermissions));
                AddPairToRegistryStateUnsafe(pair);
            }
            else
            {
                wasEffectivelyPaused = pair.IsEffectivelyPaused;
                addToLastAddedUser = false;
                pair.UpdateUserData(dto.User);
            }

            pair.SetPersistentPairState(dto.IndividualPairStatus, dto.OwnPermissions, dto.OtherPermissions);
        }

        if (shouldFlushPending)
        {
            FlushPendingInboundUpdates(pair);
            ApplyPendingPresenceState(pair);
        }

        if (addToLastAddedUser)
        {
            UpdateLastAddedUser(pair, inboundSequence);
        }

        ReconcilePairPermissions(pair, wasEffectivelyPaused);

        if (!shouldFlushPending)
        {
            RequestOutboundFullResend(pair, "direct pair membership changed");
        }

        ScheduleCollectionRefreshNotifications();
    }

    public void UpdateTemporaryPair(TemporarySyncPairDto dto)
    {
        if (IsBlacklisted(dto.User.User.UID))
        {
            RemovePairCompletely(dto.User.User.UID);
            return;
        }

        Pair? pair = null;
        bool added = false;
        bool removed = false;
        bool becameConnected = false;
        bool temporaryStateChanged = false;
        bool effectivePermissionsChanged = false;
        bool userDataChanged = false;
        bool wasPaired = false;
        bool wasEffectivelyPaused = false;
        bool effectivePaused = false;
        lock (_registryStateLock)
        {
            if (!TryGetPair(dto.User.User, out pair))
            {
                if (dto.Sources == TemporarySyncSource.None)
                {
                    return;
                }

                pair = RestoreOrCreatePairUnsafe(new UserFullPairDto(dto.User.User, IndividualPairStatus.None, [],
                    dto.OwnPermissions, dto.OtherPermissions));
                temporaryStateChanged = pair.SetTemporaryState(dto.Sources, dto.OwnPermissions, dto.OtherPermissions);
                effectivePermissionsChanged = true;
                AddPairToRegistryStateUnsafe(pair);
                added = true;
                becameConnected = true;
            }
            else
            {
                wasPaired = pair.IsPaired;
                wasEffectivelyPaused = pair.IsEffectivelyPaused;
                becameConnected = !pair.HasTemporaryConnection && dto.Sources != TemporarySyncSource.None;
                if (!pair.HasPersistentConnection)
                {
                    userDataChanged = pair.UserData != dto.User.User;
                    if (userDataChanged)
                    {
                        pair.UpdateUserData(dto.User.User);
                    }
                }
                UserPermissions previousOwnPermissions = pair.UserPair.OwnPermissions;
                UserPermissions previousOtherPermissions = pair.UserPair.OtherPermissions;
                temporaryStateChanged = pair.SetTemporaryState(dto.Sources, dto.OwnPermissions, dto.OtherPermissions);
                effectivePermissionsChanged = previousOwnPermissions != pair.UserPair.OwnPermissions ||
                                              previousOtherPermissions != pair.UserPair.OtherPermissions;
                if (!pair.HasAnyConnection())
                {
                    RetireDisconnectedPairUnsafe(pair);
                    removed = true;
                }
            }

            if (!removed)
            {
                effectivePaused = pair.IsEffectivelyPaused;
            }
        }

        if (removed)
        {
            ScheduleCollectionRefreshNotifications();
            return;
        }

        var onlineIdentityChanged = !string.IsNullOrWhiteSpace(dto.User.Ident) &&
                                    !string.Equals(pair.Ident, dto.User.Ident, StringComparison.Ordinal);
        if (!added && !temporaryStateChanged && !userDataChanged && pair.IsOnline && !onlineIdentityChanged)
        {
            return;
        }

        if (added)
        {
            FlushPendingInboundUpdates(pair);
            ApplyPendingPresenceState(pair);
        }

        bool becameOnline = dto.Sources != TemporarySyncSource.None && !effectivePaused &&
                            !string.IsNullOrWhiteSpace(dto.User.Ident) && (added || !pair.IsOnline || onlineIdentityChanged);
        if (becameOnline)
        {
            ApplyOnlineState(pair, dto.User, sendNotification: false);
        }

        bool requiresReconciliation = added || effectivePermissionsChanged || wasPaired != pair.IsPaired;
        if (requiresReconciliation)
        {
            ReconcilePairPermissions(pair, wasEffectivelyPaused);
        }

        bool newTemporaryConnection = becameConnected && !wasPaired;
        if (!effectivePaused && (requiresReconciliation || newTemporaryConnection || becameOnline))
        {
            if (newTemporaryConnection)
            {
                RequestOutboundFullResend(pair, "temporary pair permissions changed");
            }
            if (!requiresReconciliation && !wasEffectivelyPaused)
            {
                pair.ApplyLastReceivedData();
            }
        }

        ScheduleCollectionRefreshNotifications();
    }

    internal void ClearTemporaryPairs(TemporarySyncChangeReason reason)
    {
        Pair[] temporaryPairs;
        lock (_registryStateLock)
        {
            temporaryPairs = _registryState.PairsByUid.Values.Where(static pair => pair.HasTemporaryConnection).ToArray();
        }

        foreach (var pair in temporaryPairs)
        {
            UpdateTemporaryPair(new TemporarySyncPairDto(new OnlineUserIdentDto(pair.UserData, string.Empty, null),
                TemporarySyncSource.None, pair.UserPair.OwnPermissions, pair.UserPair.OtherPermissions, reason));
        }
    }

    internal void ReconcileTemporaryPairs(IReadOnlyList<TemporarySyncPairDto> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);

        var snapshotUids = pairs.Select(static pair => pair.User.User.UID).ToHashSet(StringComparer.Ordinal);
        Pair[] missingPairs;
        lock (_registryStateLock)
        {
            missingPairs = _registryState.PairsByUid.Values
                .Where(pair => pair.HasTemporaryConnection && !snapshotUids.Contains(pair.UserData.UID))
                .ToArray();
        }

        foreach (var missingPair in missingPairs)
        {
            UpdateTemporaryPair(new TemporarySyncPairDto(new OnlineUserIdentDto(missingPair.UserData, string.Empty, null),
                TemporarySyncSource.None, missingPair.UserPair.OwnPermissions, missingPair.UserPair.OtherPermissions,
                TemporarySyncChangeReason.Snapshot));
        }

        foreach (var pair in pairs)
        {
            UpdateTemporaryPair(pair);
        }
    }

    public void ClearLastAddedUser()
    {
        ClearLastAddedUserUnsafe();
    }

    internal void CollectVisibleOutboundRecipients(Dictionary<string, PairOutboundRecipientState> destination)
    {
        var onlinePairs = Volatile.Read(ref _onlinePairsByIdent);
        if (_actorObjectService.DrawHooksActive)
        {
            foreach (var (ident, descriptor) in _actorObjectService.VisiblePlayersByHash)
            {
                if (descriptor.Address == nint.Zero ||
                    !_actorObjectService.HasRenderedPlayerAddress(descriptor.Address) ||
                    !onlinePairs.TryGetValue(ident, out var pair) ||
                    !IsOutboundPairEligible(pair))
                {
                    continue;
                }

                destination[pair.UserData.UID] = new PairOutboundRecipientState(
                    pair.UserData, pair.Capabilities?.DeltaUpdates ?? false);
            }

            return;
        }

        // Fall back to the more expensive path if draw hooks aren't active for some reason
        foreach (var pair in onlinePairs.Values.Where(IsVisibleOutboundSyncTarget))
        {
            destination[pair.UserData.UID] = new PairOutboundRecipientState(
                pair.UserData, pair.Capabilities?.DeltaUpdates ?? false);
        }
    }

    void IPairOutboundRecipientSource.CollectVisibleOutboundRecipients(
        Dictionary<string, PairOutboundRecipientState> destination)
    {
        CollectVisibleOutboundRecipients(destination);
    }

    internal bool IsVisibleOutboundSyncTarget(Pair pair)
    {
        return IsOutboundPairEligible(pair) && ShouldActivatePairRuntime(pair);
    }

    private static bool IsOutboundPairEligible(Pair pair)
    {
        return pair is { IsOnline: true, IsPaired: true, IsEffectivelyPaused: false };
    }

    private void RequestOutboundFullResend(Pair pair, string reason)
    {
        Mediator.Publish(new PairOutboundFullResendRequestedMessage(pair.UniqueIdent, reason));
    }

    internal Pair? GetLastAddedUser()
    {
        lock (_lastAddedUserLock)
        {
            return _lastAddedUser;
        }
    }

    public void MarkAllPairsOffline()
    {
        Logger.LogDebug("Marking all pairs offline");
        var pairs = SnapshotPairs();
        var pairsToOffline = pairs.Where(static pair => pair.IsOnline || pair.HasCachedPlayer).ToArray();

        ClearOnlinePairIndex();
        ClearPendingPresenceStates();
        ClearActiveRuntimes();

        foreach (var pair in pairs)
        {
            Mediator.Publish(new ClearProfileUserDataMessage(pair.UserData));
        }

        if (pairsToOffline.Length == 1)
        {
            pairsToOffline[0].MarkOffline();
        }
        else if (pairsToOffline.Length > 1)
        {
            Parallel.ForEach(
                pairsToOffline,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(DisconnectOfflineParallelism, pairsToOffline.Length)
                }, pair => pair.MarkOffline());
        }

        ClearQueuedRuntimeActivations();
        ScheduleCollectionRefreshNotifications();
    }

    public void MarkPairOffline(UserData user)
    {
        if (ShouldBufferOnlineStateDuringBootstrap())
        {
            BufferPendingPresenceState(user.UID, new PendingPresenceState(null, false));
            ScheduleCollectionRefreshNotifications();
            return;
        }

        RemovePendingPresenceState(user.UID);
        if (TryGetPair(user, out var pair))
        {
            Mediator.Publish(new ClearProfileUserDataMessage(pair.UserData));
            MarkPairOfflineInternal(pair);
        }

        ScheduleCollectionRefreshNotifications();
    }

    public void MarkPairOnline(OnlineUserIdentDto dto, bool sendNotification = true)
    {
        if (ShouldBufferOnlineStateDuringBootstrap() || !TryGetPair(dto.User, out var pair))
        {
            BufferPendingPresenceState(dto.User.UID, new PendingPresenceState(dto, sendNotification));
            return;
        }

        ApplyOnlineState(pair, dto, sendNotification);
    }

    internal void ReceiveFullCharacterData(OnlineUserCharaDataDto dto)
    {
        ReceiveInboundUpdate(PairReceivedUpdate.Replace(dto.User, _characterSyncAlgebra.ImportFull(dto.CharaData)));
    }

    internal void ReceiveVisualUpdate(PairInboundDto<PairVisualDeltaDto> dto)
    {
        ReceiveInboundUpdate(PairReceivedUpdate.ApplyPatch(dto.User, _characterSyncAlgebra.ImportVisualPatch(dto.Payload)));
    }

    internal void ReceiveModDelta(OnlineUserModDataDto dto)
    {
        var manipulation = dto.HasManipulationUpdate
            ? new PairVisualDeltaDto([
                new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.Manipulation, dto.ManipulationData)
            ])
            : new PairVisualDeltaDto();
        ReceiveInboundUpdate(PairReceivedUpdate.ApplyPatch(dto.User,
            _characterSyncAlgebra.ImportPatch(manipulation, dto.ModData)));
    }

    private void ReceiveInboundUpdate(PairReceivedUpdate update)
    {
        if (!TryGetPair(update.User, out var pair))
        {
            _pendingInboundUpdates.Buffer(update);
            return;
        }

        if (update.IsFull)
        {
            Mediator.Publish(new EventMessage(new Event(pair.UserData, nameof(PairManager), EventSeverity.Informational,
                "Received Character Data")));
        }

        pair.ApplyReceivedUpdate(update);
        if (update.IsFull)
        {
            QueuePairRuntimeActivation(pair);
        }
    }

    public void ReceiveUploadStatus(UserDto dto)
    {
        if (TryGetPair(dto.User, out var pair) && pair.IsVisible)
        {
            pair.SetIsUploading();
        }
    }

    public void RemoveGroup(GroupData data)
    {
        List<(Pair Pair, bool WasPaused)> retainedPairs = [];
        lock (_registryStateLock)
        {
            RemoveGroupFromRegistryStateUnsafe(data.GID);

            foreach (var pair in SnapshotPairs())
            {
                var wasPaused = pair.IsEffectivelyPaused;
                if (!pair.RemovePersistentGroup(data.GID))
                {
                    continue;
                }

                if (!pair.HasAnyConnection())
                {
                    RetireDisconnectedPairUnsafe(pair);
                }
                else
                {
                    retainedPairs.Add((pair, wasPaused));
                }
            }
        }

        foreach (var (pair, wasPaused) in retainedPairs)
        {
            ReconcilePairPermissions(pair, wasPaused);
        }

        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    public void RemoveGroupPair(GroupPairDto dto)
    {
        Pair? retainedPair = null;
        var wasPaused = false;
        lock (_registryStateLock)
        {
            if (TryGetPair(dto.User, out var pair))
            {
                wasPaused = pair.IsEffectivelyPaused;
                if (pair.RemovePersistentGroup(dto.Group.GID))
                {
                    if (!pair.HasAnyConnection())
                    {
                        RetireDisconnectedPairUnsafe(pair);
                    }
                    else
                    {
                        retainedPair = pair;
                    }
                }
            }
        }

        if (retainedPair is not null)
        {
            ReconcilePairPermissions(retainedPair, wasPaused);
        }

        ScheduleCollectionRefreshNotifications(groupChanged: true);
    }

    public void RemoveUserPair(UserDto dto)
    {
        Pair? retainedPair = null;
        var wasPaused = false;
        lock (_registryStateLock)
        {
            if (TryGetPair(dto.User, out var pair))
            {
                wasPaused = pair.IsEffectivelyPaused;
                pair.SetPersistentIndividualStatus(IndividualPairStatus.None);
                if (!pair.HasAnyConnection())
                {
                    RetireDisconnectedPairUnsafe(pair);
                }
                else
                {
                    retainedPair = pair;
                }
            }
        }

        if (retainedPair is not null)
        {
            ReconcilePairPermissions(retainedPair, wasPaused);
        }

        ScheduleCollectionRefreshNotifications();
    }

    private void ApplyOnlineState(Pair pair, OnlineUserIdentDto dto, bool sendNotification)
    {
        var wasOnline = pair.IsOnline;
        Mediator.Publish(new ClearProfileUserDataMessage(dto.User));
        RegisterOnlinePairs([(pair, pair.SetOnlineState(dto), dto.Ident)]);

        if (!wasOnline
            && sendNotification &&
            _configService.Current.ShowOnlineNotifications &&
            ((_configService.Current.ShowOnlineNotificationsOnlyForIndividualPairs &&
              pair.IsDirectlyPaired &&
              !pair.IsOneSidedPair) ||
             !_configService.Current.ShowOnlineNotificationsOnlyForIndividualPairs) &&
            ((_configService.Current.ShowOnlineNotificationsOnlyForNamedPairs && !string.IsNullOrEmpty(pair.GetNote())) ||
             !_configService.Current.ShowOnlineNotificationsOnlyForNamedPairs))
        {
            var note = _serverConfigurationManager.GetNoteForUid(pair.UserData.UID);
            var message = !string.IsNullOrEmpty(note)
                ? $"{note} ({pair.UserData.AliasOrUID}) is now online"
                : $"{pair.UserData.AliasOrUID} is now online";
            var profileUser = _configService.Current.ShowProfileImageInOnlineNotifications ? pair.UserData : null;
            Mediator.Publish(new NotificationMessage("User online", message, NotificationType.Info, TimeSpan.FromSeconds(5),
                ProfileUser: profileUser));
        }

        if (ShouldActivatePairRuntime(pair))
        {
            QueuePairRuntimeActivation(pair);
        }

        Mediator.Publish(new PairOnlineMessage(pair.UniqueIdent));
        ScheduleCollectionRefreshNotifications();
    }

    public void SetGroupInfo(GroupInfoDto dto)
    {
        UpdateGroup(dto.Group, group =>
        {
            group.Group = dto.Group;
            group.Owner = dto.Owner;
            group.GroupPermissions = dto.GroupPermissions;
        });
    }

    public void SetGroupPairStatusInfo(GroupPairUserInfoDto dto)
    {
        lock (_registryStateLock)
        {
            if (!TryGetGroup(dto.Group.GID, out var group) ||
                !TryGetPairByUid(dto.UID, out var pair) ||
                !pair.UserPair.Groups.Contains(dto.Group.GID, StringComparer.Ordinal))
            {
                return;
            }

            var updatedGroup = CloneGroupInfoSnapshot(group);
            updatedGroup.GroupPairUserInfos[dto.UID] = dto.GroupUserInfo;
            UpsertGroupInRegistryStateUnsafe(updatedGroup);
        }

        ScheduleCollectionRefreshNotifications(true);
    }

    public void SetGroupPermissions(GroupPermissionDto dto)
    {
        UpdateGroup(dto.Group, group => group.GroupPermissions = dto.Permissions);
    }

    public void SetGroupStatusInfo(GroupPairUserInfoDto dto)
    {
        UpdateGroup(dto.Group, group => group.GroupUserInfo = dto.GroupUserInfo);
    }

    public void UpdateGroupPairPermissions(GroupPairUserPermissionDto dto)
    {
        UpdateGroup(dto.Group, group => group.GroupUserPermissions = dto.GroupPairPermissions);
    }

    public void UpdateIndividualPairStatus(UserIndividualPairStatusDto dto)
    {
        Pair? pairToRequestOutboundResend = null;
        var wasEffectivelyPaused = false;
        lock (_registryStateLock)
        {
            if (TryGetPair(dto.User, out var pair))
            {
                wasEffectivelyPaused = pair.IsEffectivelyPaused;
                pair.SetPersistentIndividualStatus(dto.IndividualPairStatus);
                pairToRequestOutboundResend = pair;
            }
        }

        if (pairToRequestOutboundResend is not null)
        {
            ReconcilePairPermissions(pairToRequestOutboundResend, wasEffectivelyPaused);
            RequestOutboundFullResend(pairToRequestOutboundResend, "individual pair status changed");
            ScheduleCollectionRefreshNotifications();
        }
    }

    public void UpdatePairPermissions(UserPermissionsDto dto)
    {
        UpdatePersistentPermissions(dto, false);
    }

    public void UpdatePairDecoration(UserDecorationDto dto)
    {
        if (!TryGetPair(dto.User, out var pair))
        {
            Logger.LogTrace("Skipping decoration update for missing pair {uid}", dto.User.UID);
            return;
        }

        pair.UpdateUserData(dto.User);
        ScheduleCollectionRefreshNotifications();
    }

    public void UpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        UpdatePersistentPermissions(dto, true);
    }

    private void UpdatePersistentPermissions(UserPermissionsDto dto, bool updateOwnPermissions)
    {
        if (!TryGetPair(dto.User, out var pair))
        {
            throw new InvalidOperationException("No such pair for " + dto.User.UID);
        }

        var wasEffectivelyPaused = pair.IsEffectivelyPaused;
        var wasOwnPaused = pair.UserPair.OwnPermissions.IsPaused();
        var previousUpdatedPermissions = updateOwnPermissions
            ? pair.UserPair.OwnPermissions
            : pair.UserPair.OtherPermissions;
        if (previousUpdatedPermissions.IsPaused() != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileUserDataMessage(dto.User));
        }

        if (updateOwnPermissions)
        {
            pair.SetPersistentOwnPermissions(dto.Permissions);
        }
        else
        {
            pair.SetPersistentOtherPermissions(dto.Permissions);
        }

        var updatedPermissions = updateOwnPermissions ? pair.UserPair.OwnPermissions : pair.UserPair.OtherPermissions;
        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}", updatedPermissions.IsPaused(),
            updatedPermissions.IsDisableAnimations(), updatedPermissions.IsDisableSounds(),
            updatedPermissions.IsDisableVFX());

        if (updateOwnPermissions && wasOwnPaused && !pair.UserPair.OwnPermissions.IsPaused())
        {
            Mediator.Publish(new PairManuallyUnpausedMessage(dto.User));
        }

        ReconcilePairPermissions(pair, wasEffectivelyPaused);
        ScheduleCollectionRefreshNotifications();
    }

    private void ReconcilePairPermissions(Pair pair, bool wasEffectivelyPaused)
    {
        if (!pair.IsPaired)
        {
            if (pair.IsEffectivelyPaused)
            {
                pair.InvalidateRemoteBaseline();
            }
            CancelQueuedRuntimeActivation(pair);
            UntrackActiveRuntime(pair);
            _ = ClearPairRuntimeDataAsync(pair, "pair no longer has a sync connection", CancellationToken.None);
            return;
        }

        var effectivePaused = pair.IsEffectivelyPaused;
        var pauseTransition = effectivePaused && !wasEffectivelyPaused
            ? pair.EnterConfirmedPause()
            : pair.SetRuntimePaused(effectivePaused);
        if (effectivePaused)
        {
            return;
        }

        if (wasEffectivelyPaused)
        {
            RequestOutboundFullResend(pair, "pair permissions unpaused");
        }
        else
        {
            pair.ApplyLastReceivedDataAfterRuntimeTransition(pauseTransition);
        }

        if (pair.IsOnline && !pair.HasCachedPlayer)
        {
            QueuePairRuntimeActivation(pair);
        }
    }

    public bool RemovePairCompletely(string userUid)
    {
        bool removed;
        lock (_registryStateLock)
        {
            removed = RemovePairCompletelyUnsafe(userUid);
        }

        if (removed)
        {
            ScheduleCollectionRefreshNotifications(groupChanged: true);
        }

        return removed;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _pendingInboundUpdates.Dispose();
        _runtimeActivationWork.Dispose();
        _lifetimeCts.Cancel();
        Task? snapshotRefreshTask;
        lock (_snapshotRefreshTaskLock)
        {
            snapshotRefreshTask = _snapshotRefreshTask;
        }

        try
        {
            snapshotRefreshTask?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }

        _lifetimeCts.Dispose();
        _contextMenu.OnMenuOpened -= DalamudContextMenuOnMenuOpened;
        DisposePairs();
        lock (_registryStateLock)
        {
            _retiredPairsByUid.Clear();
        }
    }

    private void DalamudContextMenuOnMenuOpened(IMenuOpenedArgs args)
    {
        if (args.MenuType == ContextMenuType.Inventory)
        {
            return;
        }

        if (!_configService.Current.EnableRightClickMenus)
        {
            return;
        }

        foreach (var pair in Volatile.Read(ref _registryState).PairsByUid.Values.Where(static pair => pair.IsVisible))
        {
            pair.AddContextMenu(args);
        }
    }

    private void DisposePairs()
    {
        Logger.LogDebug("Disposing all pairs");
        ClearOnlinePairIndex();
        ClearActiveRuntimes();
        foreach (var pair in SnapshotPairs())
        {
            pair.MarkOffline();
        }
    }

    private void ReconcilePairData(bool forceReplay)
    {
        var activePairs = SnapshotPairs()
            .Where(static pair => pair.HasCachedPlayer && pair.HasReceivedState)
            .ToArray();

        if (activePairs.Length == 0)
        {
            return;
        }

        Action<PairHandler> reconcile = forceReplay
            ? static handler => handler.ApplyLastReceivedData(true)
            : static handler => handler.ApplyLastReceivedData();
        if (activePairs.Length == 1)
        {
            var pair = activePairs[0];
            TryRouteActiveHandler(pair, reconcile);
            return;
        }

        Parallel.ForEach(
            activePairs,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(ReconciliationParallelism, activePairs.Length) },
            pair => TryRouteActiveHandler(pair, reconcile));
    }

    private void QueuePairReconciliation(bool forceReplay)
    {
        _ = Task.Run(() => ReconcilePairDataSafely(forceReplay));
    }

    private void ReconcilePairDataSafely(bool forceReplay)
    {
        try
        {
            ReconcilePairData(forceReplay);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to reconcile pair data after runtime or filter transition");
        }
    }

    private void FlushPendingInboundUpdates(Pair pair)
    {
        if (!_pendingInboundUpdates.TryDrain(pair.UserData.UID, out var update))
        {
            return;
        }

        pair.ApplyReceivedUpdate(update);
        if (update.IsFull && ShouldActivatePairRuntime(pair))
        {
            QueuePairRuntimeActivation(pair);
        }
    }

    private void ApplyPendingPresenceState(Pair pair)
    {
        if (!TryTakePendingPresenceState(pair.UserData.UID, out var pendingState))
        {
            return;
        }

        if (pendingState.OnlineDto is not null)
        {
            Logger.LogDebug("Applying buffered online state for pair {uid}", pair.UserData.UID);
            ApplyOnlineState(pair, pendingState.OnlineDto, pendingState.SendNotification);
            return;
        }

        Logger.LogDebug("Applying buffered offline state for pair {uid}", pair.UserData.UID);
        if (!pair.IsOnline && !pair.HasCachedPlayer)
        {
            return;
        }

        Mediator.Publish(new ClearProfileUserDataMessage(pair.UserData));
        MarkPairOfflineInternal(pair);
    }

    private void BufferPendingPresenceState(string uid, PendingPresenceState pendingState)
    {
        lock (_pendingOnlineLock)
        {
            _pendingPresenceByUid[uid] = pendingState;
        }

        Logger.LogDebug("Buffering {state} state for pair {uid}", pendingState.OnlineDto is null ? "offline" : "online",
            uid);

        if (!ShouldBufferOnlineStateDuringBootstrap() && TryGetPairByUid(uid, out var pair))
        {
            ApplyPendingPresenceState(pair);
        }
    }

    private bool HasPendingPresenceState(string uid)
    {
        lock (_pendingOnlineLock)
        {
            return _pendingPresenceByUid.ContainsKey(uid);
        }
    }

    internal void BeginBootstrapOnlineBuffering()
    {
        lock (_pendingOnlineLock)
        {
            _bufferOnlineDuringBootstrap = true;
        }
    }

    internal void EndBootstrapOnlineBuffering()
    {
        lock (_pendingOnlineLock)
        {
            _bufferOnlineDuringBootstrap = false;
        }
    }

    private void ClearPendingPresenceStates()
    {
        lock (_pendingOnlineLock)
        {
            _pendingPresenceByUid.Clear();
        }
    }

    private void RemovePendingPresenceState(string uid)
    {
        lock (_pendingOnlineLock)
        {
            _pendingPresenceByUid.Remove(uid);
        }
    }

    private bool TryTakePendingPresenceState(string uid, out PendingPresenceState pendingState)
    {
        lock (_pendingOnlineLock)
        {
            if (_pendingPresenceByUid.Remove(uid, out var removedState))
            {
                pendingState = removedState;
                return true;
            }
        }

        pendingState = null!;
        return false;
    }

    private bool ShouldBufferOnlineStateDuringBootstrap()
    {
        lock (_pendingOnlineLock)
        {
            return _bufferOnlineDuringBootstrap;
        }
    }

    private static PairRegistryState CreatePreparedRegistryStateUnsafe(IReadOnlyDictionary<string, Pair> pairsByUid,
        IReadOnlyCollection<GroupFullInfoDto> groups)
    {
        var groupsByGid = new Dictionary<string, GroupFullInfoDto>(groups.Count, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            groupsByGid[group.Group.GID] = group;
        }

        return new PairRegistryState(new Dictionary<string, Pair>(pairsByUid, StringComparer.Ordinal), groupsByGid);
    }

    private static PairCollectionView CreateCollectionView(PairRegistryState state)
    {
        var groupsByGid = new Dictionary<string, GroupFullInfoDto>(state.GroupsByGid.Count, StringComparer.Ordinal);
        var groups = new List<GroupFullInfoDto>(state.GroupsByGid.Count);
        var pairsByGroupId = new Dictionary<string, List<Pair>>(state.GroupsByGid.Count, StringComparer.Ordinal);
        foreach (var (gid, group) in state.GroupsByGid)
        {
            var viewGroup = CloneGroupInfoSnapshot(group);
            groupsByGid[gid] = viewGroup;
            groups.Add(viewGroup);
            pairsByGroupId[gid] = [];
        }

        var pairs = state.PairsByUid.Values.ToList();
        var pairsWithGroups = new Dictionary<Pair, IReadOnlyList<GroupFullInfoDto>>(pairs.Count);
        foreach (var pair in pairs)
        {
            var pairGroups = new List<GroupFullInfoDto>();
            foreach (var gid in pair.UserPair.Groups.Distinct(StringComparer.Ordinal))
            {
                if (groupsByGid.TryGetValue(gid, out var viewGroup))
                {
                    pairGroups.Add(viewGroup);
                    pairsByGroupId[gid].Add(pair);
                }
            }

            pairsWithGroups[pair] = new ReadOnlyCollection<GroupFullInfoDto>(pairGroups);
        }

        var groupPairs = new Dictionary<GroupFullInfoDto, IReadOnlyList<Pair>>(groups.Count);
        foreach (var (gid, group) in groupsByGid)
        {
            var memberPairs = pairsByGroupId[gid];
            var memberUids = memberPairs.Select(static pair => pair.UserData.UID).ToHashSet(StringComparer.Ordinal);
            foreach (var uid in group.GroupPairUserInfos.Keys.Where(uid => !memberUids.Contains(uid)).ToArray())
            {
                group.GroupPairUserInfos.Remove(uid);
            }

            groupPairs[group] = new ReadOnlyCollection<Pair>(memberPairs);
        }

        return new(
            new ReadOnlyDictionary<string, Pair>(state.PairsByUid),
            new ReadOnlyCollection<Pair>(pairs.Where(static pair => pair.IndividualPairStatus != IndividualPairStatus.None)
                .ToList()),
            new ReadOnlyDictionary<GroupFullInfoDto, IReadOnlyList<Pair>>(groupPairs),
            new ReadOnlyDictionary<Pair, IReadOnlyList<GroupFullInfoDto>>(pairsWithGroups),
            new ReadOnlyDictionary<string, GroupFullInfoDto>(groupsByGid), new ReadOnlyCollection<GroupFullInfoDto>(groups));
    }

    private static PairRegistryState CreateEmptyRegistryState()
    {
        return new PairRegistryState(new Dictionary<string, Pair>(StringComparer.Ordinal),
            new Dictionary<string, GroupFullInfoDto>(StringComparer.Ordinal));
    }

    private void ReplaceRegistryStateUnsafe(PairRegistryState state)
    {
        Volatile.Write(ref _registryState, state);
    }

    private void AddPairToRegistryStateUnsafe(Pair pair)
    {
        var snapshot = Volatile.Read(ref _registryState);
        var pairsByUid = new Dictionary<string, Pair>(snapshot.PairsByUid, StringComparer.Ordinal)
        {
            [pair.UserData.UID] = pair,
        };
        ReplaceRegistryStateUnsafe(new PairRegistryState(pairsByUid, snapshot.GroupsByGid));
    }

    private Pair RestoreOrCreatePairUnsafe(UserFullPairDto userPair, Pair? preparedPair = null)
    {
        if (_retiredPairsByUid.TryGetValue(userPair.User.UID, out var retiredPair))
        {
            var shouldReuse = retiredPair.ExpiresAt > DateTime.UtcNow || retiredPair.Pair.HasUnresolvedRuntimeLifetime;
            _retiredPairsByUid.Remove(userPair.User.UID);
            if (shouldReuse)
            {
                Logger.LogDebug("Restoring retained disconnected pair {uid}", userPair.User.UID);
                retiredPair.Pair.UpdatePersistentPair(userPair);
                return retiredPair.Pair;
            }
        }

        return preparedPair ?? _pairFactory.Create(userPair);
    }

    private void RetireDisconnectedPairUnsafe(Pair pair)
    {
        MarkPairOfflineInternal(pair);
        RemovePairFromRegistryStateUnsafe(pair);
        RetainDisconnectedPairUnsafe(pair);
    }

    private void RetainDisconnectedPairUnsafe(Pair pair)
    {
        _retiredPairsByUid[pair.UserData.UID] = new RetiredPair(pair, DateTime.UtcNow.Add(DisconnectedPairRetentionPeriod));
    }

    private void RemovePairFromRegistryStateUnsafe(Pair pair)
    {
        var snapshot = Volatile.Read(ref _registryState);
        var pairsByUid = new Dictionary<string, Pair>(snapshot.PairsByUid, StringComparer.Ordinal);
        pairsByUid.Remove(pair.UserData.UID);
        ReplaceRegistryStateUnsafe(new PairRegistryState(pairsByUid, snapshot.GroupsByGid));
    }

    private void UpdateGroup(GroupData groupData, Action<GroupFullInfoDto> update)
    {
        lock (_registryStateLock)
        {
            if (!TryGetGroup(groupData.GID, out var group))
            {
                return;
            }

            var updatedGroup = CloneGroupInfoSnapshot(group);
            update(updatedGroup);
            UpsertGroupInRegistryStateUnsafe(updatedGroup);
        }

        ScheduleCollectionRefreshNotifications(true);
    }

    private void UpsertGroupInRegistryStateUnsafe(GroupFullInfoDto group)
    {
        var snapshot = Volatile.Read(ref _registryState);
        var groupsByGid =
            new Dictionary<string, GroupFullInfoDto>(snapshot.GroupsByGid, StringComparer.Ordinal)
            {
                [group.Group.GID] = group
            };
        ReplaceRegistryStateUnsafe(new PairRegistryState(snapshot.PairsByUid, groupsByGid));
    }

    private void RemoveGroupFromRegistryStateUnsafe(string groupId)
    {
        var snapshot = Volatile.Read(ref _registryState);
        if (!snapshot.GroupsByGid.ContainsKey(groupId))
        {
            return;
        }

        var groupsByGid = new Dictionary<string, GroupFullInfoDto>(snapshot.GroupsByGid, StringComparer.Ordinal);
        groupsByGid.Remove(groupId);
        ReplaceRegistryStateUnsafe(new PairRegistryState(snapshot.PairsByUid, groupsByGid));
    }

    private void ScheduleCollectionRefreshNotifications(bool groupChanged = false)
    {
        if (groupChanged)
        {
            Interlocked.Exchange(ref _pendingGroupCollectionChanged, 1);
        }

        Interlocked.Increment(ref _snapshotRefreshVersion);
        if (Interlocked.CompareExchange(ref _snapshotRefreshScheduled, 1, 0) != 0)
        {
            return;
        }

        StartSnapshotRefreshWorker();
    }

    private async Task ProcessSnapshotRefreshAsync(CancellationToken token)
    {
        long lastProcessedVersion = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(SnapshotRefreshInterval, token).ConfigureAwait(false);
                lastProcessedVersion = Volatile.Read(ref _snapshotRefreshVersion);
                PublishSnapshotRefresh(Interlocked.Exchange(ref _pendingGroupCollectionChanged, 0) != 0);
                if (lastProcessedVersion == Volatile.Read(ref _snapshotRefreshVersion))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stop pair snappshot refresh
        }
        finally
        {
            Interlocked.Exchange(ref _snapshotRefreshScheduled, 0);
            if (!_lifetimeToken.IsCancellationRequested &&
                lastProcessedVersion != Volatile.Read(ref _snapshotRefreshVersion) &&
                Interlocked.CompareExchange(ref _snapshotRefreshScheduled, 1, 0) == 0)
            {
                StartSnapshotRefreshWorker();
            }
        }
    }

    private void StartSnapshotRefreshWorker()
    {
        lock (_snapshotRefreshTaskLock)
        {
            if (_lifetimeToken.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _snapshotRefreshScheduled, 0);
                return;
            }

            _snapshotRefreshTask = Task.Run(() => ProcessSnapshotRefreshAsync(_lifetimeToken), _lifetimeToken);
        }
    }

    private void PublishSnapshotRefresh(bool groupChanged)
    {
        Mediator.Publish(new PairDataChangedMessage());
        if (groupChanged)
        {
            Mediator.Publish(new GroupCollectionChangedMessage());
        }
    }

    private bool IsBlacklisted(string uid)
    {
        return _blacklist?.IsBlacklisted(uid) ?? false;
    }

    private bool RemovePairCompletelyUnsafe(string uid)
    {
        RemovePendingPresenceState(uid);
        var removedRetiredPair = _retiredPairsByUid.ContainsKey(uid);

        if (!TryGetPairByUid(uid, out var pair))
        {
            return removedRetiredPair;
        }

        MarkPairOfflineInternal(pair);
        RemovePairFromRegistryStateUnsafe(pair);
        RetainDisconnectedPairUnsafe(pair);

        ClearLastAddedUserUnsafe(uid);

        return true;
    }

    private static GroupFullInfoDto CloneGroupInfoSnapshot(GroupFullInfoDto group)
    {
        return group with
        {
            GroupPairUserInfos =
            new Dictionary<string, GroupPairUserInfo>(group.GroupPairUserInfos, StringComparer.Ordinal)
        };
    }

    private void UpdateLastAddedUser(Pair pair, long inboundSequence)
    {
        lock (_lastAddedUserLock)
        {
            if (inboundSequence != 0)
            {
                if (inboundSequence < _lastAddedUserSequence)
                {
                    return;
                }

                _lastAddedUserSequence = inboundSequence;
            }

            _lastAddedUser = pair;
        }
    }

    private void ClearLastAddedUserUnsafe(string? uid = null)
    {
        lock (_lastAddedUserLock)
        {
            if (!string.IsNullOrEmpty(uid) && !string.Equals(_lastAddedUser?.UserData.UID, uid, StringComparison.Ordinal))
            {
                return;
            }

            _lastAddedUser = null;
            if (uid is null || string.IsNullOrEmpty(uid))
            {
                _lastAddedUserSequence = 0;
            }
        }
    }

    private void RegisterOnlinePairs(IReadOnlyList<(Pair Pair, string PreviousIdent, string CurrentIdent)> registrations)
    {
        lock (_onlinePairIndexLock)
        {
            var onlinePairsByIdent = new Dictionary<string, Pair>(_onlinePairsByIdent, StringComparer.OrdinalIgnoreCase);
            foreach (var (pair, previousIdent, currentIdent) in registrations)
            {
                RemoveOnlinePairUnsafe(onlinePairsByIdent, pair, previousIdent);
                if (!string.IsNullOrWhiteSpace(currentIdent))
                {
                    onlinePairsByIdent[currentIdent] = pair;
                }
            }

            Volatile.Write(ref _onlinePairsByIdent, onlinePairsByIdent);
        }
    }

    private void RemoveOnlinePair(Pair pair, string ident)
    {
        lock (_onlinePairIndexLock)
        {
            var onlinePairsByIdent = new Dictionary<string, Pair>(_onlinePairsByIdent, StringComparer.OrdinalIgnoreCase);
            RemoveOnlinePairUnsafe(onlinePairsByIdent, pair, ident);
            Volatile.Write(ref _onlinePairsByIdent, onlinePairsByIdent);
        }
    }

    private static void RemoveOnlinePairUnsafe(Dictionary<string, Pair> index, Pair pair, string ident)
    {
        if (!string.IsNullOrWhiteSpace(ident) &&
            index.TryGetValue(ident, out var indexedPair) &&
            ReferenceEquals(indexedPair, pair))
        {
            index.Remove(ident);
        }
    }

    private void ClearOnlinePairIndex()
    {
        lock (_onlinePairIndexLock)
        {
            Volatile.Write(ref _onlinePairsByIdent, new Dictionary<string, Pair>(StringComparer.OrdinalIgnoreCase));
        }
    }

    private void MarkPairOfflineInternal(Pair pair)
    {
        var ident = pair.Ident;
        UntrackActiveRuntime(pair);
        pair.MarkOffline();
        RemoveOnlinePair(pair, ident);
    }

    private void TryActivatePairRuntimeByHash(string? hashedContentId, nint address)
    {
        if (string.IsNullOrWhiteSpace(hashedContentId))
        {
            return;
        }

        if (_actorObjectService.DrawHooksActive && !CanActivateVisiblePairRuntime(hashedContentId, address))
        {
            return;
        }

        if (TryGetOnlinePairByIdent(hashedContentId, out var pair))
        {
            QueuePairRuntimeActivation(pair);
        }
    }

    private void HandlePenumbraRedraw(PenumbraRedrawMessage message)
    {
        if (message.Address == nint.Zero)
            return;

        if (_actorObjectService.TryGetTrackedDescriptor(message.Address, out var descriptor)
            && descriptor.ObjectIndex == message.ObjTblIdx && !string.IsNullOrWhiteSpace(descriptor.HashedContentId))
        {
            if (TryGetOnlinePairByIdent(descriptor.HashedContentId, out var pair)
                && TryLeaseActiveHandler(pair, out var lease, out var handler))
            {
                using (lease)
                {
                    if (handler.PlayerCharacter == message.Address)
                        handler.InvalidateTriangles();
                }
            }

            return;
        }

        RouteActivePairHandlers(handler =>
        {
            if (handler.PlayerCharacter == message.Address)
                handler.InvalidateTriangles();
        });
    }

    private void HandleDrawObjectLinked(DrawObjectLinkedMessage msg)
    {
        if (!_actorObjectService.DrawHooksActive ||
            msg.GameObject == nint.Zero ||
            !_actorObjectService.TryGetTrackedDescriptor(msg.GameObject, out var descriptor) ||
            string.IsNullOrWhiteSpace(descriptor.HashedContentId) ||
            !TryGetOnlinePairByIdent(descriptor.HashedContentId, out var pair))
        {
            return;
        }

        // Delay activation until other draw-link subscribers have updated ActorObjectService.
        // The handler can then find the rendered actor without being constructed inside the draw callback.
        QueuePairRuntimeActivation(pair);

        TryRouteActiveHandler(pair, handler => handler.RouteDrawObjectLinked(descriptor));
    }

    private void HandleActorAddressTracked(ActorAddressTrackedMessage msg)
    {
        if (msg.Address == nint.Zero || msg.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
        {
            return;
        }

        TryActivatePairRuntimeByHash(msg.HashedContentId, msg.Address);
        TryRouteRoutedPairHandler(msg.HashedContentId, msg.Address, handler => handler.RouteActorAddressTracked(msg));
    }

    private void HandleActorAddressUntracked(ActorAddressUntrackedMessage msg)
    {
        if (_actorObjectService.IsZoneTransitionActive || msg.Address == nint.Zero
            || msg.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
        {
            return;
        }

        TryRouteRoutedPairHandler(msg.HashedContentId, msg.Address, handler => handler.RouteActorAddressUntracked(msg));
    }

    private void HandleActorAddressReplaced(ActorAddressReplacedMessage msg)
    {
        if (msg.OldAddress == nint.Zero ||
            msg.NewAddress == nint.Zero ||
            msg.OldAddress == msg.NewAddress ||
            msg.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
        {
            return;
        }

        TryActivatePairRuntimeByHash(msg.HashedContentId, msg.NewAddress);
        if (!TryRouteRoutedPairHandler(msg.HashedContentId, msg.OldAddress,
                handler => handler.RouteActorAddressReplaced(msg)))
        {
            TryRouteRoutedPairHandler(msg.HashedContentId, msg.NewAddress,
                handler => handler.RouteActorAddressReplaced(msg));
        }
    }

    private bool TryRouteRoutedPairHandler(string? hashedContentId, nint address, Action<PairHandler> route)
    {
        if (!string.IsNullOrWhiteSpace(hashedContentId) &&
            TryGetOnlinePairByIdent(hashedContentId, out var pair) &&
            TryRouteActiveHandler(pair, route))
        {
            return true;
        }

        return address != nint.Zero &&
               _actorObjectService.TryGetTrackedDescriptor(address, out var descriptor) &&
               !string.IsNullOrWhiteSpace(descriptor.HashedContentId) &&
               TryGetOnlinePairByIdent(descriptor.HashedContentId, out var routedPair) &&
               TryRouteActiveHandler(routedPair, route);
    }

    private void HandleOwnedObjectSlotChanged(OwnedObjectSlotChangedMessage msg)
    {
        if (!ActorEntityIdUtils.IsValid(msg.PreviousOwnerEntityId) && !ActorEntityIdUtils.IsValid(msg.CurrentOwnerEntityId))
        {
            return;
        }

        PairHandler? currentHandler = null;
        TryRouteActiveHandlerByOwnedOwner(msg.CurrentOwnerIdent, msg.CurrentOwnerEntityId, handler =>
        {
            currentHandler = handler;
            handler.RouteOwnedObjectSlotChanged(msg);
        });

        TryRouteActiveHandlerByOwnedOwner(msg.PreviousOwnerIdent, msg.PreviousOwnerEntityId, handler =>
        {
            if (currentHandler is not null && ReferenceEquals(currentHandler, handler))
            {
                return;
            }

            handler.RouteOwnedObjectSlotChanged(msg);
        });
    }

    private bool TryRouteActiveHandlerByOwnedOwner(string? ownerIdent, uint ownerEntityId, Action<PairHandler> route)
    {
        if (!string.IsNullOrWhiteSpace(ownerIdent) && TryGetOnlinePairByIdent(ownerIdent, out var pairByIdent))
        {
            return TryRouteActiveHandler(pairByIdent, route);
        }

        if (!ActorEntityIdUtils.IsValid(ownerEntityId)
            || !_actorObjectService.TryGetTrackedPlayerByOwnerEntityId(ownerEntityId, out var descriptor) ||
            string.IsNullOrWhiteSpace(descriptor.HashedContentId) ||
            !TryGetOnlinePairByIdent(descriptor.HashedContentId, out var pair))
        {
            return false;
        }

        return TryRouteActiveHandler(pair, route);
    }

    private void RouteActivePairHandlers(Action<PairHandler> route)
    {
        foreach (var pair in SnapshotActiveRuntimes())
        {
            if (!TryRouteActiveHandler(pair, route))
            {
                UntrackActiveRuntime(pair);
            }
        }
    }

    private void RoutePluginReady(PairChangeType types)
    {
        RouteActivePairHandlers(handler => handler.RoutePluginReady(types));
    }

    private bool RefreshPairTriangles(Pair pair, LoadedModelTriangleMetadata metadata)
    {
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            UntrackActiveRuntime(pair);
            return false;
        }

        using (lease)
            return handler.RefreshTriangles(metadata);
    }

    private bool TryLeaseActiveHandler(Pair pair, out PairRuntimeLease lease, out PairHandler handler)
    {
        if (!pair.TryLeaseCachedPlayer(out lease))
        {
            handler = null!;
            return false;
        }

        if (pair.IsOnline &&
            TryGetOnlinePairByIdent(pair.Ident, out var indexedPair) &&
            ReferenceEquals(indexedPair, pair) &&
            lease.Handler is PairHandler activeHandler)
        {
            handler = activeHandler;
            return true;
        }

        lease.Dispose();
        lease = default;
        handler = null!;
        return false;
    }

    private bool TryRouteActiveHandler(Pair pair, Action<PairHandler> route)
    {
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            return false;
        }

        using (lease)
        {
            route(handler);
            return true;
        }
    }

    private bool TryGetActiveHandlerValue<T>(Pair pair, Func<PairHandler, T> selector, out T value)
    {
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            value = default!;
            return false;
        }

        using (lease)
        {
            value = selector(handler);
            return true;
        }
    }

    private bool CanActivateVisiblePairRuntime(string hashedContentId, nint address)
    {
        return _actorObjectService.TryGetTrackedActorByHash(hashedContentId, out var descriptor) &&
               (address == nint.Zero || descriptor.Address == nint.Zero || descriptor.Address == address);
    }

    private bool ShouldActivatePairRuntime(Pair pair)
    {
        if (!pair.IsPaired)
        {
            return false;
        }

        if (_actorObjectService.DrawHooksActive)
        {
            return _actorObjectService.TryGetTrackedActorByHash(pair.Ident, out var descriptor) &&
                   descriptor.Address != nint.Zero &&
                   _actorObjectService.HasRenderedPlayerAddress(descriptor.Address);
        }

        return _actorObjectService.TryGetTrackedActorByHash(pair.Ident, out _);
    }

    private async Task ActivatePairRuntimeAsync(Pair pair, CancellationToken cancellationToken)
    {
        if (!pair.IsOnline || pair is { HasCachedPlayer: false, HasReceivedState: false } || !ShouldActivatePairRuntime(pair))
        {
            return;
        }

        var activated = await pair.EnsureCachedPlayerAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!pair.HasCachedPlayer ||
            !pair.IsOnline ||
            !ReferenceEquals(GetPairByUID(pair.UserData.UID), pair) ||
            !ShouldActivatePairRuntime(pair))
        {
            return;
        }

        var newlyTracked = TrackActiveRuntime(pair);
        if (ShouldReplayStoredDesiredStateAfterActivation(activated, newlyTracked))
        {
            ScheduleCollectionRefreshNotifications();
            if (!pair.IsEffectivelyPaused)
            {
                pair.ApplyLastReceivedData();
            }
        }

    }

    private void QueuePairRuntimeActivation(Pair pair)
    {
        lock (_runtimeActivationLock)
        {
            if (_runtimeActivationWork.IsClosed || _lifetimeToken.IsCancellationRequested)
                return;

            if (_runtimeActivationRequests.TryGetValue(pair, out var current))
            {
                current.Repeat |= current.IsRunning;
                return;
            }

            var request = new RuntimeActivationRequest(pair);
            _runtimeActivationRequests.Add(pair, request);
            _pendingFrameworkRuntimeActivations.Enqueue(request);
        }
    }

    private void ProcessQueuedRuntimeActivations()
    {
        for (var i = 0; i < RuntimeActivationsPerFrameworkUpdate; i++)
        {
            RuntimeActivationRequest request;
            lock (_runtimeActivationLock)
            {
                if (!_pendingFrameworkRuntimeActivations.TryDequeue(out request!))
                    return;

                if (!_runtimeActivationRequests.TryGetValue(request.Pair, out var current) || !ReferenceEquals(current, request))
                    continue;

                request.IsRunning = true;
            }

            var pair = request.Pair;
            var uid = pair.UserData.UID;
            if (!ReferenceEquals(GetPairByUID(uid), pair))
            {
                CompleteRuntimeActivation(request);
                continue;
            }

            ActivateQueuedPairRuntime(request);
        }
    }

    private void ActivateQueuedPairRuntime(RuntimeActivationRequest request)
    {
        var pair = request.Pair;
        if (_runtimeActivationWork.TryRun(async cancellationToken =>
            {
                try
                {
                    await ActivatePairRuntimeAsync(pair, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Failed activating pair runtime for {uid}", pair.UserData.UID);
                }
                finally
                {
                    CompleteRuntimeActivation(request);
                }
            }, out _))
        {
            return;
        }

        CompleteRuntimeActivation(request);
    }

    private void CompleteRuntimeActivation(RuntimeActivationRequest request)
    {
        lock (_runtimeActivationLock)
        {
            if (!_runtimeActivationRequests.TryGetValue(request.Pair, out var current) || !ReferenceEquals(current, request))
                return;

            if (request.Repeat && !_runtimeActivationWork.IsClosed && !_lifetimeToken.IsCancellationRequested)
            {
                request.IsRunning = false;
                request.Repeat = false;
                _pendingFrameworkRuntimeActivations.Enqueue(request);
            }
            else
            {
                _runtimeActivationRequests.Remove(request.Pair);
            }
        }
    }

    internal void ClearQueuedRuntimeActivations()
    {
        lock (_runtimeActivationLock)
        {
            _pendingFrameworkRuntimeActivations.Clear();
            _runtimeActivationRequests.Clear();
        }
    }

    private void CleanupIdlePairRuntime()
    {
        var now = DateTime.UtcNow;
        if (now < _nextRuntimeCleanupAt)
        {
            return;
        }

        _nextRuntimeCleanupAt = now.Add(RuntimeCleanupInterval);
        lock (_registryStateLock)
        {
            foreach (var uid in _retiredPairsByUid
                         .Where(entry => entry.Value.ExpiresAt <= now && !entry.Value.Pair.HasUnresolvedRuntimeLifetime)
                         .Select(static entry => entry.Key)
                         .ToArray())
            {
                _retiredPairsByUid.Remove(uid);
            }
        }

        _ = Task.Run(() =>
        {
            List<DormantRuntimeRetentionCandidate<Pair>> dormant = [];
            foreach (var pair in SnapshotPairs())
            {
                if (TryCaptureDormantRuntime(pair, out var candidate))
                {
                    dormant.Add(candidate);
                    continue;
                }

                ReleaseNeverVisiblePairRuntimeIfInactive(pair, now);
            }

            foreach (var retirement in DormantRuntimeRetentionPolicy.SelectRetirements(dormant, now))
            {
                TryReleaseDormantPairRuntime(retirement);
            }
        });
    }

    private bool TryCaptureDormantRuntime(Pair pair, out DormantRuntimeRetentionCandidate<Pair> candidate)
    {
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            candidate = default;
            return false;
        }

        using (lease)
        {
            if (handler.IsVisible || handler.DormantSince is not { } visibilityLostAt)
            {
                candidate = default;
                return false;
            }

            candidate = new DormantRuntimeRetentionCandidate<Pair>(pair, visibilityLostAt,
                handler.IsApplying || handler.IsDownloading);
            return true;
        }
    }

    private void TryReleaseDormantPairRuntime(DormantRuntimeRetirement<Pair> retirement)
    {
        var (pair, visibilityLostAt, _) = retirement.Candidate;
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            return;
        }

        bool released;
        using (lease)
        {
            if (handler.IsVisible || handler.IsApplying || handler.IsDownloading || handler.DormantSince != visibilityLostAt)
            {
                return;
            }

            Logger.LogTrace("Releasing dormant pair runtime for {uid}: {reason}", pair.UserData.UID, retirement.Reason);
            released = pair.TryReleaseCachedPlayer(lease);
        }

        if (released)
        {
            UntrackActiveRuntime(pair);
            ScheduleCollectionRefreshNotifications();
        }
    }

    private void ReleaseNeverVisiblePairRuntimeIfInactive(Pair pair, DateTime now)
    {
        if (!TryLeaseActiveHandler(pair, out var lease, out var handler))
        {
            return;
        }

        bool released;
        using (lease)
        {
            if (handler.IsVisible ||
                handler.IsApplying ||
                handler.IsDownloading ||
                handler.DormantSince.HasValue ||
                handler.PlayerCharacter != nint.Zero)
            {
                return;
            }

            var lastActivityAt = handler.LastApplyAttemptAt ??
                                 handler.LastSuccessfulApplyAt ?? handler.LastDataReceivedAt ?? lease.ActivatedAt;
            if (now - lastActivityAt < RuntimeIdleTimeout)
            {
                return;
            }

            Logger.LogTrace("Releasing inactive never-visible pair runtime for {uid}", pair.UserData.UID);
            released = pair.TryReleaseCachedPlayer(lease);
        }

        if (released)
        {
            UntrackActiveRuntime(pair);
            ScheduleCollectionRefreshNotifications();
        }
    }
}
