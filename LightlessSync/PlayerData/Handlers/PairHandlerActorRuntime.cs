using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    internal void RouteDrawObjectLinked(ActorObjectService.ActorDescriptor descriptor)
    {
        if (_dalamudUtil.IsZoning || !_actorObjectService.DrawHooksActive ||
            descriptor.Address == nint.Zero ||
            string.IsNullOrEmpty(descriptor.HashedContentId) ||
            !IsIdentHash(descriptor.HashedContentId))
        {
            return;
        }

        MarkActorRendered();
        InvalidateTriangles();
        if (!HandleActorTracked(descriptor, trustedHashedCid: descriptor.HashedContentId))
        {
            return;
        }

        // ActorObjectService may process this draw-link later. The link already
        // proves that the retained handler is visible, so reopen it and replay now.
        if (!IsVisible &&
            !IsPauseBlockingRuntimeWork() &&
            CurrentGameObjectHandler is { Address: not 0 } handler &&
            handler.Address == descriptor.Address)
        {
            HandleVisibilityGain();
        }
    }

    internal void RouteActorAddressTracked(ActorAddressTrackedMessage msg)
    {
        if (msg.Address == nint.Zero || msg.ObjectKind != DalamudObjectKind.Pc || string.IsNullOrEmpty(Ident))
        {
            return;
        }

        if (!_actorObjectService.TryGetTrackedDescriptor(msg.Address, out var descriptor))
        {
            return;
        }

        var hashedCid = !string.IsNullOrEmpty(msg.HashedContentId) ? msg.HashedContentId : descriptor.HashedContentId;
        if (string.IsNullOrEmpty(hashedCid) && !TryResolveDescriptorHashFromAddressLive(descriptor, out hashedCid))
        {
            return;
        }

        if (!IsIdentHash(hashedCid))
        {
            if (_currentTrackedAddress == msg.Address || _lastKnownAddress == msg.Address)
            {
                HandleVisibilityLoss(cancellationReason: "hash mismatch");
            }

            return;
        }

        _ = HandleActorTracked(descriptor, trustedHashedCid: hashedCid);
    }

    internal void RouteActorAddressUntracked(ActorAddressUntrackedMessage msg)
    {
        if (msg.Address == nint.Zero ||
            msg.ObjectKind != DalamudObjectKind.Pc ||
            (_currentTrackedAddress != msg.Address && _lastKnownAddress != msg.Address &&
             !_visibleReplacement.MatchesPending(msg.Address)))
        {
            return;
        }

        if (!string.IsNullOrEmpty(msg.HashedContentId) && !IsIdentHash(msg.HashedContentId))
        {
            return;
        }

        HandleVisibilityLoss(cancellationReason: $"tracked address untracked ({msg.Name} idx={msg.ObjectIndex})");
    }

    internal void RouteActorAddressReplaced(ActorAddressReplacedMessage msg)
    {
        if (IsHandlerDisposing() ||
            msg.OldAddress == nint.Zero ||
            msg.NewAddress == nint.Zero ||
            msg.OldAddress == msg.NewAddress ||
            msg.ObjectKind != DalamudObjectKind.Pc ||
            (_currentTrackedAddress != msg.OldAddress && _lastKnownAddress != msg.OldAddress &&
             !_visibleReplacement.MatchesPending(msg.OldAddress)))
        {
            return;
        }

        if (!string.IsNullOrEmpty(msg.HashedContentId) && !IsIdentHash(msg.HashedContentId))
        {
            return;
        }

        if (!_actorObjectService.TryGetTrackedDescriptor(msg.NewAddress, out var replacement) &&
            !TryResolveActorDescriptorByHash(out replacement))
        {
            return;
        }

        if (replacement.Address == nint.Zero || replacement.Address == msg.OldAddress)
        {
            return;
        }

        var trustedHash = !string.IsNullOrEmpty(msg.HashedContentId)
            ? msg.HashedContentId
            : replacement.HashedContentId;
        if (string.IsNullOrEmpty(trustedHash) && !TryResolveDescriptorHashFromAddressLive(replacement, out trustedHash))
        {
            return;
        }

        if (!IsIdentHash(trustedHash))
        {
            return;
        }

        if (_visibleReplacement.IsRunning || IsVisible)
        {
            _visibleReplacement.RequestReplacement(replacement.Address);
            return;
        }

        _ = BindTrackedPlayerReplacement(replacement, trustedHash);
    }

    private async Task<bool> CleanupVisibleReplacementAsync(CancellationToken token)
    {
        RefreshOwnedObjectParentState();
        CancelLivePlayerApply();
        PairTarget? oldTarget = TryCapturePlayerCleanupTarget(out var captured) ? captured : null;
        if (oldTarget is { } old)
            _effectReceipts.AbandonAddressScopedTarget(old.Lease);

        var report = await RevertToRestoredAsync(Guid.NewGuid(), "tracked actor address replaced", token, oldTarget)
            .ConfigureAwait(false);
        if (report is not { RequiresRetry: false })
            return false;

        if (oldTarget is { } retired)
            RetirePlayerRealizationTarget(retired.Lease);

        return true;
    }

    private Task DispatchVisibleReplacementAsync(Action action, CancellationToken token)
    {
        return _dalamudUtil.RunOnFrameworkThread(action, token);
    }

    private bool BindLatestPlayerReplacement()
    {
        return !IsHandlerDisposing() &&
               TryResolveActorDescriptorByHash(out var latest) &&
               BindTrackedPlayerReplacement(latest, Ident);
    }

    private void CompleteVisibleReplacement(bool bound)
    {
        if (IsHandlerDisposing())
            return;

        if (!bound)
            HandleVisibilityLoss("visible replacement did not bind");
        else if (IsVisible && !IsPauseBlockingRuntimeWork())
            RequestCurrentVisibleTargetReplay();
    }

    private bool BindTrackedPlayerReplacement(ActorObjectService.ActorDescriptor replacement, string trustedHash)
    {
        return HandleActorTracked(replacement, true, trustedHash) &&
               CurrentGameObjectHandler is { } handler &&
               EnsurePlayerRealizationTarget(handler);
    }

    private void TryAdoptLastKnownAddress()
    {
        if (!_pendingLastKnownAdopt)
            return;

        _pendingLastKnownAdopt = false;
        if (IsVisible || IsPauseBlockingRuntimeWork())
            return;

        if (_lastKnownAddress == nint.Zero)
            return;

        if (!_actorObjectService.TryGetTrackedDescriptor(_lastKnownAddress, out var descriptor))
            return;

        if (TryResolveDescriptorHashFromAddressLive(descriptor, out var hashedCid) && IsIdentHash(hashedCid))
        {
            _ = HandleActorTracked(descriptor);
        }
    }

    private bool HandleActorTracked(
        ActorObjectService.ActorDescriptor descriptor, bool allowVisibleRebind = false, string? trustedHashedCid = null)
    {
        if (IsHandlerDisposing() || _dalamudUtil.IsZoning || descriptor.Address == nint.Zero)
            return false;

        var hashedCid = trustedHashedCid ?? string.Empty;
        var trustTrackedDescriptor = !string.IsNullOrEmpty(hashedCid);
        if (!trustTrackedDescriptor && !TryResolveDescriptorHashFromAddressLive(descriptor, out hashedCid))
        {
            return false;
        }

        if (!IsIdentHash(hashedCid))
        {
            return false;
        }

        if (!allowVisibleRebind && _visibleReplacement.IsRunning)
        {
            if (!IsVisible || descriptor.Address != _currentTrackedAddress)
                _visibleReplacement.RequestReplacement(descriptor.Address);
            return false;
        }

        if (!allowVisibleRebind
            && _actorObjectService.HooksActive
            && IsVisible &&
            _currentTrackedAddress != nint.Zero &&
            _currentTrackedAddress != descriptor.Address)
        {
            return false;
        }

        UpdateLastKnownActor(descriptor);
        UpdateResolvedPlayerName(descriptor.Name);
        InitializeFromTrackedDescriptor(descriptor, trustTrackedDescriptor);
        return _currentTrackedAddress == descriptor.Address;
    }

    public PairVisibilityDebugInfo GetVisibilityDebugInfo()
    {
        var handlerAddress = CurrentGameObjectHandler?.Address ?? nint.Zero;
        var currentTracked = _currentTrackedAddress;
        var lastKnown = _lastKnownAddress;
        var lastKnownName = _lastKnownName;
        var hooksActive = _actorObjectService.HooksActive;
        var trackedByHash = nint.Zero;
        if (!string.IsNullOrEmpty(Ident) && _actorObjectService.TryGetTrackedActorByHash(Ident, out var byHash))
        {
            trackedByHash = byHash.Address;
        }

        var isTracked = false;
        string? resolvedHash = null;
        if (handlerAddress != nint.Zero && _actorObjectService.TryGetTrackedDescriptor(handlerAddress, out var tracked))
        {
            isTracked = true;
            if (TryResolveDescriptorHashFromAddress(tracked, out var resolved))
                resolvedHash = resolved;
        }

        return new PairVisibilityDebugInfo(
            hooksActive,
            handlerAddress,
            currentTracked,
            lastKnown,
            lastKnownName,
            isTracked,
            trackedByHash, resolvedHash, LastVisibilityLossReason, LastVisibilityLossAt);
    }

    internal void RouteOwnedObjectSlotChanged(OwnedObjectSlotChangedMessage msg)
    {
        RefreshOwnedObjectParentState();
        _ownedObjectSyncCoordinator.HandleOwnedSlotChanged(msg);
        if (msg.OwnedKind == ObjectKind.MinionOrMount
            && msg.CurrentAddress != nint.Zero &&
            PlayerCharacterId == msg.CurrentOwnerEntityId &&
            _inboundFilterPolicy.RequiresMinionOrMountReevaluation)
        {
            ApplyLastReceivedData();
        }
    }

    private bool TryResolveActorOnDemand()
    {
        // prefer hash lookups and known tracked addresses before visibility loss
        if (IsPauseBlockingRuntimeWork())
            return false;

        if (_actorObjectService.HooksActive)
            return false;

        if (string.IsNullOrEmpty(Ident))
            return false;

        if (TryResolveActorDescriptorByHash(out var descriptor) || TryResolveActorDescriptorByKnownAddress(out descriptor))
        {
            if (IsVisible && _currentTrackedAddress == descriptor.Address)
            {
                return true;
            }

            return HandleActorTracked(descriptor);
        }

        return false;
    }

    private void TryBootstrapActorBindingForOnlineInit()
    {
        if (IsHandlerDisposing() || IsPauseBlockingRuntimeWork())
            return;

        if (_actorObjectService.HooksActive)
        {
            _ = TryBootstrapFromTrackerSnapshot();
            return;
        }

        TryAdoptLastKnownAddress();
        _ = TryResolveActorOnDemand();
    }

    private bool TryBootstrapFromTrackerSnapshot()
    {
        if (IsPauseBlockingRuntimeWork() || string.IsNullOrEmpty(Ident))
            return false;

        if (!_actorObjectService.TryGetTrackedActorByHash(Ident, out var descriptor))
        {
            return false;
        }

        if (!IsUsablePlayerDescriptor(descriptor))
            return false;

        if (_actorObjectService.DrawHooksActive && !_actorObjectService.HasRenderedPlayerAddress(descriptor.Address))
        {
            return false;
        }

        return HandleActorTracked(descriptor, trustedHashedCid: Ident);
    }

    private bool HasTrackedActorCandidate()
    {
        // keep lightweight candidate checks to avoid marking handler invalid
        if (string.IsNullOrEmpty(Ident))
            return false;

        if (TryResolveActorDescriptorByHash(out var descriptor) || TryResolveActorDescriptorByKnownAddress(out descriptor))
        {
            UpdateLastKnownActor(descriptor);
            return true;
        }

        return _currentTrackedAddress != nint.Zero || _lastKnownAddress != nint.Zero;
    }

    private nint GetValidatedActorAddress()
    {
        // validate cached tracked address against hash and fall back to hash lookups
        var address = _currentTrackedAddress;
        if (address == nint.Zero)
        {
            if (TryResolveActorDescriptorByHash(out var byHash))
            {
                UpdateLastKnownActor(byHash);
                return byHash.Address;
            }

            LogActorAddressValidationFailure("no current tracked address", address);
            return nint.Zero;
        }

        if (_actorObjectService.HooksActive && _actorObjectService.TryGetTrackedDescriptor(address, out var descriptor))
        {
            if (TryResolveDescriptorHashFromAddressLive(descriptor, out var hash))
            {
                if (IsIdentHash(hash))
                {
                    UpdateResolvedPlayerName(descriptor.Name);
                    return address;
                }

                LogActorAddressValidationFailure("tracked address hash mismatch", address);
            }
            else
            {
                LogActorAddressValidationFailure("tracked address hash unavailable", address);
            }
        }

        if (TryResolveActorDescriptorByHash(out var trackedByHash))
        {
            if (TryResolveDescriptorHashFromAddressLive(trackedByHash, out var trackedByHashLive) &&
                IsIdentHash(trackedByHashLive))
            {
                UpdateLastKnownActor(trackedByHash);
                UpdateResolvedPlayerName(trackedByHash.Name);
                return trackedByHash.Address;
            }

            LogActorAddressValidationFailure("tracked-by-hash live validation failed", trackedByHash.Address);
        }

        if (_dalamudUtil.TryGetHashedCIDFromAddress(address, out var resolvedHash))
        {
            if (IsIdentHash(resolvedHash))
            {
                return address;
            }

            LogActorAddressValidationFailure("live hash mismatch", address);
            return nint.Zero;
        }

        LogActorAddressValidationFailure("hash lookup unavailable", address);
        return nint.Zero;
    }

    private bool TryResolveActorDescriptorByHash(out ActorObjectService.ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(Ident))
        {
            return false;
        }

        return _actorObjectService.TryGetTrackedActorByHash(Ident, out descriptor);
    }

    private bool TryResolveActorDescriptorByKnownAddress(out ActorObjectService.ActorDescriptor descriptor)
    {
        var handlerAddress = CurrentGameObjectHandler?.Address ?? nint.Zero;
        if (TryResolveActorDescriptorForAddress(handlerAddress, out descriptor))
        {
            return true;
        }

        if (_currentTrackedAddress != handlerAddress &&
            TryResolveActorDescriptorForAddress(_currentTrackedAddress, out descriptor))
        {
            return true;
        }

        if (_lastKnownAddress != handlerAddress &&
            _lastKnownAddress != _currentTrackedAddress &&
            TryResolveActorDescriptorForAddress(_lastKnownAddress, out descriptor))
        {
            return true;
        }

        descriptor = default;
        return false;
    }

    private bool TryResolveActorDescriptorForAddress(nint address, out ActorObjectService.ActorDescriptor descriptor)
    {
        descriptor = default;
        if (address == nint.Zero)
        {
            return false;
        }

        if (!_actorObjectService.TryGetTrackedDescriptor(address, out descriptor))
        {
            return false;
        }

        if (!IsUsablePlayerDescriptor(descriptor))
        {
            return false;
        }

        if (!TryResolveDescriptorHashFromAddressLive(descriptor, out var resolvedHash) || !IsIdentHash(resolvedHash))
        {
            return false;
        }

        return true;
    }

    private void LogActorAddressValidationFailure(string reason, nint candidateAddress)
    {
        if (!Logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        Logger.LogDebug(
            "{handler}: actor address validation failed ({reason}) current=0x{current:X} last=0x{last:X} candidate=0x{candidate:X}",
            GetLogIdentifier(),
            reason,
            (long)_currentTrackedAddress, (long)_lastKnownAddress, (long)candidateAddress);
    }

    private void InitializeFromTrackedDescriptor(ActorObjectService.ActorDescriptor descriptor,
        bool trustTrackedDescriptor = false)
    {
        var resolvedDescriptor = descriptor;
        if (!trustTrackedDescriptor &&
            !TryResolveActorDescriptorForAddress(descriptor.Address, out resolvedDescriptor) &&
            !TryResolveActorDescriptorByHash(out resolvedDescriptor))
        {
            return;
        }

        if (!IsUsablePlayerDescriptor(resolvedDescriptor))
        {
            return;
        }

        if (string.IsNullOrEmpty(PlayerName) ||
            CurrentGameObjectHandler is null ||
            CurrentGameObjectHandler.Address == nint.Zero ||
            CurrentGameObjectHandler.Address != resolvedDescriptor.Address)
        {
            Logger.LogDebug("Actor tracked for {handler}, initializing from hook", GetLogIdentifier());
            Initialize(resolvedDescriptor.Name, resolvedDescriptor.Address);
            Mediator.Publish(new EventMessage(new Event(PlayerName, _pair.UserData, nameof(PairHandler),
                EventSeverity.Informational, $"Initializing User For Character {resolvedDescriptor.Name}")));
        }

        TryHandleVisibilityUpdate();
        if (!IsVisible &&
            !IsPauseBlockingRuntimeWork() &&
            CurrentGameObjectHandler is not null &&
            CurrentGameObjectHandler.Address != nint.Zero &&
            (!_actorObjectService.DrawHooksActive ||
             _actorObjectService.HasRenderedPlayerAddress(resolvedDescriptor.Address)))
        {
            HandleVisibilityGain();
        }
    }

    private bool TryConstructHandlerFromTracking()
    {
        // first refresh existing handler, then construct from tracked actor only when hash validation succeeds
        if (CurrentGameObjectHandler is not null)
        {
            if (PlayerCharacter == IntPtr.Zero)
            {
                CurrentGameObjectHandler.Refresh();
            }

            if (PlayerCharacter != IntPtr.Zero)
            {
                return true;
            }
        }

        if (string.IsNullOrEmpty(Ident))
            return false;

        if (!TryResolveActorDescriptorByHash(out var descriptor) && !TryResolveActorDescriptorByKnownAddress(out descriptor))
            return false;

        UpdateLastKnownActor(descriptor);
        if (CurrentGameObjectHandler is not null)
        {
            CurrentGameObjectHandler.Refresh();
            return PlayerCharacter != IntPtr.Zero;
        }

        Logger.LogDebug("Constructing handler for {handler} from tracked actor addr=0x{addr:X}", GetLogIdentifier(),
            descriptor.Address);
        Initialize(descriptor.Name, descriptor.Address);

        return CurrentGameObjectHandler is not null && PlayerCharacter != IntPtr.Zero;
    }

    private bool TryResolveDescriptorHashFromAddress(ActorObjectService.ActorDescriptor descriptor, out string hashedCid)
    {
        if (TryResolveDescriptorHashFromAddressLive(descriptor, out hashedCid))
        {
            return true;
        }

        if (!IsUsablePlayerDescriptor(descriptor))
        {
            return false;
        }

        if (_actorObjectService.TryGetHashedCidFromAddressSnapshot(descriptor.Address, out var resolved) &&
            !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        hashedCid = descriptor.HashedContentId ?? string.Empty;
        return !string.IsNullOrEmpty(hashedCid);
    }

    private bool TryResolveDescriptorHashFromAddressLive(ActorObjectService.ActorDescriptor descriptor, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (!IsUsablePlayerDescriptor(descriptor) ||
            !_dalamudUtil.TryGetHashedCIDFromAddress(descriptor.Address, out var resolved) ||
            string.IsNullOrEmpty(resolved))
        {
            return false;
        }

        hashedCid = resolved;
        return true;
    }

    private static bool IsUsablePlayerDescriptor(ActorObjectService.ActorDescriptor descriptor)
    {
        return descriptor.ObjectKind == DalamudObjectKind.Pc && descriptor.Address != nint.Zero;
    }

    private void UpdateLastKnownActor(ActorObjectService.ActorDescriptor descriptor)
    {
        _currentTrackedAddress = descriptor.Address;
        _lastKnownAddress = descriptor.Address;
        LastKnownObjectIndex = descriptor.ObjectIndex;
        if (!string.IsNullOrEmpty(descriptor.Name))
        {
            _lastKnownName = descriptor.Name;
        }
    }

    private void UpdateResolvedPlayerName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || string.Equals(PlayerName, name, StringComparison.Ordinal))
        {
            return;
        }

        PlayerName = name;
        Mediator.Publish(new RefreshUiMessage(_pair.UserData.UID));
    }

    private void UpdateLastKnownActor(nint address, string? name)
    {
        if (address != nint.Zero)
        {
            _currentTrackedAddress = address;
            _lastKnownAddress = address;
        }

        if (!string.IsNullOrEmpty(name))
        {
            _lastKnownName = name;
        }
    }
}
