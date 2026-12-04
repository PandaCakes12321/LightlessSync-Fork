using Dalamud.Game.Gui.ContextMenu;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     pair model that owns received state and delegates runtime lifecycle
/// </summary>
public class Pair : IPairRuntimeOwner
{
    private readonly ILogger<Pair> _logger;
    private readonly LightlessMediator _mediator;
    private readonly PairRuntimeController _runtime;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly string _pairUid;
    private readonly Lock _receivedStateLock = new();
    private readonly Lock _originalAssetOverridesLock = new();
    private readonly CharacterSyncAlgebra _characterSyncAlgebra;
    private readonly InboundDesiredStateReducer _inboundDesiredStateReducer;
    private readonly PairRelationshipState _relationships;
    private InboundDesiredState _inboundDesiredState;
    private long _lastDataReceivedTicks;
    private PairOriginalAssetOverrides _originalAssetOverrides = PairOriginalAssetOverrides.Empty;
    private UserFullPairDto _userPair;

    private const int _lightlessPrefixColor = 708;

    internal Pair(
        ILogger<Pair> logger,
        UserFullPairDto userPair,
        PairHandlerFactory cachedPlayerFactory,
        LightlessMediator mediator, PairRuntimeDisposalService runtimeDisposalService,
        ServerConfigurationManager serverConfigurationManager, CharacterSyncAlgebra characterSyncAlgebra)
    {
        _logger = logger;
        _pairUid = userPair.User.UID;
        _userPair = userPair;
        _relationships = new PairRelationshipState(userPair.OwnPermissions, userPair.OtherPermissions);
        _mediator = mediator;
        _characterSyncAlgebra = characterSyncAlgebra;
        _inboundDesiredStateReducer = new InboundDesiredStateReducer(characterSyncAlgebra);
        _inboundDesiredState = InboundDesiredState.Initial();
        _runtime = new PairRuntimeController(this, () => cachedPlayerFactory.Create(this), runtimeDisposalService);
        _serverConfigurationManager = serverConfigurationManager;
    }

    public bool HasCachedPlayer => _runtime.HasCachedPlayer;
    public IndividualPairStatus IndividualPairStatus => UserPair.IndividualPairStatus;
    public bool IsDirectlyPaired => IndividualPairStatus != IndividualPairStatus.None;
    public bool IsOneSidedPair => IndividualPairStatus == IndividualPairStatus.OneSided;

    public bool HasPersistentConnection =>
        UserPair.Groups.Count != 0 || IndividualPairStatus != IndividualPairStatus.None;
    public bool HasTemporaryConnection => _relationships.HasTemporaryConnection;
    public bool IsTemporaryOnly => HasTemporaryConnection && !HasPersistentConnection;
    public TemporarySyncSource TemporarySources => _relationships.TemporarySources;
    public bool IsOnline => _runtime.IsOnline;
    public ClientCapabilitiesDto? Capabilities => _runtime.Capabilities;

    public bool IsPaired =>
        IndividualPairStatus == IndividualPairStatus.Bidirectional || UserPair.Groups.Count != 0 || HasTemporaryConnection;
    public bool IsPaused => UserPair.OwnPermissions.IsPaused();
    internal bool IsEffectivelyPaused => IsEffectivelyPausedWithOwnPaused(UserPair.OwnPermissions.IsPaused());
    public bool IsVisible => _runtime.GetCachedPlayerValue(static handler => handler.IsVisible, false);
    public CharacterData? LastReceivedCharacterData => ExportLastReceivedCharacterData();

    public string? PlayerName =>
        _runtime.GetCachedPlayerValue(static handler => handler.PlayerName ?? string.Empty, string.Empty);
    public nint PlayerCharacter => _runtime.GetCachedPlayerValue(static handler => handler.PlayerCharacter, nint.Zero);

    public long LastAppliedDataBytes => ReadCompletedFileSize(GetLastAppliedDataBytesAsync());

    internal ValueTask<long> GetLastAppliedDataBytesAsync()
        => _runtime.GetCachedPlayerValue(static handler => handler.GetLastAppliedDataBytesAsync(), ValueTask.FromResult(-1L));

    private static long ReadCompletedFileSize(ValueTask<long> measurement)
        => measurement.IsCompletedSuccessfully ? measurement.Result : -1;

