using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using BattleNpcSubKind = FFXIVClientStructs.FFXIV.Client.Game.Object.BattleNpcSubKind;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using LightlessObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.Services.ActorTracking;

public sealed partial class ActorObjectService : IHostedService, IDisposable, IMediatorSubscriber
{
    public readonly record struct ActorDescriptor(
        string Name,
        string HashedContentId,
        nint Address,
        ushort ObjectIndex,
        bool IsLocalPlayer,
        bool IsInGpose,
        DalamudObjectKind ObjectKind,
        LightlessObjectKind? OwnedKind,
        uint OwnerEntityId,
        MinionOrMountIdentity? MinionOrMountIdentity = null,
        ulong GameObjectId = 0,
        ActorLifetimeHandle? Lifetime = null,
        ushort HomeWorldId = 0);

    public readonly record struct MinionOrMountIdentity(DalamudObjectKind ObjectKind, uint DataId);

    internal sealed record PendingActorObservation(nint Address, ushort ObjectIndex, ActorLifetimeHandle Lifetime);

    public readonly record struct TrackingStats(
        int Active,
        int Players,
        int Gpose,
        int Visible,
        int Hashes,
        int PendingHash,
        int RenderedPlayers,
        int RenderedCompanions,
        bool HooksActive,
        bool IsGpose);

    public readonly record struct ObjectRuntimeState(
        nint Address,
        ushort ObjectIndex,
        NativeObjectDrawCondition DrawCondition)
    {
        public nint DrawObjectAddress { get; init; }
        public bool IsReady => Address != nint.Zero && DrawCondition == NativeObjectDrawCondition.None;
        internal bool CanSamplePublishedModels => DrawObjectAddress != nint.Zero && DrawCondition is
            NativeObjectDrawCondition.None or NativeObjectDrawCondition.ModelInSlotLoaded or NativeObjectDrawCondition.ModelFilesInSlotLoaded;
    }

    private readonly ILogger<ActorObjectService> _logger;
    private readonly IFramework _framework;
    private readonly IGameInteropProvider _interop;
    private readonly IClientState _clientState;
    private readonly LightlessMediator _mediator;
    private readonly DrawObjectTrackingService _drawObjectTracking;
    private readonly LightlessConfigService _configService;
    private readonly bool _isWine;

    private readonly ConcurrentDictionary<nint, ActorDescriptor> _trackedActors = new();
    private readonly ConcurrentDictionary<nint, PendingActorObservation> _pendingActorObservations = new();
    private readonly Lock _trackingWorkLock = new();
    private long _trackingGeneration;
    private bool _trackingStopped;
    private bool _zoneTransitionActive;
    private readonly ConcurrentDictionary<nint, byte> _renderedPlayers = new();
    private readonly ConcurrentDictionary<nint, byte> _renderedCompanions = new();

