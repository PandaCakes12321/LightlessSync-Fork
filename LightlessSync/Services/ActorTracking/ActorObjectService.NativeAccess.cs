using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.Utils;
using System.Diagnostics.CodeAnalysis;
using LightlessObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.Services.ActorTracking;

public sealed partial class ActorObjectService
{
    public bool IsCurrentLifetime(ActorDescriptor descriptor)
        => descriptor.Lifetime is not null
            && TryGetTrackedDescriptor(descriptor.Address, out var current)
            && ReferenceEquals(current.Lifetime, descriptor.Lifetime)
            && current.ObjectIndex == descriptor.ObjectIndex;

    internal unsafe bool TryGetLiveActor(ActorDescriptor descriptor, out GameObject* actor)
    {
        actor = null;
        return CanAccessNativeActors && IsCurrentLifetime(descriptor)
            && TryGetGameObjectByDescriptor(descriptor, out actor);
    }

    [SuppressMessage("Code Smell", "S6640", Justification = "Reads the game object manager and the validated actor within the framework callback.")]
    internal unsafe bool TryReadRedrawRuntimeState(ActorDescriptor descriptor, out ObjectRuntimeState? state)
    {
        state = null;
        if (!CanAccessNativeActors || GameObjectManager.Instance() == null)
            return false;

        if (TryGetGameObjectByDescriptor(descriptor, out var actor))
            state = ReadObjectRuntimeState(actor);
        return true;
    }

    [SuppressMessage("Code Smell", "S6640", Justification = "Reads ownership from the validated actor within the framework callback.")]
    internal unsafe bool CanRequestOwnedCleanupRedraw(ActorDescriptor target)
    {
        if (_zoneTransitionActive || target.OwnedKind is null or LightlessObjectKind.Player || !ActorEntityIdUtils.IsValid(target.OwnerEntityId)
            || !TryGetLiveActor(target, out var actor))
            return false;

        if (_pendingActorObservations.TryGetValue(target.Address, out var pending) && pending.ObjectIndex == target.ObjectIndex
            && !ReferenceEquals(target.Lifetime, pending.Lifetime))
            return false;

        return TryBuildTrackableDescriptor(actor, target.ObjectKind, out var current)
            && current.IsInGpose == target.IsInGpose && HasSameNativeIdentity(target, current);
    }

    internal unsafe bool TryGetLiveActor(nint address, out GameObject* actor)
    {
        actor = null;
        return CanAccessNativeActors && TryFindLiveGameObjectByAddress(address, out actor);
    }

    internal unsafe bool TryGetLiveActor(ushort index, nint expectedAddress, out GameObject* actor)
    {
        actor = null;
        return CanAccessNativeActors && NativeGameObjectUtils.TryGetGameObjectByIndex(index, expectedAddress, out actor);
    }

    internal unsafe bool TryGetLiveLocalPlayer(out Character* actor)
    {
        actor = null;
        return CanAccessNativeActors && NativeGameObjectUtils.TryGetLocalPlayer(out actor);
    }

    internal unsafe bool IsLiveLocalPlayer(nint address)
        => address != nint.Zero && TryGetLiveLocalPlayer(out var actor) && (nint)actor == address;

    internal unsafe bool TryReadLiveActor(nint address, out GameObject snapshot)
    {
        snapshot = default;
        if (!TryGetLiveActor(address, out var actor))
            return false;
        snapshot = *actor;
        return true;
    }

    internal unsafe bool TryGetLiveActorId(nint address, out ulong id)
    {
        id = NativeGameObjectUtils.InvalidGameObjectId;
        if (!TryGetLiveActor(address, out var actor))
            return false;
        id = actor->GetGameObjectId().Id;
        return true;
    }

    private bool CanAccessNativeActors => _framework.IsInFrameworkUpdateThread && !Volatile.Read(ref _trackingStopped);
}