    public PairTriangleMetrics? Triangles =>
        _runtime.GetCachedPlayerValue(static handler => handler.Triangles, null);

    public long LastAppliedApproximateVRAMBytes => LastAppliedVram.ApproximateVramBytes;
    public long LastAppliedApproximateEffectiveVRAMBytes => LastAppliedVram.ApproximateEffectiveVramBytes;
    internal PlayerPerformanceMeasurement LastAppliedVram =>
        _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedVram, PlayerPerformanceMeasurement.Unavailable);

    public IReadOnlyDictionary<string, string>? LastAppliedModPaths =>
        _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedModPaths, null);

    public string? LastAppliedManipulationData =>
        _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedManipulationData, null);

    public AnimationValidationSnapshot? LastAnimationValidationSnapshot =>
        _runtime.GetCachedPlayerValue(static handler => handler.LastAnimationValidationSnapshot, null);
    public string Ident => _runtime.Ident;
    public string LastKnownIdent => _runtime.LastKnownIdent;

    public uint PlayerCharacterId =>
        _runtime.GetCachedPlayerValue(static handler => handler.PlayerCharacterId, uint.MaxValue);
    public PairUniqueIdentifier UniqueIdent => new(_pairUid);
    public UserData UserData => _userPair.User;
    public UserFullPairDto UserPair => _userPair;
    internal bool HasReceivedState
    {
        get
        {
            lock (_receivedStateLock)
            {
                return _inboundDesiredState.HasState;
            }
        }
    }

    internal DateTime? LastDataReceivedAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastDataReceivedTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    string IPairRuntimeOwner.RuntimeUid => _pairUid;
    bool IPairRuntimeOwner.IsEffectivelyPaused => IsEffectivelyPaused;

    internal PairOriginalAssetOverrides OriginalAssetOverrides => Volatile.Read(ref _originalAssetOverrides);

    public long OriginalAssetOverrideVersion => OriginalAssetOverrides.Version;

    public bool ShouldUseOriginalTexture(string hash)
    {
        return !string.IsNullOrWhiteSpace(hash) && OriginalAssetOverrides.Textures.Contains(hash);
    }

    public bool ShouldUseOriginalModel(string hash)
    {
        return !string.IsNullOrWhiteSpace(hash) && OriginalAssetOverrides.Models.Contains(hash);
    }

    public void SetUseOriginalTextureOverrides(IEnumerable<string> hashes, bool useOriginal)
    {
        SetOriginalAssetOverrides(hashes, [], useOriginal);
    }

    public void SetUseOriginalModelOverrides(IEnumerable<string> hashes, bool useOriginal)
    {
        SetOriginalAssetOverrides([], hashes, useOriginal);
    }

    internal void SetOriginalAssetOverrides(IEnumerable<string> textures, IEnumerable<string> models, bool useOriginal)
    {
        lock (_originalAssetOverridesLock)
        {
            var updated = _originalAssetOverrides.Update(textures, models, useOriginal);
            if (!ReferenceEquals(updated, _originalAssetOverrides))
                Volatile.Write(ref _originalAssetOverrides, updated);
        }
    }

    public void AddContextMenu(IMenuOpenedArgs args)
    {
        var playerObjectId = _runtime.GetCachedPlayerValue(static handler => handler.PlayerObjectId, 0UL);
        if (playerObjectId == 0
            || (args.Target is not MenuTargetDefault target) ||
            target.TargetObjectId != playerObjectId ||
            IsPaused)
        {
            return;
        }

        UiSharedService.AddContextMenuItem(args, "Open Profile", 'L', _lightlessPrefixColor, () =>
            {
                _mediator.Publish(new ProfileOpenRequestedMessage(this));
                return Task.CompletedTask;
            });

        UiSharedService.AddContextMenuItem(args, "Reapply last data", 'L', _lightlessPrefixColor, () =>
            {
                ApplyLastReceivedData(forced: true);
                return Task.CompletedTask;
            });

        UiSharedService.AddContextMenuItem(args, "Change Permissions", 'L', _lightlessPrefixColor, () =>
        {
            _mediator.Publish(new OpenPermissionWindow(this));
            return Task.CompletedTask;
        });

        UiSharedService.AddContextMenuItem(args, "Cycle Pause State", 'L', _lightlessPrefixColor, () =>
        {
            _mediator.Publish(new CyclePauseMessage(UserData));
            return Task.CompletedTask;
        });
    }

    internal void ApplyReceivedUpdate(PairReceivedUpdate update)
    {
        ClearUploading();

        lock (_receivedStateLock)
        {
            if (IsEffectivelyPaused)
            {
                return;
            }

            var transition = update.IsFull
                ? _inboundDesiredStateReducer.Replace(_inboundDesiredState, update.Baseline!)
                : _inboundDesiredStateReducer.Patch(_inboundDesiredState, update.Patch);
            _inboundDesiredState = transition.State;

            if (transition.Disposition == InboundDesiredMutationDisposition.BufferedUntilBaseline)
            {
                _logger.LogDebug("Buffering inbound {type} for {uid} until full baseline is received", "patch",
                    update.User.UID);
                return;
            }

            if (transition.Disposition != InboundDesiredMutationDisposition.Changed)
            {
                if (!update.Patch.IsEmpty)
                {
                    _logger.LogTrace("Received unchanged {type} update for {uid}, skipping apply",
                        update.IsFull ? "full state" : "patch", update.User.UID);
                }

                return;
            }
        }

        Interlocked.Exchange(ref _lastDataReceivedTicks, DateTime.UtcNow.Ticks);
        ApplyCurrentState();
    }

    private void ApplyCurrentState()
    {
        if (!IsPaired)
        {
            return;
        }

        if (!_runtime.TryInvokeCachedPlayer(static handler => handler.ApplyLastReceivedData()))
        {
            _logger.LogTrace("Received desired state for {uid} without active pair runtime", _pairUid);
        }
    }

    public void ApplyLastReceivedData(bool forced = false)
    {
        if (IsPaired)
        {
            _runtime.TryInvokeCachedPlayer(handler => handler.ApplyLastReceivedData(forced));
        }
    }

    internal void ApplyLastReceivedDataAfterRuntimeTransition(Task transitionTask)
    {
        if (transitionTask.IsCompletedSuccessfully)
        {
            ApplyLastReceivedData();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await transitionTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to wait for pause transition before replaying received data for {uid}",
                    UserData.UID);
            }

            if (!IsEffectivelyPaused)
            {
                ApplyLastReceivedData();
            }
        });
    }

    internal bool IsEffectivelyPausedWithOwnPaused(bool ownPaused)
    {
        return ownPaused || UserPair.OtherPermissions.IsPaused();
    }

    public bool MatchesKnownIdent(string hashedCid)
    {
        return !string.IsNullOrWhiteSpace(hashedCid) &&
               (string.Equals(Ident, hashedCid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(LastKnownIdent, hashedCid, StringComparison.OrdinalIgnoreCase));
    }

    internal Task SetRuntimePaused(bool paused)
    {
        Task? transitionTask = null;
        if (!_runtime.TryInvokeCachedPlayer(handler => transitionTask = handler.SetPaused(paused)))
        {
            return Task.CompletedTask;
        }

        return transitionTask ?? Task.CompletedTask;
    }

    /// <summary>
    /// Confirmed pause means the other player is no longer sending data. Clear the baseline, because
    /// it's no longer kept up to date by those updates.
    ///
    /// This is important for auto-pause. If someone gets auto-paused because of perf thresholds,
    /// unpausing needs to not try to apply the same pre-pause data, or else they'll instantly get
    /// paused again!
    /// </summary>
    internal Task EnterConfirmedPause()
    {
        InvalidateRemoteBaseline();
        return SetRuntimePaused(true);
    }

    internal void InvalidateRemoteBaseline()
    {
        lock (_receivedStateLock)
        {
            if (_inboundDesiredState.HasState)
            {
                _logger.LogDebug("Invalidating received baseline for {uid} because the pair is now paused", UserData.UID);
            }
            _inboundDesiredState = _inboundDesiredStateReducer.Clear();
        }

        _runtime.TryInvokeCachedPlayer(static handler => handler.InvalidateRemoteBaseline());
    }

    internal bool TryCaptureReceivedState(out InboundDesiredState state)
    {
        lock (_receivedStateLock)
        {
            state = _inboundDesiredState;
            return _inboundDesiredState.HasState;
        }
    }

    internal bool ReferencesReceivedFile(string hash, string extension)
    {
        return TryCaptureReceivedState(out InboundDesiredState state) && state.Authority.ReferencesFile(hash, extension);
    }

    private CharacterData? ExportLastReceivedCharacterData()
    {
        lock (_receivedStateLock)
        {
            return _inboundDesiredState.HasState
                ? _characterSyncAlgebra.ExportFull(
                    _characterSyncAlgebra.ApplyPatch(CharacterSyncAlgebra.Empty, _inboundDesiredState.Authority).Snapshot)
                : null;
        }
    }

    public string SetOnlineState(OnlineUserIdentDto dto)
    {
        return _runtime.SetOnlineState(dto);
    }

    internal bool TryReleaseCachedPlayer(PairRuntimeLease lease)
    {
        return _runtime.TryReleaseCachedPlayer(lease);
    }

    internal Task ClearRuntimeEffectsAsync(string reason, CancellationToken cancellationToken = default)
    {
        return _runtime.ClearCachedPlayerAsync(reason, cancellationToken);
    }

    internal Task<bool> EnsureCachedPlayerAsync(CancellationToken cancellationToken = default)
    {
        return _runtime.EnsureCachedPlayerAsync(cancellationToken);
    }

    internal bool HasUnresolvedRuntimeLifetime => _runtime.HasUnresolvedRuntimeLifetime;

    public string? GetNote()
    {
        return _serverConfigurationManager.GetNoteForUid(UserData.UID);
    }

    public string GetPlayerNameHash()
    {
        return _runtime.GetCachedPlayerValue(static handler => handler.PlayerNameHash, string.Empty);
    }

    public bool HasAnyConnection()
    {
        return HasPersistentConnection || HasTemporaryConnection;
    }

    internal PairDisplayRuntimeState GetDisplayRuntimeState(PairDisplayDetails details)
    {
        if (!_runtime.TryLeaseCachedPlayer(out var lease))
        {
            return PairDisplayRuntimeState.Empty;
        }

        using (lease)
        {
            var handler = lease.Handler;
            var pairHandler = handler as PairHandler;
            var soundActivity = (details & PairDisplayDetails.SoundActivity) != 0 && pairHandler is not null
                ? pairHandler.GetRecentSoundActivity()
                : null;
            bool includePerformance = (details & PairDisplayDetails.Performance) != 0;
            PairTriangleMetrics? triangles = null;
            if (includePerformance)
                triangles = (details & PairDisplayDetails.LastTriangleSample) != 0 && pairHandler is not null
                    ? pairHandler.DisplayTriangles : handler.Triangles;

            return new PairDisplayRuntimeState(
                handler.IsVisible,
                handler.PlayerName ?? string.Empty,
                (details & PairDisplayDetails.FileSize) != 0 ? ReadCompletedFileSize(handler.GetLastAppliedDataBytesAsync()) : -1L,
                includePerformance ? handler.LastAppliedVram : PlayerPerformanceMeasurement.Unavailable,
                soundActivity,
                triangles);
        }
    }

    internal void UpdatePersistentPair(UserFullPairDto userPair)
    {
        if (!string.Equals(userPair.User.UID, _pairUid, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cannot replace pair {_pairUid} with user {userPair.User.UID}");
        }

        _relationships.SetPersistent(userPair.OwnPermissions, userPair.OtherPermissions);
        _userPair = userPair;
        RefreshEffectivePermissions();
    }

    internal void UpdateUserData(UserData user)
    {
        if (!string.Equals(user.UID, _pairUid, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cannot replace pair {_pairUid} with user {user.UID}");
        }

        _userPair = _userPair with { User = user };
    }

    internal bool AddPersistentGroup(string groupId, UserPermissions ownPermissions, UserPermissions otherPermissions)
    {
        if (UserPair.Groups.Contains(groupId, StringComparer.Ordinal))
        {
            return false;
        }

        UserPair.Groups.Add(groupId);
        _relationships.SetPersistent(ownPermissions, otherPermissions);
        RefreshEffectivePermissions();
        return true;
    }

    internal bool RemovePersistentGroup(string groupId)
    {
        if (!UserPair.Groups.Remove(groupId))
        {
            return false;
        }

        RefreshEffectivePermissions();
        return true;
    }

    internal void SetPersistentPairState(
        IndividualPairStatus status, UserPermissions ownPermissions, UserPermissions otherPermissions)
    {
        UserPair.IndividualPairStatus = status;
        _relationships.SetPersistent(ownPermissions, otherPermissions);
        RefreshEffectivePermissions();
    }

    internal void SetPersistentIndividualStatus(IndividualPairStatus status)
    {
        UserPair.IndividualPairStatus = status;
        RefreshEffectivePermissions();
    }

    internal void SetPersistentOwnPermissions(UserPermissions permissions)
    {
        _relationships.SetPersistentOwn(permissions);
        RefreshEffectivePermissions();
    }

    internal void SetPersistentOtherPermissions(UserPermissions permissions)
    {
        _relationships.SetPersistentOther(permissions);
        RefreshEffectivePermissions();
    }

    internal bool SetTemporaryState(
        TemporarySyncSource sources, UserPermissions ownPermissions, UserPermissions otherPermissions)
    {
        if (!_relationships.SetTemporary(sources, ownPermissions, otherPermissions))
        {
            return false;
        }

        RefreshEffectivePermissions();
        return true;
    }

    internal void ClearPersistentConnection()
    {
        _userPair.IndividualPairStatus = IndividualPairStatus.None;
        _userPair.Groups.Clear();
        RefreshEffectivePermissions();
    }

    private void RefreshEffectivePermissions()
    {
        (UserPermissions own, UserPermissions other) = _relationships.GetEffectivePermissions(HasPersistentConnection);
        _userPair.OwnPermissions = own;
        _userPair.OtherPermissions = other;
    }

    public void MarkOffline()
    {
        _runtime.MarkOffline();
    }

    internal void RefreshRenderedSkeletonSnapshot()
    {
        _runtime.TryInvokeCachedPlayer(static handler => _ = handler.RefreshRenderedSkeletonSnapshotAsync());
    }

    internal void SetIsUploading()
    {
        _runtime.TryInvokeCachedPlayer(static handler => handler.SetUploading(uploading: true));
    }

    private void ClearUploading()
    {
        _runtime.TryInvokeCachedPlayer(static handler => handler.SetUploading(false));
    }

    internal void ClearRecentSoundActivity()
    {
        _runtime.TryInvokeCachedPlayer(handler =>
        {
            if (handler is PairHandler pairHandler)
            {
                pairHandler.ClearRecentSoundActivity();
            }
        });
    }

    public PairDebugInfo GetDebugInfo()
    {
        return _runtime.GetCachedPlayerValue(
            static handler => new PairDebugInfo(
                true,
                handler.Initialized,
                handler.IsVisible,
                handler.ScheduledForDeletion,
                handler.LastDataReceivedAt,
                handler.LastApplyAttemptAt,
                handler.LastSuccessfulApplyAt,
                handler.LastDownloadCancelReason,
                handler.LastDownloadCancelAt,
                handler.LastFailureReason,
                handler.LastBlockingConditions,
                handler.IsApplying,
                handler.IsDownloading,
                handler.PendingDownloadCount,
                handler.ForbiddenDownloadCount,
                handler.MissingCriticalMods,
                handler.MissingNonCriticalMods,
                handler.MissingForbiddenMods,
                handler.MissingInvalidMods,
                handler.GetApplyMetrics(),
                handler.GetVisibilityDebugInfo(),
                handler.GetHeightThresholdDebugInfo(),
                handler.PenumbraCollectionId, handler.LastKnownObjectIndex, handler.GetDownloadManagerDiagnostics()),
            PairDebugInfo.Empty);
    }

    internal bool TryLeaseCachedPlayer(out PairRuntimeLease lease)
    {
        return _runtime.TryLeaseCachedPlayer(out lease);
    }
}

[Flags]
internal enum PairDisplayDetails : byte
{
    None = 0,
    Performance = 1,
    SoundActivity = 2,
    FileSize = 4,
    LastTriangleSample = 8,
    RowPerformance = Performance | LastTriangleSample,
}

internal readonly record struct PairDisplayRuntimeState(
    bool IsVisible,
    string PlayerName,
    long LastAppliedDataBytes,
    PlayerPerformanceMeasurement Vram,
    PairSoundActivityInfo? RecentSoundActivity,
    PairTriangleMetrics? Triangles)
{
    internal long ActiveTriangleCount => Triangles?.Active ?? -1;

    public static PairDisplayRuntimeState Empty { get; } = new(false, string.Empty, -1L, PlayerPerformanceMeasurement.Unavailable, null, null);
}