    private IReadOnlyDictionary<string, ActorDescriptor> _visiblePlayersByHash = new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase);
    private int _visibilityGeneration;

    private ActorSnapshot _snapshot = ActorSnapshot.Empty;
    private GposeSnapshot _gposeSnapshot = GposeSnapshot.Empty;
    private OwnedSlotState _ownedSlotState = OwnedSlotState.Empty;
    private IReadOnlyDictionary<uint, OwnedSlotState> _ownedSlotsByOwner = new Dictionary<uint, OwnedSlotState>();

    private Hook<Character.Delegates.OnInitialize>? _onInitializeHook;
    private Hook<Character.Delegates.Terminate>? _onTerminateHook;
    private Hook<Character.Delegates.Dtor>? _onDestructorHook;
    private Hook<Companion.Delegates.OnInitialize>? _onCompanionInitializeHook;
    private Hook<Companion.Delegates.Terminate>? _onCompanionTerminateHook;
    private Hook<Companion.Delegates.Dtor>? _onCompanionDestructorHook;

    private bool _hooksActive;

    public ActorObjectService(
        ILogger<ActorObjectService> logger,
        IFramework framework,
        IGameInteropProvider interop,
        IClientState clientState,
        LightlessMediator mediator,
        DrawObjectTrackingService drawObjectTracking,
        LightlessConfigService configService)
    {
        _logger = logger;
        _framework = framework;
        _interop = interop;
        _clientState = clientState;
        _mediator = mediator;
        _drawObjectTracking = drawObjectTracking;
        _configService = configService;
        _isWine = Dalamud.Utility.Util.IsWine();

        _mediator.Subscribe<DalamudLogoutMessage>(this, _ => QueueTrackingWork(() => ClearTrackingState()));
        _mediator.Subscribe<GposeStartMessage>(this, _ => QueueTrackingWork(ReconcileObjectTable));
        _mediator.Subscribe<DrawObjectLinkedMessage>(this, HandleDrawObjectLinked);
        _mediator.Subscribe<DrawObjectUnlinkedMessage>(this, HandleDrawObjectUnlinked);
        _mediator.Subscribe<FrameworkTickMessage>(this, _ => ProcessPendingActorObservations());
    }

    private ActorSnapshot Snapshot => Volatile.Read(ref _snapshot);
    private GposeSnapshot CurrentGposeSnapshot => Volatile.Read(ref _gposeSnapshot);

    public IReadOnlyList<nint> PlayerAddresses => Snapshot.PlayerAddresses;
    public IEnumerable<ActorDescriptor> ObjectDescriptors => Snapshot.ByAddress.Values;
    public IReadOnlyList<ActorDescriptor> PlayerDescriptors => Snapshot.PlayerDescriptors;
    public IReadOnlyList<ActorDescriptor> OwnedDescriptors => Snapshot.OwnedDescriptors;
    public IReadOnlyList<ActorDescriptor> GposeDescriptors => CurrentGposeSnapshot.GposeDescriptors;
    public LightlessMediator Mediator => _mediator;
    public int VisibilityGeneration => Volatile.Read(ref _visibilityGeneration);
    public IReadOnlyDictionary<string, ActorDescriptor> VisiblePlayersByHash => Volatile.Read(ref _visiblePlayersByHash);

    public bool HooksActive => _hooksActive;
    public bool DrawHooksActive => _drawObjectTracking.HooksActive;
    internal bool IsZoneTransitionActive => _zoneTransitionActive;
    public IReadOnlyList<nint> RenderedPlayerAddresses => Snapshot.OwnedObjects.RenderedPlayers;
    public IReadOnlyList<nint> RenderedCompanionAddresses => Snapshot.OwnedObjects.RenderedCompanions;
    public IReadOnlyList<nint> OwnedObjectAddresses => Snapshot.OwnedObjects.OwnedAddresses;
    public IReadOnlyDictionary<nint, LightlessObjectKind> OwnedObjects => Snapshot.OwnedObjects.Map;
    public nint LocalPlayerAddress => Volatile.Read(ref _ownedSlotState).Player.Address;
    public nint LocalPetAddress => Volatile.Read(ref _ownedSlotState).Pet.Address;
    public nint LocalMinionOrMountAddress => Volatile.Read(ref _ownedSlotState).MinionOrMount.Address;
    public nint LocalCompanionAddress => Volatile.Read(ref _ownedSlotState).Companion.Address;
    public nint LocalFashionAccessoryAddress => Volatile.Read(ref _ownedSlotState).FashionAccessory.Address;

    public TrackingStats GetTrackingStatsSnapshot()
    {
        var snapshot = Snapshot;
        var gposeSnapshot = CurrentGposeSnapshot;
        var visible = VisiblePlayersByHash;
        var hashCount = snapshot.PlayerDescriptors
            .Select(descriptor => descriptor.HashedContentId)
            .Where(hash => !string.IsNullOrEmpty(hash))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var pendingHashCount = snapshot.PlayerDescriptors.Count(descriptor => !descriptor.IsInGpose && string.IsNullOrEmpty(descriptor.HashedContentId));

        return new TrackingStats(
            snapshot.ByAddress.Count,
            snapshot.PlayerDescriptors.Count,
            gposeSnapshot.GposeDescriptors.Count,
            visible.Count,
            hashCount,
            pendingHashCount,
            _renderedPlayers.Count,
            _renderedCompanions.Count,
            _hooksActive,
            _clientState.IsGPosing);
    }

    public bool TryGetTrackedDescriptor(nint address, out ActorDescriptor descriptor)
    {
        if (Snapshot.ByAddress.TryGetValue(address, out descriptor))
            return true;

        descriptor = default;
        return false;
    }

    public bool TryGetTrackedActorByHash(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(hash))
            return false;

        return VisiblePlayersByHash.TryGetValue(hash, out descriptor) && descriptor.Address != nint.Zero;
    }

    internal bool TryGetVisiblePlayerByObjectIndex(ushort objectIndex, out ActorDescriptor descriptor)
    {
        var players = Snapshot.PlayerDescriptors;
        for (var i = 0; i < players.Count; i++)
        {
            var candidate = players[i];
            if (candidate.ObjectIndex != objectIndex
                || candidate.IsInGpose && !_clientState.IsGPosing)
            {
                continue;
            }

            descriptor = candidate;
            return true;
        }

        descriptor = default;
        return false;
    }

    public bool TryGetPlayerByNameAndWorld(string name, ushort homeWorldId, out ActorDescriptor descriptor)
    {
        descriptor = default;
        var found = false;
        foreach (var candidate in Snapshot.PlayerDescriptors)
        {
            if (candidate.HomeWorldId != homeWorldId || !string.Equals(candidate.Name, name, StringComparison.Ordinal))
                continue;
            if (!found || IsBetterNameMatch(candidate, descriptor))
            {
                descriptor = candidate;
                found = true;
            }
        }
        return found;
    }

    public bool TryGetHashedCidFromAddressOnFrameworkThread(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (address == nint.Zero)
            return false;

        if (!_framework.IsInFrameworkUpdateThread)
        {
            _logger.LogWarning("TryGetHashedCidFromAddressOnFrameworkThread called outside framework thread");
            return false;
        }

        return TryGetHashedCidFromAddressInternal(address, out hashedCid);
    }

    public async Task<(bool Success, string HashedCid)> TryGetHashedCidFromAddressAsync(nint address)
    {
        if (address == nint.Zero)
        {
            return (false, string.Empty);
        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            var success = TryGetHashedCidFromAddressInternal(address, out var hashedCid);
            return (success, hashedCid);
        }

        return await RunTrackingWorkOnFrameworkThread(() =>
        {
            var success = TryGetHashedCidFromAddressInternal(address, out var candidate);
            return (success, candidate);
        }, (false, string.Empty)).ConfigureAwait(false);
    }

    public bool TryGetHashedCidFromAddressSnapshot(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (address == nint.Zero)
            return false;

        if (!Snapshot.ByAddress.TryGetValue(address, out var descriptor))
            return false;

        if (string.IsNullOrEmpty(descriptor.HashedContentId))
            return false;

        hashedCid = descriptor.HashedContentId;
        return true;
    }

    public bool HasRenderedPlayerAddress(nint address)
    {
        if (address == nint.Zero)
            return false;

        return _renderedPlayers.ContainsKey(address);
    }

    public bool TryGetOwnedActor(LightlessObjectKind kind, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (!TryGetOwnedObject(kind, out var address))
            return false;

        return Snapshot.ByAddress.TryGetValue(address, out descriptor);
    }

    public bool TryGetLocalMinionOrMount(out nint address, out MinionOrMountIdentity identity)
    {
        identity = default;
        var snapshot = Snapshot;
        address = snapshot.OwnedObjects.LocalMinionOrMount;
        if (address == nint.Zero ||
            !snapshot.ByAddress.TryGetValue(address, out var descriptor) ||
            descriptor.MinionOrMountIdentity is not { } resolved)
        {
            return false;
        }

        identity = resolved;
        return true;
    }

    public bool TryGetOwnedActor(uint ownerEntityId, LightlessObjectKind? kindFilter, out ActorDescriptor descriptor)
    {
        descriptor = default;
        var candidates = GetOwnedActorCandidates(ownerEntityId);
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (candidate.OwnerEntityId != ownerEntityId)
                continue;

            if (kindFilter.HasValue && candidate.OwnedKind != kindFilter)
                continue;

            descriptor = candidate;
            return true;
        }

        return false;
    }

    internal IReadOnlyList<ActorDescriptor> GetOwnedActorCandidates(uint ownerEntityId)
        => ActorEntityIdUtils.IsValid(ownerEntityId) && Snapshot.ByOwnerEntityId.TryGetValue(ownerEntityId, out var candidates)
            ? candidates : [];

    public bool TryGetTrackedPlayerByOwnerEntityId(uint ownerEntityId, out ActorDescriptor descriptor)
    {
        if (!TryGetOwnedActor(ownerEntityId, LightlessObjectKind.Player, out descriptor))
            return false;

        return descriptor.ObjectKind == DalamudObjectKind.Pc
            && descriptor.Address != nint.Zero;
    }

    public bool TryResolveDescriptorByAddressOnFrameworkThread(nint address, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (address == nint.Zero)
            return false;

        if (!_framework.IsInFrameworkUpdateThread)
        {
            _logger.LogWarning("TryResolveDescriptorByAddressOnFrameworkThread called outside framework thread");
            return false;
        }

        return TryResolveDescriptorByAddressInternal(address, out descriptor);
    }

    public async Task<(bool Success, ActorDescriptor Descriptor)> TryResolveDescriptorByAddressAsync(nint address,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (address == nint.Zero)
        {
            return (false, default);
        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            var success = TryResolveDescriptorByAddressInternal(address, out var descriptor);
            return (success, descriptor);
        }

        return await RunTrackingWorkOnFrameworkThread(() =>
        {
            var success = TryResolveDescriptorByAddressInternal(address, out var candidate);
            return (success, candidate);
        }, (false, default), cancellationToken).ConfigureAwait(false);
    }

    public bool TryGetOwnedObject(LightlessObjectKind kind, out nint address)
    {
        address = Volatile.Read(ref _ownedSlotState).Get(kind).Address;
        return address != nint.Zero;
    }

    public bool TryGetOwnedObject(uint ownerEntityId, LightlessObjectKind kind, out nint address, out ushort objectIndex)
    {
        var slot = GetOwnedSlot(ownerEntityId, kind);
        address = slot.Address;
        objectIndex = address != nint.Zero ? slot.ObjectIndex : (ushort)0;
        return address != nint.Zero;
    }

    internal DalamudObjectKind GetOwnedSlotObjectKind(uint ownerEntityId, LightlessObjectKind kind)
        => GetOwnedSlot(ownerEntityId, kind).ObjectKind;

    private OwnedSlotEntry GetOwnedSlot(uint ownerEntityId, LightlessObjectKind kind)
        => ActorEntityIdUtils.IsValid(ownerEntityId) && Volatile.Read(ref _ownedSlotsByOwner).TryGetValue(ownerEntityId, out var slots)
            ? slots.Get(kind) : OwnedSlotEntry.Empty;

    public bool TryGetObjectRuntimeStateOnFrameworkThread(nint address, out ObjectRuntimeState state)
    {
        state = default;
        if (address == nint.Zero)
            return false;

        if (!_framework.IsInFrameworkUpdateThread)
        {
            _logger.LogWarning("TryGetObjectRuntimeStateOnFrameworkThread called outside framework thread");
            return false;
        }

        return TryGetObjectRuntimeStateInternal(address, out state);
    }

    public async Task<(bool Success, ObjectRuntimeState State)> TryGetObjectRuntimeStateAsync(nint address,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (address == nint.Zero)
        {
            return (false, default);
        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            var success = TryGetObjectRuntimeStateInternal(address, out var state);
            return (success, state);
        }

        return await RunTrackingWorkOnFrameworkThread(() =>
        {
            var success = TryGetObjectRuntimeStateInternal(address, out var candidate);
            return (success, candidate);
        }, (false, default(ObjectRuntimeState)), cancellationToken).ConfigureAwait(false);
    }

    public bool IsLocalOwnerEntity(uint ownerEntityId)
    {
        if (!ActorEntityIdUtils.IsValid(ownerEntityId))
            return false;

        var localOwnerEntityId = Volatile.Read(ref _ownedSlotState).Player.OwnerEntityId;
        return ActorEntityIdUtils.IsValid(localOwnerEntityId) && localOwnerEntityId == ownerEntityId;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            InitializeHooks();
            QueueTrackingWork(CollectInitialTrackedActors);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize ActorObjectService hooks, falling back to empty cache.");
            DisposeHooks();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeHooks();
        ClearTrackingState(stop: true);
        _mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private void CollectInitialTrackedActors()
    {
        if (!_hooksActive)
            return;

        try
        {
            ReconcileObjectTable();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to collect actors present when ActorObjectService started.");
        }
    }

    private unsafe void ProcessPendingActorObservations()
    {
        if (_pendingActorObservations.IsEmpty || _zoneTransitionActive || !CanAccessNativeActors || !_hooksActive || !_clientState.IsLoggedIn)
            return;

        foreach (var request in _pendingActorObservations.Values)
        {
            if (!NativeGameObjectUtils.TryGetGameObjectByIndex(request.ObjectIndex, request.Address, out var gameObject))
                continue;

            var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
            if (objectKind == DalamudObjectKind.None)
                continue;

            if (TryBuildTrackableDescriptor(gameObject, objectKind, out var descriptor))
            {
                PublishPendingActorObservation(request, descriptor);
            }
            else
            {
                _pendingActorObservations.TryRemove(new(request.Address, request));
            }
        }
    }

    internal PendingActorObservation BeginActorTracking(nint address, ushort objectIndex)
    {
        UntrackLifecycleAddress(address);
        var request = new PendingActorObservation(address, objectIndex, new ActorLifetimeHandle());
        _pendingActorObservations[address] = request;
        return request;
    }

    internal void PublishPendingActorObservation(PendingActorObservation request, ActorDescriptor descriptor)
    {
        if (_zoneTransitionActive || !_pendingActorObservations.TryGetValue(request.Address, out var current)
            || !ReferenceEquals(current, request))
            return;

        TrackResolvedDescriptor(descriptor with { Lifetime = request.Lifetime });
        if (descriptor.IsInGpose || descriptor.ObjectKind != DalamudObjectKind.Pc || !string.IsNullOrEmpty(descriptor.HashedContentId))
            _pendingActorObservations.TryRemove(new(request.Address, request));
    }

    private void RequestActorObservation(nint address, ushort objectIndex)
    {
        var hasTracked = Snapshot.ByAddress.TryGetValue(address, out var tracked);
        if (hasTracked && !tracked.IsInGpose
            && (tracked.ObjectKind != DalamudObjectKind.Pc || !string.IsNullOrEmpty(tracked.HashedContentId)))
            return;

        _pendingActorObservations.GetOrAdd(address,
            _ => new PendingActorObservation(address, objectIndex, tracked.Lifetime ?? new ActorLifetimeHandle()));
    }

    public void Dispose()
    {
        DisposeHooks();
        ClearTrackingState(stop: true);
        _mediator.UnsubscribeAll(this);
        GC.SuppressFinalize(this);
    }

    private void HandleDrawObjectLinked(DrawObjectLinkedMessage msg)
    {
        if (msg.GameObject == nint.Zero)
            return;

        if (_framework.IsInFrameworkUpdateThread)
        {
            RequestActorObservation(msg.GameObject, msg.ObjectIndex);
            UpdateRenderedState(msg.GameObject, linked: true);
            return;
        }

        QueueTrackingWork(() =>
        {
            RequestActorObservation(msg.GameObject, msg.ObjectIndex);
            UpdateRenderedState(msg.GameObject, linked: true);
        });
    }

    private void HandleDrawObjectUnlinked(DrawObjectUnlinkedMessage msg)
    {
        if (msg.GameObject == nint.Zero)
            return;

        if (_framework.IsInFrameworkUpdateThread)
        {
            UpdateRenderedState(msg.GameObject, linked: false);
            return;
        }

        QueueTrackingWork(() => UpdateRenderedState(msg.GameObject, linked: false));
    }

    private void UpdateRenderedState(nint address, bool linked)
    {
        if (address == nint.Zero)
            return;

        var changed = false;
        if (!linked)
        {
            changed = ClearRenderedAddress(address);
        }
        else if (TryGetTrackedDescriptor(address, out var descriptor))
        {
            changed = SyncRenderedState(descriptor);
        }

        if (changed)
            PublishSnapshots();
    }

    private bool SyncRenderedState(ActorDescriptor descriptor)
    {
        var changed = false;
        if (_drawObjectTracking.HooksActive && _drawObjectTracking.HasDrawObjectLinked(descriptor.Address))
        {
            changed |= MarkRendered(descriptor);
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Pc)
        {
            changed |= _renderedPlayers.TryRemove(descriptor.Address, out _);
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Companion)
        {
            changed |= _renderedCompanions.TryRemove(descriptor.Address, out _);
        }

        return changed;
    }

    private bool MarkRendered(ActorDescriptor descriptor)
    {
        var changed = false;
        if (descriptor.ObjectKind == DalamudObjectKind.Pc)
        {
            changed |= _renderedPlayers.TryAdd(descriptor.Address, 1);
            changed |= _renderedCompanions.TryRemove(descriptor.Address, out _);
            return changed;
        }

        if (descriptor.ObjectKind == DalamudObjectKind.Companion)
        {
            changed |= _renderedCompanions.TryAdd(descriptor.Address, 1);
            changed |= _renderedPlayers.TryRemove(descriptor.Address, out _);
        }

        return changed;
    }

    private bool ClearRenderedAddress(nint address)
    {
        var changed = false;
        changed |= _renderedPlayers.TryRemove(address, out _);
        changed |= _renderedCompanions.TryRemove(address, out _);
        return changed;
    }

    private unsafe void InitializeHooks()
    {
        if (_hooksActive)
            return;

        var characterInitializeAddress = (nint)Character.StaticVirtualTablePointer->OnInitialize;
        _onInitializeHook = _interop.HookFromAddress<Character.Delegates.OnInitialize>(
            characterInitializeAddress,
            OnCharacterInitialized);

        var characterTerminateAddress = (nint)Character.StaticVirtualTablePointer->Terminate;
        _onTerminateHook = _interop.HookFromAddress<Character.Delegates.Terminate>(
            characterTerminateAddress,
            OnCharacterTerminated);

        var characterDestructorAddress = (nint)Character.StaticVirtualTablePointer->Dtor;
        _onDestructorHook = _interop.HookFromAddress<Character.Delegates.Dtor>(
            characterDestructorAddress,
            OnCharacterDisposed);

        var companionInitializeAddress = (nint)Companion.StaticVirtualTablePointer->OnInitialize;
        if (companionInitializeAddress != characterInitializeAddress)
        {
            _onCompanionInitializeHook = _interop.HookFromAddress<Companion.Delegates.OnInitialize>(
                companionInitializeAddress,
                OnCompanionInitialized);
        }

        var companionTerminateAddress = (nint)Companion.StaticVirtualTablePointer->Terminate;
        if (companionTerminateAddress != characterTerminateAddress)
        {
            _onCompanionTerminateHook = _interop.HookFromAddress<Companion.Delegates.Terminate>(
                companionTerminateAddress,
                OnCompanionTerminated);
        }

        var companionDestructorAddress = (nint)Companion.StaticVirtualTablePointer->Dtor;
        if (companionDestructorAddress != characterDestructorAddress)
        {
            _onCompanionDestructorHook = _interop.HookFromAddress<Companion.Delegates.Dtor>(
                companionDestructorAddress,
                OnCompanionDisposed);
        }

        _onInitializeHook.Enable();
        _onTerminateHook.Enable();
        _onDestructorHook.Enable();
        _onCompanionInitializeHook?.Enable();
        _onCompanionTerminateHook?.Enable();
        _onCompanionDestructorHook?.Enable();

        _hooksActive = true;
        _logger.LogTrace("ActorObjectService hooks enabled.");
    }

    private unsafe void OnCharacterInitialized(Character* chara)
    {
        ExecuteOriginal(() => _onInitializeHook!.Original(chara), "Error invoking original character initialize.");
        TrackLifecycleObject((GameObject*)chara);
    }

    private unsafe void OnCharacterTerminated(Character* chara)
    {
        var address = (nint)chara;
        UntrackLifecycleAddress(address);
        ExecuteOriginal(() => _onTerminateHook!.Original(chara), "Error invoking original character terminate.");
    }

    private unsafe GameObject* OnCharacterDisposed(Character* chara, byte freeMemory)
    {
        var address = (nint)chara;
        UntrackLifecycleAddress(address);
        try
        {
            return _onDestructorHook!.Original(chara, freeMemory);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error invoking original character destructor.");
            return null;
        }
    }

    private unsafe void OnCompanionInitialized(Companion* companion)
    {
        ExecuteOriginal(() => _onCompanionInitializeHook!.Original(companion), "Error invoking original companion initialize.");
        TrackLifecycleObject((GameObject*)companion);
    }

    private unsafe void OnCompanionTerminated(Companion* companion)
    {
        var address = (nint)companion;
        UntrackLifecycleAddress(address);
        ExecuteOriginal(() => _onCompanionTerminateHook!.Original(companion), "Error invoking original companion terminate.");
    }

    private unsafe GameObject* OnCompanionDisposed(Companion* companion, byte freeMemory)
    {
        var address = (nint)companion;
        UntrackLifecycleAddress(address);
        try
        {
            return _onCompanionDestructorHook!.Original(companion, freeMemory);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error invoking original companion destructor.");
            return null;
        }
    }

    private unsafe void TrackLifecycleObject(GameObject* gameObject)
    {
        if (gameObject == null)
            return;

        BeginActorTracking((nint)gameObject, gameObject->ObjectIndex);
    }

    internal void UntrackLifecycleAddress(nint address)
    {
        if (address == nint.Zero)
            return;

        _pendingActorObservations.TryRemove(address, out _);
        UntrackGameObject(address);
    }

    private unsafe void ReconcileObjectTable()
    {
        if (_zoneTransitionActive)
            return;

        var manager = GameObjectManager.Instance();
        if (manager == null)
            return;

        var descriptors = new List<ActorDescriptor>();
        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ActorEntityIdUtils.Normalize(((Character*)localPlayerAddress)->EntityId) : 0;
        var objects = manager->Objects.IndexSorted;
        for (var i = 0; i < objects.Length; i++)
        {
            var gameObject = objects[i].Value;
            if (!NativeGameObjectUtils.IsValidObjectTableEntry(gameObject, i))
                continue;

            var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
            if (!IsSupportedObjectKind(objectKind))
                continue;

            var descriptor = BuildDescriptor(gameObject, objectKind, localPlayerAddress, localEntityId);
            if (descriptor is null || !IsTrackableDescriptor(descriptor.Value))
                continue;

            descriptors.Add(descriptor.Value);
        }

        ReconcileDescriptors(descriptors);
    }

    private void TrackDescriptor(ActorDescriptor descriptor)
    {
        var hadExisting = _trackedActors.TryGetValue(descriptor.Address, out var existingAtAddress);
        descriptor = AssignObservedLifetime(hadExisting ? existingAtAddress : null, descriptor);
        var plan = new MutationPlan();

        if (hadExisting)
        {
            if (!existingAtAddress.Equals(descriptor))
            {
                plan.Changed.Add((existingAtAddress, descriptor));
            }
        }
        else
        {
            plan.Added.Add(descriptor);
        }

        if (TryGetCanonicalReplacementDescriptor(descriptor, _trackedActors.Values, out var replacedDescriptor))
        {
            plan.Replacements.Add((replacedDescriptor, descriptor));
        }

        CommitMutation(plan);

        if (_configService.Current.VerboseDiagnosticLogging)
        {
            _logger.LogTrace(
                "Actor tracked: {Name} addr={Address:X} idx={Index} owned={OwnedKind} local={Local} gpose={Gpose}",
                descriptor.Name,
                descriptor.Address,
                descriptor.ObjectIndex,
                descriptor.OwnedKind?.ToString() ?? "<none>",
                descriptor.IsLocalPlayer,
                descriptor.IsInGpose);
        }
    }

    private ActorDescriptor AssignObservedLifetime(ActorDescriptor? existing, ActorDescriptor observed)
    {
        if (_pendingActorObservations.TryGetValue(observed.Address, out var pending) && pending.ObjectIndex == observed.ObjectIndex)
            return observed with { Lifetime = pending.Lifetime };

        return AssignLifetime(existing, observed, false);
    }

    internal static ActorDescriptor AssignLifetime(ActorDescriptor? existing, ActorDescriptor observed, bool beginsLifetime)
    {
        if (beginsLifetime)
        {
            return observed with { Lifetime = new ActorLifetimeHandle() };
        }

        if (observed.Lifetime is not null)
        {
            return observed;
        }

        if (existing is { Lifetime: not null } current && HasSameNativeIdentity(current, observed))
        {
            return observed with { Lifetime = current.Lifetime };
        }

        return observed with { Lifetime = new ActorLifetimeHandle() };
    }

    private static bool HasSameNativeIdentity(ActorDescriptor current, ActorDescriptor observed)
    {
        return current.Address == observed.Address &&
               current.ObjectIndex == observed.ObjectIndex &&
               current.GameObjectId == observed.GameObjectId &&
               current.ObjectKind == observed.ObjectKind &&
               current.OwnedKind == observed.OwnedKind &&
               current.OwnerEntityId == observed.OwnerEntityId &&
               current.MinionOrMountIdentity == observed.MinionOrMountIdentity;
    }

    internal void ReconcileDescriptors(IReadOnlyList<ActorDescriptor> descriptors)
    {
        var previous = _trackedActors.Values;
        var plan = new MutationPlan();
        var seenAddresses = new HashSet<nint>();
        for (var i = 0; i < descriptors.Count; i++)
        {
            var descriptor = descriptors[i];
            if (!seenAddresses.Add(descriptor.Address))
                continue;

            if (_trackedActors.TryGetValue(descriptor.Address, out var existingAtAddress))
            {
                descriptor = AssignObservedLifetime(existingAtAddress, descriptor);
                if (!existingAtAddress.Equals(descriptor))
                {
                    plan.Changed.Add((existingAtAddress, descriptor));
                }
                else
                {
                    continue;
                }
            }
            else
            {
                descriptor = AssignObservedLifetime(null, descriptor);
                plan.Added.Add(descriptor);
            }

            if (previous.Count != 0 && TryGetCanonicalReplacementDescriptor(descriptor, previous, out var replacedDescriptor))
            {
                plan.Replacements.Add((replacedDescriptor, descriptor));
            }
        }

        foreach (var descriptor in previous)
        {
            if (!seenAddresses.Contains(descriptor.Address))
                plan.Removed.Add(descriptor);
        }

        CommitMutation(plan);
    }

    private void UntrackGameObject(nint address)
    {
        if (address == nint.Zero)
            return;

        if (!_trackedActors.TryGetValue(address, out var descriptor))
            return;

        var plan = new MutationPlan();
        plan.Removed.Add(descriptor);
        CommitMutation(plan);

        if (_configService.Current.VerboseDiagnosticLogging)
        {
            _logger.LogTrace(
                "Actor untracked: {Name} addr={Address:X} idx={Index} owned={OwnedKind}",
                descriptor.Name,
                descriptor.Address,
                descriptor.ObjectIndex,
                descriptor.OwnedKind?.ToString() ?? "<none>");
        }
    }

    private void CommitMutation(MutationPlan plan)
    {
        if (plan.IsEmpty)
            return;

        var removeByAddress = new Dictionary<nint, ActorDescriptor>();
        foreach (var descriptor in plan.Removed)
        {
            removeByAddress[descriptor.Address] = descriptor;
        }

        foreach (var (oldDescriptor, _) in plan.Changed)
        {
            removeByAddress[oldDescriptor.Address] = oldDescriptor;
        }

        foreach (var (oldDescriptor, _) in plan.Replacements)
        {
            removeByAddress[oldDescriptor.Address] = oldDescriptor;
        }

        var upsertByAddress = new Dictionary<nint, ActorDescriptor>();
        foreach (var descriptor in plan.Added)
        {
            upsertByAddress[descriptor.Address] = descriptor;
        }

        foreach (var (_, newDescriptor) in plan.Changed)
        {
            upsertByAddress[newDescriptor.Address] = newDescriptor;
        }

        foreach (var (_, newDescriptor) in plan.Replacements)
        {
            upsertByAddress[newDescriptor.Address] = newDescriptor;
        }

        // assign lifetimes before removing old entries or publishing any observations
        foreach (var (address, descriptor) in upsertByAddress)
        {
            var hadExisting = _trackedActors.TryGetValue(address, out var existing);
            upsertByAddress[address] = AssignObservedLifetime(hadExisting ? existing : null, descriptor);
        }

        var anyMutation = false;
        var removedByAddress = new Dictionary<nint, ActorDescriptor>();
        foreach (var descriptor in removeByAddress.Values)
        {
            if (RemoveDescriptorInternal(descriptor))
            {
                removedByAddress[descriptor.Address] = descriptor;
                anyMutation = true;
            }
        }

        foreach (var descriptor in upsertByAddress.Values)
        {
            if (AddOrUpdateDescriptorInternal(descriptor))
            {
                anyMutation = true;
            }
        }

        if (anyMutation)
        {
            PublishSnapshots();
        }

        var replacementOldAddresses = new HashSet<nint>(plan.Replacements.Select(replacement => replacement.OldDescriptor.Address));
        var untrackedDescriptors = new Dictionary<nint, ActorDescriptor>();

        foreach (var (oldDescriptor, newDescriptor) in plan.Changed)
        {
            if (ShouldPublishUntrack(oldDescriptor, newDescriptor) && !replacementOldAddresses.Contains(oldDescriptor.Address))
            {
                untrackedDescriptors[oldDescriptor.Address] = oldDescriptor;
            }
        }

        foreach (var descriptor in plan.Removed)
        {
            if (!replacementOldAddresses.Contains(descriptor.Address))
            {
                untrackedDescriptors[descriptor.Address] = descriptor;
            }
        }

        foreach (var descriptor in untrackedDescriptors.Values)
        {
            PublishAddressUntracked(descriptor);
        }

        foreach (var descriptor in removedByAddress.Values)
        {
            PublishOwnedUntracked(descriptor);
        }

        foreach (var (oldDescriptor, newDescriptor) in plan.Replacements)
        {
            if (oldDescriptor.Address != newDescriptor.Address)
            {
                PublishAddressReplaced(oldDescriptor, upsertByAddress[newDescriptor.Address]);
            }
        }

        foreach (var descriptor in upsertByAddress.Values)
        {
            if (!descriptor.IsInGpose && descriptor.ObjectKind == DalamudObjectKind.Pc && string.IsNullOrEmpty(descriptor.HashedContentId))
                RequestActorObservation(descriptor.Address, descriptor.ObjectIndex);
            PublishAddressTracked(descriptor);
        }

        foreach (var descriptor in upsertByAddress.Values)
        {
            PublishOwnedTracked(descriptor);
        }
    }

    private bool AddOrUpdateDescriptorInternal(ActorDescriptor descriptor)
    {
        if (_trackedActors.TryGetValue(descriptor.Address, out var existing) && existing.Equals(descriptor))
        {
            return SyncRenderedState(descriptor);
        }

        _trackedActors[descriptor.Address] = descriptor;
        _ = SyncRenderedState(descriptor);
        return true;
    }

    private bool RemoveDescriptorInternal(ActorDescriptor descriptor)
    {
        if (!_trackedActors.TryRemove(descriptor.Address, out var removed))
            return false;

        _ = ClearRenderedAddress(removed.Address);
        return true;
    }

    private bool TryGetCanonicalReplacementDescriptor(
        ActorDescriptor descriptor,
        IEnumerable<ActorDescriptor> candidates,
        out ActorDescriptor replacedDescriptor)
    {
        replacedDescriptor = default;
        if (!TryBuildCanonicalReplacementKey(descriptor, out var descriptorKey))
            return false;

        var found = false;
        ActorDescriptor best = default;
        foreach (var candidate in candidates)
        {
            if (candidate.Address == descriptor.Address)
                continue;

            if (descriptor.IsInGpose || candidate.IsInGpose)
                continue;

            if (!TryBuildCanonicalReplacementKey(candidate, out var candidateKey))
                continue;

            if (!string.Equals(candidateKey, descriptorKey, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!found || IsBetterNameMatch(candidate, best))
            {
                best = candidate;
                found = true;
            }
        }

        if (!found)
            return false;

        replacedDescriptor = best;
        return true;
    }

    private static bool TryBuildCanonicalReplacementKey(ActorDescriptor descriptor, out string replacementKey)
    {
        replacementKey = string.Empty;
        if (descriptor.ObjectKind != DalamudObjectKind.Pc)
            return false;

        var hash = descriptor.HashedContentId;
        if (string.IsNullOrEmpty(hash))
            return false;

        replacementKey = hash;
        return true;
    }
    private void UpdateVisiblePlayersSnapshot(Dictionary<string, ActorDescriptor> visible)
    {
        var previous = VisiblePlayersByHash;
        if (VisiblePlayersEqual(previous, visible))
            return;

        Volatile.Write(ref _visiblePlayersByHash, visible);
        Interlocked.Increment(ref _visibilityGeneration);
    }

    private static bool VisiblePlayersEqual(IReadOnlyDictionary<string, ActorDescriptor> left, Dictionary<string, ActorDescriptor> right)
    {
        if (left.Count != right.Count)
            return false;

        foreach (var entry in right)
        {
            if (!left.TryGetValue(entry.Key, out var existing))
                return false;

            if (!existing.Equals(entry.Value))
                return false;
        }

        return true;
    }

    private unsafe bool TryResolveDescriptorByAddressInternal(nint address, out ActorDescriptor descriptor)
    {
        descriptor = default;

        if (_zoneTransitionActive || !TryGetLiveActor(address, out var gameObject))
            return false;

        var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
        if (!TryBuildTrackableDescriptor(gameObject, objectKind, out descriptor))
            return false;

        descriptor = TrackResolvedDescriptor(descriptor);
        return true;
    }

    /// <summary> publishes a descriptor after its native address has been validated </summary>
    internal ActorDescriptor TrackResolvedDescriptor(ActorDescriptor descriptor)
    {
        var hasExisting = Snapshot.ByAddress.TryGetValue(descriptor.Address, out var existing);
        descriptor = AssignObservedLifetime(hasExisting ? existing : null, descriptor);
        if (!hasExisting || !existing.Equals(descriptor))
        {
            TrackDescriptor(descriptor);
        }

        return descriptor;
    }

    private void PublishSnapshots()
    {
        var descriptors = _trackedActors.SnapshotValues();

        var playerCount = 0;
        var ownedCount = 0;
        var gposeCount = 0;
        var renderedPlayerCount = 0;
        var renderedCompanionCount = 0;
        var ownerPlayerByEntityId = new Dictionary<uint, ActorDescriptor>();

        foreach (var descriptor in descriptors)
        {
            if (descriptor.ObjectKind == DalamudObjectKind.Pc)
            {
                playerCount++;

                if (ActorEntityIdUtils.IsValid(descriptor.OwnerEntityId)
                    && !string.IsNullOrEmpty(descriptor.HashedContentId)
                    && (!ownerPlayerByEntityId.TryGetValue(descriptor.OwnerEntityId, out var existingOwner)
                        || IsBetterNameMatch(descriptor, existingOwner)))
                {
                    ownerPlayerByEntityId[descriptor.OwnerEntityId] = descriptor;
                }
            }

            if (descriptor.OwnedKind is not null)
            {
                ownedCount++;
            }

            if (descriptor.IsInGpose)
            {
                gposeCount++;
            }

            if (descriptor.ObjectKind == DalamudObjectKind.Pc && _renderedPlayers.ContainsKey(descriptor.Address))
            {
                renderedPlayerCount++;
            }

            if (descriptor.ObjectKind == DalamudObjectKind.Companion && _renderedCompanions.ContainsKey(descriptor.Address))
            {
                renderedCompanionCount++;
            }
        }

        var playerDescriptors = new ActorDescriptor[playerCount];
        var ownedDescriptors = new ActorDescriptor[ownedCount];
        var playerAddresses = new nint[playerCount];
        var gposeDescriptors = new ActorDescriptor[gposeCount];
        var gposeAddresses = new nint[gposeCount];

        var renderedPlayers = new nint[renderedPlayerCount];
        var renderedCompanions = new nint[renderedCompanionCount];

        var descriptorsByAddress = new Dictionary<nint, ActorDescriptor>(descriptors.Count);
        var descriptorsByOwnerEntity = new Dictionary<uint, List<ActorDescriptor>>();

        var ownedAddresses = new nint[ownedCount];
        var ownedMap = new Dictionary<nint, LightlessObjectKind>(ownedCount);

        var previousOwnedSlotsByOwner = Volatile.Read(ref _ownedSlotsByOwner);
        var ownedSlotsByOwner = new Dictionary<uint, OwnedSlotState>();
        var localOwnerEntityId = 0u;

        var playerIndex = 0;
        var ownedIndex = 0;
        var gposeIndex = 0;
        var renderedPlayerIndex = 0;
        var renderedCompanionIndex = 0;

        foreach (var descriptor in descriptors)
        {
            if (descriptor.ObjectKind == DalamudObjectKind.Pc)
            {
                if (descriptor.IsLocalPlayer)
                {
                    localOwnerEntityId = descriptor.OwnerEntityId;
                }

                playerDescriptors[playerIndex] = descriptor;
                playerAddresses[playerIndex] = descriptor.Address;
                playerIndex++;

                if (_renderedPlayers.ContainsKey(descriptor.Address))
                {
                    renderedPlayers[renderedPlayerIndex] = descriptor.Address;
                    renderedPlayerIndex++;
                }
            }

            if (descriptor.ObjectKind == DalamudObjectKind.Companion && _renderedCompanions.ContainsKey(descriptor.Address))
            {
                renderedCompanions[renderedCompanionIndex] = descriptor.Address;
                renderedCompanionIndex++;
            }

            if (descriptor.IsInGpose)
            {
                gposeDescriptors[gposeIndex] = descriptor;
                gposeAddresses[gposeIndex] = descriptor.Address;
                gposeIndex++;
            }

            descriptorsByAddress[descriptor.Address] = descriptor;
            bool hasOwner = ActorEntityIdUtils.IsValid(descriptor.OwnerEntityId);
            if (hasOwner)
            {
                if (!descriptorsByOwnerEntity.TryGetValue(descriptor.OwnerEntityId, out var ownerDescriptors))
                {
                    ownerDescriptors = [];
                    descriptorsByOwnerEntity[descriptor.OwnerEntityId] = ownerDescriptors;
                }

                ownerDescriptors.Add(descriptor);
            }

            if (descriptor.OwnedKind is not { } ownedKind)
                continue;

            ownedDescriptors[ownedIndex] = descriptor;
            ownedAddresses[ownedIndex] = descriptor.Address;
            ownedMap[descriptor.Address] = ownedKind;
            if (hasOwner)
            {
                var ownerOwnedSlots = ownedSlotsByOwner.GetValueOrDefault(descriptor.OwnerEntityId) ?? OwnedSlotState.Empty;
                if (IsBetterOwnedSlotCandidate(descriptor, ownerOwnedSlots.Get(ownedKind)))
                {
                    var ownerIdent = ResolveOwnerIdent(descriptor, ownedKind, ownerPlayerByEntityId, previousOwnedSlotsByOwner);
                    var slot = new OwnedSlotEntry(descriptor.Address, descriptor.OwnerEntityId, descriptor.ObjectIndex,
                        ownerIdent, descriptor.Lifetime, descriptor.IsInGpose, descriptor.ObjectKind);
                    ownedSlotsByOwner[descriptor.OwnerEntityId] = ownerOwnedSlots.With(ownedKind, slot);
                }
            }

            ownedIndex++;
        }

        var ownerEntityView = new Dictionary<uint, IReadOnlyList<ActorDescriptor>>(descriptorsByOwnerEntity.Count);
        foreach (var (ownerEntityId, ownerDescriptors) in descriptorsByOwnerEntity)
        {
            ownerEntityView[ownerEntityId] = ownerDescriptors.ToArray();
        }

        var nextOwnedSlotState = ActorEntityIdUtils.IsValid(localOwnerEntityId) && ownedSlotsByOwner.TryGetValue(localOwnerEntityId, out var localOwnedSlots)
            ? localOwnedSlots
            : OwnedSlotState.Empty;

        var ownedSnapshot = new OwnedObjectSnapshot(
            renderedPlayers,
            renderedCompanions,
            ownedAddresses,
            ownedMap,
            nextOwnedSlotState.MinionOrMount.Address);

        var nextActorGeneration = Snapshot.Generation + 1;
        var nextGposeGeneration = CurrentGposeSnapshot.Generation + 1;

        Volatile.Write(ref _ownedSlotState, nextOwnedSlotState);
        Volatile.Write(ref _ownedSlotsByOwner, ownedSlotsByOwner);
        Volatile.Write(ref _snapshot, new ActorSnapshot(
            playerDescriptors,
            ownedDescriptors,
            playerAddresses,
            descriptorsByAddress,
            ownerEntityView,
            ownedSnapshot,
            nextActorGeneration));
        Volatile.Write(ref _gposeSnapshot, new GposeSnapshot(gposeDescriptors, gposeAddresses, nextGposeGeneration));
        UpdateVisiblePlayersSnapshot(BuildVisiblePlayersByHash(playerDescriptors));
        PublishOwnedSlotChanges(previousOwnedSlotsByOwner, ownedSlotsByOwner);
    }

    private static bool IsBetterOwnedSlotCandidate(ActorDescriptor candidate, OwnedSlotEntry current)
    {
        if (current.Address == nint.Zero)
            return true;

        if (candidate.Address == current.Address)
            return false;

        var candidateIsGpose = candidate.IsInGpose;
        var currentIsGpose = current.IsInGpose;
        if (!candidateIsGpose && currentIsGpose)
            return true;
        if (candidateIsGpose && !currentIsGpose)
            return false;

        return candidate.ObjectIndex < current.ObjectIndex;
    }

    private static string? ResolveOwnerIdent(
        ActorDescriptor descriptor,
        LightlessObjectKind ownedKind,
        IReadOnlyDictionary<uint, ActorDescriptor> ownerPlayerByEntityId,
        IReadOnlyDictionary<uint, OwnedSlotState> previousOwnedSlotsByOwner)
    {
        if (!ActorEntityIdUtils.IsValid(descriptor.OwnerEntityId))
            return null;

        if (descriptor.OwnedKind == LightlessObjectKind.Player && !string.IsNullOrEmpty(descriptor.HashedContentId))
            return descriptor.HashedContentId;

        return ownerPlayerByEntityId.TryGetValue(descriptor.OwnerEntityId, out var ownerDescriptor)
            && !string.IsNullOrEmpty(ownerDescriptor.HashedContentId)
            ? ownerDescriptor.HashedContentId
            : ResolvePreviousOwnerIdent(descriptor, ownedKind, previousOwnedSlotsByOwner);
    }

    private static string? ResolvePreviousOwnerIdent(
        ActorDescriptor descriptor,
        LightlessObjectKind ownedKind,
        IReadOnlyDictionary<uint, OwnedSlotState> previousOwnedSlotsByOwner)
    {
        if (!previousOwnedSlotsByOwner.TryGetValue(descriptor.OwnerEntityId, out var previousSlots))
            return null;

        var previousSlot = previousSlots.Get(ownedKind);

        if (previousSlot.Address != descriptor.Address
            || previousSlot.ObjectIndex != descriptor.ObjectIndex
            || previousSlot.OwnerEntityId != descriptor.OwnerEntityId
            || !ReferenceEquals(previousSlot.Lifetime, descriptor.Lifetime)
            || string.IsNullOrEmpty(previousSlot.OwnerIdent))
        {
            return null;
        }

        return previousSlot.OwnerIdent;
    }

    private void PublishOwnedSlotChanges(IReadOnlyDictionary<uint, OwnedSlotState> previous, IReadOnlyDictionary<uint, OwnedSlotState> current)
    {
        var ownerIds = new HashSet<uint>(previous.Keys);
        ownerIds.UnionWith(current.Keys);

        foreach (var ownerEntityId in ownerIds)
        {
            var previousSlots = previous.TryGetValue(ownerEntityId, out var previousOwnedSlots)
                ? previousOwnedSlots
                : OwnedSlotState.Empty;
            var currentSlots = current.TryGetValue(ownerEntityId, out var currentOwnedSlots)
                ? currentOwnedSlots
                : OwnedSlotState.Empty;

            PublishOwnedSlotChange(LightlessObjectKind.Player, previousSlots.Player, currentSlots.Player);
            PublishOwnedSlotChange(LightlessObjectKind.MinionOrMount, previousSlots.MinionOrMount, currentSlots.MinionOrMount);
            PublishOwnedSlotChange(LightlessObjectKind.Pet, previousSlots.Pet, currentSlots.Pet);
            PublishOwnedSlotChange(LightlessObjectKind.Companion, previousSlots.Companion, currentSlots.Companion);
            PublishOwnedSlotChange(LightlessObjectKind.FashionAccessory, previousSlots.FashionAccessory, currentSlots.FashionAccessory);
        }
    }

    private void PublishOwnedSlotChange(LightlessObjectKind ownedKind, OwnedSlotEntry previous, OwnedSlotEntry current)
    {
        if (previous.Equals(current))
            return;

        var message = new OwnedObjectSlotChangedMessage(
            ownedKind,
            previous.Address,
            current.Address,
            previous.Address != nint.Zero ? previous.ObjectIndex : (ushort)0,
            current.Address != nint.Zero ? current.ObjectIndex : (ushort)0,
            previous.OwnerEntityId,
            current.OwnerEntityId, previous.OwnerIdent, current.OwnerIdent, previous.Lifetime, current.Lifetime);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        QueueTrackingWork(() => _mediator.Publish(message));
    }

    private void PublishAddressTracked(ActorDescriptor descriptor)
    {
        var message = new ActorAddressTrackedMessage(
            descriptor.Address,
            descriptor.ObjectIndex,
            descriptor.ObjectKind,
            descriptor.IsInGpose,
            descriptor.Name,
            descriptor.HashedContentId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        QueueTrackingWork(() => _mediator.Publish(message));
    }

    private void PublishAddressUntracked(ActorDescriptor descriptor)
    {
        var message = new ActorAddressUntrackedMessage(
            descriptor.Address,
            descriptor.ObjectIndex,
            descriptor.ObjectKind,
            descriptor.IsInGpose,
            descriptor.Name,
            descriptor.HashedContentId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        QueueTrackingWork(() => _mediator.Publish(message));
    }

    private void PublishAddressReplaced(ActorDescriptor oldDescriptor, ActorDescriptor newDescriptor)
    {
        var snapshotName = !string.IsNullOrEmpty(newDescriptor.Name) ? newDescriptor.Name : oldDescriptor.Name;
        var snapshotHashedCid = !string.IsNullOrEmpty(newDescriptor.HashedContentId)
            ? newDescriptor.HashedContentId
            : oldDescriptor.HashedContentId;

        var message = new ActorAddressReplacedMessage(
            oldDescriptor.Address,
            newDescriptor.Address,
            newDescriptor.ObjectIndex,
            newDescriptor.ObjectKind,
            newDescriptor.IsInGpose,
            snapshotName,
            snapshotHashedCid);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        QueueTrackingWork(() => _mediator.Publish(message));
    }

    private void PublishOwnedTracked(ActorDescriptor descriptor)
    {
        if (descriptor.OwnedKind is not { } ownedKind)
            return;

        var message = new OwnedObjectTrackedMessage(descriptor.Address, ownedKind, descriptor.OwnerEntityId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        QueueTrackingWork(() => _mediator.Publish(message));
    }

    private void PublishOwnedUntracked(ActorDescriptor descriptor)
    {
        if (descriptor.OwnedKind is not { } ownedKind)
            return;

        var message = new OwnedObjectUntrackedMessage(descriptor.Address, ownedKind, descriptor.OwnerEntityId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        QueueTrackingWork(() => _mediator.Publish(message));
    }

    private void DisposeHooks()
    {
        var hadHooks = _hooksActive
            || _onInitializeHook is not null
            || _onTerminateHook is not null
            || _onDestructorHook is not null
            || _onCompanionInitializeHook is not null
            || _onCompanionTerminateHook is not null
            || _onCompanionDestructorHook is not null;

        _onInitializeHook?.Disable();
        _onTerminateHook?.Disable();
        _onDestructorHook?.Disable();
        _onCompanionInitializeHook?.Disable();
        _onCompanionTerminateHook?.Disable();
        _onCompanionDestructorHook?.Disable();

        _onInitializeHook?.Dispose();
        _onTerminateHook?.Dispose();
        _onDestructorHook?.Dispose();
        _onCompanionInitializeHook?.Dispose();
        _onCompanionTerminateHook?.Dispose();
        _onCompanionDestructorHook?.Dispose();

        _onInitializeHook = null;
        _onTerminateHook = null;
        _onDestructorHook = null;
        _onCompanionInitializeHook = null;
        _onCompanionTerminateHook = null;
        _onCompanionDestructorHook = null;

        _hooksActive = false;

        if (hadHooks)
        {
            _logger.LogTrace("ActorObjectService hooks disabled.");
        }
    }

    private void QueueTrackingWork(Action action)
    {
        _ = RunTrackingWorkOnFrameworkThread(() =>
        {
            action();
            return true;
        }, false);
    }

    private Task<T> RunTrackingWorkOnFrameworkThread<T>(Func<T> action, T expiredResult,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long generation;
        lock (_trackingWorkLock)
        {
            if (_trackingStopped)
                return Task.FromResult(expiredResult);
            generation = _trackingGeneration;
        }

        T RunTrackingWork()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_framework.IsInFrameworkUpdateThread)
                return expiredResult;

            lock (_trackingWorkLock)
                return !_trackingStopped && generation == _trackingGeneration ? action() : expiredResult;
        }

        if (_framework.IsInFrameworkUpdateThread)
            return Task.FromResult(RunTrackingWork());

        return cancellationToken.CanBeCanceled
            ? _framework.RunOnTick(RunTrackingWork, cancellationToken: cancellationToken)
            : _framework.RunOnFrameworkThread(RunTrackingWork);
    }

    private void ClearTrackingState(bool stop = false)
    {
        lock (_trackingWorkLock)
        {
            _trackingGeneration++;
            _trackingStopped |= stop;
            _zoneTransitionActive = false;
            _pendingActorObservations.Clear();
            _trackedActors.Clear();
            _renderedPlayers.Clear();
            _renderedCompanions.Clear();

            Volatile.Write(ref _visiblePlayersByHash, new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase));
            Volatile.Write(ref _visibilityGeneration, 0);
            Volatile.Write(ref _ownedSlotState, OwnedSlotState.Empty);
            Volatile.Write(ref _ownedSlotsByOwner, new Dictionary<uint, OwnedSlotState>());
            Volatile.Write(ref _snapshot, ActorSnapshot.Empty);
            Volatile.Write(ref _gposeSnapshot, GposeSnapshot.Empty);
        }
    }

    internal void BeginZoneTransition()
    {
        lock (_trackingWorkLock)
        {
            _zoneTransitionActive = true;
            ++_trackingGeneration;
            _pendingActorObservations.Clear();
            _renderedPlayers.Clear();
            _renderedCompanions.Clear();
            ReconcileDescriptors([]);
        }

        _mediator.Publish(new ActorTrackingResetMessage());
    }

    internal void EndZoneTransition()
    {
        lock (_trackingWorkLock)
        {
            _zoneTransitionActive = false;
            ++_trackingGeneration;
            if (!_trackingStopped && _hooksActive && _clientState.IsLoggedIn)
                ReconcileObjectTable();
        }
    }

    private static bool IsTrackableDescriptor(ActorDescriptor descriptor)
        => descriptor.IsInGpose || descriptor.ObjectKind == DalamudObjectKind.Pc || descriptor.OwnedKind is not null;

    private static bool IsSupportedObjectKind(DalamudObjectKind objectKind)
        => objectKind is DalamudObjectKind.Pc
            or DalamudObjectKind.BattleNpc
            or DalamudObjectKind.EventNpc
            or DalamudObjectKind.Companion
            or DalamudObjectKind.Mount
            or DalamudObjectKind.Ornament;

    internal bool TryClassifyActor(ushort objectIndex, out bool isInGpose)
    {
        isInGpose = false;
        if (objectIndex < GposeIndexUtils.GposeCameraIndex)
            return true;

        if (!_clientState.IsGPosing)
            return false;

        isInGpose = GposeIndexUtils.IsGposePlayerIndex(objectIndex);
        return isInGpose;
    }

    internal void EndGposeTracking()
    {
        try
        {
            lock (_trackingWorkLock)
            {
                ++_trackingGeneration;
                foreach (var pending in _pendingActorObservations.Values)
                {
                    if (pending.ObjectIndex >= GposeIndexUtils.GposeCameraIndex)
                        _pendingActorObservations.TryRemove(new(pending.Address, pending));
                }

                var plan = new MutationPlan();
                foreach (var descriptor in _trackedActors.Values)
                {
                    if (descriptor.IsInGpose)
                        plan.Removed.Add(descriptor);
                }
                CommitMutation(plan);

                if (!_trackingStopped && _hooksActive)
                    ReconcileObjectTable();
            }
        }
        finally
        {
            _mediator.Publish(new GposeTrackingReconciledMessage());
        }
    }

    private unsafe bool TryGetGameObjectByAddress(nint address, out GameObject* gameObject)
    {
        gameObject = null;
        if (address == nint.Zero)
            return false;

        return Snapshot.ByAddress.TryGetValue(address, out var descriptor)
            && TryGetGameObjectByDescriptor(descriptor, out gameObject);
    }

    private Dictionary<string, ActorDescriptor> BuildVisiblePlayersByHash(IReadOnlyList<ActorDescriptor> players)
    {
        if (players.Count == 0)
            return new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase);

        var visible = new Dictionary<string, ActorDescriptor>(players.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < players.Count; i++)
        {
            var descriptor = players[i];
            if (descriptor.ObjectKind != DalamudObjectKind.Pc)
                continue;

            if (descriptor.IsInGpose && !_clientState.IsGPosing)
                continue;

            if (string.IsNullOrEmpty(descriptor.HashedContentId))
                continue;

            if (!visible.TryGetValue(descriptor.HashedContentId, out var existing)
                || IsBetterNameMatch(descriptor, existing))
            {
                visible[descriptor.HashedContentId] = descriptor;
            }
        }

        return visible;
    }

    private unsafe bool TryBuildTrackableDescriptor(GameObject* gameObject, DalamudObjectKind objectKind,
        out ActorDescriptor descriptor)
    {
        descriptor = default;

        if (!IsSupportedObjectKind(objectKind))
            return false;

        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ActorEntityIdUtils.Normalize(((Character*)localPlayerAddress)->EntityId) : 0;
        if (BuildDescriptor(gameObject, objectKind, localPlayerAddress, localEntityId) is not { } built)
            return false;

        if (!IsTrackableDescriptor(built))
            return false;

        descriptor = built;
        return true;
    }

    private unsafe ActorDescriptor? BuildDescriptor(GameObject* gameObject, DalamudObjectKind objectKind,
        nint localPlayerAddress, uint localEntityId)
    {
        if (gameObject == null)
            return null;

        var address = (nint)gameObject;
        var objectIndex = gameObject->ObjectIndex;
        if (!TryClassifyActor(objectIndex, out var isInGpose))
            return null;

        var name = gameObject->NameString ?? string.Empty;
        var isLocal = address == localPlayerAddress;
        var hashedCid = string.Empty;

        var (ownedKind, ownerEntityId) = DetermineOwnedKind(gameObject, address, objectKind, localPlayerAddress, localEntityId);
        if (objectKind == DalamudObjectKind.Pc && TryGetHashedCidFromPointerInternal(address, out var resolved))
        {
            hashedCid = resolved;
        }

        var minionOrMountIdentity = ResolveMinionOrMountIdentity(gameObject, objectKind, ownedKind, ownerEntityId,
            localPlayerAddress, localEntityId);

        return new ActorDescriptor(name, hashedCid, address, objectIndex, isLocal, isInGpose, objectKind, ownedKind,
            ownerEntityId, minionOrMountIdentity, gameObject->GetGameObjectId().Id,
            HomeWorldId: objectKind == DalamudObjectKind.Pc ? ((Character*)gameObject)->HomeWorld : (ushort)0);
    }

    private static unsafe MinionOrMountIdentity? ResolveMinionOrMountIdentity(GameObject* gameObject,
        DalamudObjectKind objectKind, LightlessObjectKind? ownedKind, uint ownerEntityId, nint localPlayerAddress,
        uint localEntityId)
    {
        if (gameObject == null ||
            ownedKind != LightlessObjectKind.MinionOrMount ||
            !ActorEntityIdUtils.IsValid(localEntityId) ||
            ownerEntityId != localEntityId)
        {
            return null;
        }

        var dataId = objectKind switch
        {
            DalamudObjectKind.Companion => gameObject->BaseId,
            // Penumbra identifies a mount by its owner's active mount, not by the mount object's BaseId.
            DalamudObjectKind.Mount when localPlayerAddress != nint.Zero => ((Character*)localPlayerAddress)->Mount.MountId,
            _ => 0u
        };

        return dataId == 0 ? null : new MinionOrMountIdentity(objectKind, dataId);
    }

    private static unsafe (LightlessObjectKind? OwnedKind, uint OwnerEntityId) DetermineOwnedKind(
        GameObject* gameObject,
        nint address,
        DalamudObjectKind objectKind,
        nint localPlayerAddress,
        uint localEntityId)
    {
        if (gameObject == null)
            return (null, 0);

        if (objectKind == DalamudObjectKind.Pc)
        {
            var entityId = ActorEntityIdUtils.Normalize(((Character*)gameObject)->EntityId);
            return (LightlessObjectKind.Player, entityId);
        }

        if (PairOwnedObjectTrackingRules.TryResolveLocalOwnedObjectKind(gameObject, address, objectKind, localPlayerAddress, out var ownedKind))
        {
            var ownerId = objectKind is DalamudObjectKind.Mount or DalamudObjectKind.Companion or DalamudObjectKind.Ornament
                ? ActorEntityIdUtils.ResolveMinionOrMountOwnerId((Character*)gameObject)
                : ActorEntityIdUtils.ResolveOwnerId(gameObject);
            var resolvedOwner = ActorEntityIdUtils.IsValid(ownerId) ? ownerId : localEntityId;
            return ActorEntityIdUtils.IsValid(resolvedOwner) ? (ownedKind, resolvedOwner) : (null, 0);
        }

        if (objectKind is DalamudObjectKind.Mount or DalamudObjectKind.Companion)
        {
            var ownerId = ActorEntityIdUtils.ResolveMinionOrMountOwnerId((Character*)gameObject);
            return ActorEntityIdUtils.IsValid(ownerId) ? (LightlessObjectKind.MinionOrMount, ownerId) : (null, 0);
        }

        if (objectKind == DalamudObjectKind.Ornament)
        {
            var ownerId = ActorEntityIdUtils.ResolveMinionOrMountOwnerId((Character*)gameObject);
            return ActorEntityIdUtils.IsValid(ownerId) ? (LightlessObjectKind.FashionAccessory, ownerId) : (null, 0);
        }

        if (objectKind == DalamudObjectKind.BattleNpc)
        {
            var ownerId = ActorEntityIdUtils.ResolveOwnerId(gameObject);
            if (!ActorEntityIdUtils.IsValid(ownerId))
                return (null, 0);

            var subKind = gameObject->BattleNpcSubKind;
            if (subKind == BattleNpcSubKind.Pet)
                return (LightlessObjectKind.Pet, ownerId);
            if (subKind == BattleNpcSubKind.Buddy)
                return (LightlessObjectKind.Companion, ownerId);
        }

        return (null, 0);
    }

    private static unsafe nint GetLocalPlayerAddress()
    {
        if (!NativeGameObjectUtils.TryGetLocalPlayer(out var localPlayer))
            return nint.Zero;

        return (nint)localPlayer;
    }

    private unsafe bool TryGetGameObjectByDescriptor(ActorDescriptor descriptor, out GameObject* gameObject)
    {
        gameObject = null;
        if (descriptor.Address == nint.Zero || descriptor.IsInGpose && !_clientState.IsGPosing)
            return false;

        if (!NativeGameObjectUtils.TryGetGameObjectByIndex(descriptor.ObjectIndex, descriptor.Address, out var candidate)
            || (DalamudObjectKind)candidate->ObjectKind != descriptor.ObjectKind
            || candidate->GetGameObjectId().Id != descriptor.GameObjectId)
            return false;

        gameObject = candidate;
        return true;
    }

    private unsafe bool TryFindLiveGameObjectByAddress(nint address, out GameObject* gameObject)
    {
        gameObject = null;
        if (address == nint.Zero)
            return false;

        if (Snapshot.ByAddress.TryGetValue(address, out var descriptor))
        {
            if (descriptor.IsInGpose && !_clientState.IsGPosing)
                return false;

            return NativeGameObjectUtils.TryGetGameObjectByIndex(descriptor.ObjectIndex, address, out gameObject);
        }

        return NativeGameObjectUtils.TryGetLiveGameObjectByAddress(address, _isWine, out gameObject);
    }

    private static bool ShouldPublishUntrack(ActorDescriptor existing, ActorDescriptor updated)
    {
        if (existing.ObjectKind == DalamudObjectKind.Pc)
        {
            if (updated.ObjectKind != DalamudObjectKind.Pc)
                return true;

            if (!string.IsNullOrEmpty(existing.HashedContentId)
                && (string.IsNullOrEmpty(updated.HashedContentId)
                    || !string.Equals(existing.HashedContentId, updated.HashedContentId, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        if (existing.OwnedKind.HasValue)
        {
            if (!updated.OwnedKind.HasValue)
                return true;

            if (existing.OwnedKind.Value != updated.OwnedKind.Value)
                return true;

            if (existing.OwnerEntityId != updated.OwnerEntityId)
                return true;
        }

        return false;
    }

    private static bool IsBetterNameMatch(ActorDescriptor candidate, ActorDescriptor current)
    {
        if (!candidate.IsInGpose && current.IsInGpose)
            return true;
        if (candidate.IsInGpose && !current.IsInGpose)
            return false;

        return candidate.ObjectIndex < current.ObjectIndex;
    }

    private static unsafe bool TryGetHashedCidFromPointerInternal(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (address == nint.Zero)
            return false;

        var chara = (BattleChara*)address;
        var contentId = chara->Character.ContentId;
        if (contentId == 0)
            return false;

        hashedCid = contentId.ToString().GetHash256();
        return true;
    }

    private unsafe bool TryGetHashedCidFromAddressInternal(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (!TryGetLiveActor(address, out var gameObject))
            return false;

        if ((DalamudObjectKind)gameObject->ObjectKind != DalamudObjectKind.Pc)
            return false;

        return TryGetHashedCidFromPointerInternal((nint)gameObject, out hashedCid);
    }

    private unsafe bool TryGetObjectRuntimeStateInternal(nint address, out ObjectRuntimeState state)
    {
        state = default;
        if (address == nint.Zero)
            return false;

        if (!CanAccessNativeActors || !TryGetGameObjectByAddress(address, out var gameObject))
            return false;

        state = ReadObjectRuntimeState(gameObject);
        return true;
    }

    [SuppressMessage("Code Smell", "S6640", Justification = "Copies draw state from an actor already validated on the framework thread.")]
    private unsafe ObjectRuntimeState ReadObjectRuntimeState(GameObject* gameObject)
    {
        return new ObjectRuntimeState((nint)gameObject, gameObject->ObjectIndex, NativeGameObjectUtils.GetDrawCondition(gameObject, _isWine))
        {
            DrawObjectAddress = (nint)gameObject->DrawObject,
        };
    }

    private void ExecuteOriginal(Action action, string errorMessage)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, errorMessage);
        }
    }

    [StructLayout(LayoutKind.Auto)]

    private sealed class MutationPlan
    {
        public List<ActorDescriptor> Removed { get; } = new();
        public List<(ActorDescriptor OldDescriptor, ActorDescriptor NewDescriptor)> Changed { get; } = new();
        public List<ActorDescriptor> Added { get; } = new();
        public List<(ActorDescriptor OldDescriptor, ActorDescriptor NewDescriptor)> Replacements { get; } = new();

        public bool IsEmpty
            => Removed.Count == 0
                && Changed.Count == 0
                && Added.Count == 0
                && Replacements.Count == 0;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct OwnedSlotEntry(
        nint Address,
        uint OwnerEntityId,
        ushort ObjectIndex,
        string? OwnerIdent,
        ActorLifetimeHandle? Lifetime,
        bool IsInGpose = false,
        DalamudObjectKind ObjectKind = DalamudObjectKind.None)
    {
        public static OwnedSlotEntry Empty => new(nint.Zero, 0, ushort.MaxValue, null, null);
    }

    private sealed record OwnedSlotState(
        OwnedSlotEntry Player,
        OwnedSlotEntry MinionOrMount,
        OwnedSlotEntry Pet,
        OwnedSlotEntry Companion,
        OwnedSlotEntry FashionAccessory)
    {
        public static OwnedSlotState Empty { get; } = new(
            OwnedSlotEntry.Empty,
            OwnedSlotEntry.Empty,
            OwnedSlotEntry.Empty,
            OwnedSlotEntry.Empty,
            OwnedSlotEntry.Empty);

        public OwnedSlotEntry Get(LightlessObjectKind kind) => kind switch
        {
            LightlessObjectKind.Player => Player,
            LightlessObjectKind.Pet => Pet,
            LightlessObjectKind.MinionOrMount => MinionOrMount,
            LightlessObjectKind.Companion => Companion,
            LightlessObjectKind.FashionAccessory => FashionAccessory,
            _ => OwnedSlotEntry.Empty,
        };

        public OwnedSlotState With(LightlessObjectKind kind, OwnedSlotEntry slot) => kind switch
        {
            LightlessObjectKind.Player => this with { Player = slot },
            LightlessObjectKind.Pet => this with { Pet = slot },
            LightlessObjectKind.MinionOrMount => this with { MinionOrMount = slot },
            LightlessObjectKind.Companion => this with { Companion = slot },
            LightlessObjectKind.FashionAccessory => this with { FashionAccessory = slot },
            _ => this,
        };
    }

    private sealed record OwnedObjectSnapshot(
        IReadOnlyList<nint> RenderedPlayers,
        IReadOnlyList<nint> RenderedCompanions,
        IReadOnlyList<nint> OwnedAddresses,
        IReadOnlyDictionary<nint, LightlessObjectKind> Map,
        nint LocalMinionOrMount)
    {
        public static OwnedObjectSnapshot Empty { get; } = new(
            Array.Empty<nint>(),
            Array.Empty<nint>(),
            Array.Empty<nint>(),
            new Dictionary<nint, LightlessObjectKind>(),
            nint.Zero);
    }

    private sealed record ActorSnapshot(
        IReadOnlyList<ActorDescriptor> PlayerDescriptors,
        IReadOnlyList<ActorDescriptor> OwnedDescriptors,
        IReadOnlyList<nint> PlayerAddresses,
        IReadOnlyDictionary<nint, ActorDescriptor> ByAddress,
        IReadOnlyDictionary<uint, IReadOnlyList<ActorDescriptor>> ByOwnerEntityId,
        OwnedObjectSnapshot OwnedObjects,
        int Generation)
    {
        public static ActorSnapshot Empty { get; } = new(
            Array.Empty<ActorDescriptor>(),
            Array.Empty<ActorDescriptor>(),
            Array.Empty<nint>(),
            new Dictionary<nint, ActorDescriptor>(),
            new Dictionary<uint, IReadOnlyList<ActorDescriptor>>(),
            OwnedObjectSnapshot.Empty,
            0);
    }

    private sealed record GposeSnapshot(
        IReadOnlyList<ActorDescriptor> GposeDescriptors,
        IReadOnlyList<nint> GposeAddresses,
        int Generation)
    {
        public static GposeSnapshot Empty { get; } = new(
            Array.Empty<ActorDescriptor>(),
            Array.Empty<nint>(),
            0);
    }
}
