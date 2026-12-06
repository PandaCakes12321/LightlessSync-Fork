using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Utils;
using NativeObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace LightlessSync.Services.CharaData;

/// <summary> owns /gpose actor discovery, identity, and target resolution </summary>
internal sealed class GposeActorService
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ActorObjectService _actors;

    public GposeActorService(DalamudUtilService dalamudUtil, ActorObjectService actors)
    {
        _dalamudUtil = dalamudUtil;
        _actors = actors;
    }

    public Task<ActorIdentity?> GetTargetAsync()
        => _dalamudUtil.RunOnFrameworkThread(GetTarget);

    public Task<ActorIdentity?> GetLocalActorAsync()
        => _dalamudUtil.RunOnFrameworkThread(GetLocalActor);

    internal bool IsCurrentLifetime(ActorIdentity actor)
        => _actors.IsCurrentLifetime(actor.Descriptor);

    private unsafe ActorIdentity? GetLocalActor()
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!_actors.TryGetLiveLocalPlayer(out var player))
            return null;

        return _dalamudUtil.IsInGpose
            ? FindGposeMirror(player->NameString ?? string.Empty)
            : FindActor((nint)player, 0);
    }

    public unsafe ActorIdentity? GetTarget()
    {
        _dalamudUtil.EnsureIsOnFramework();
        return _dalamudUtil.IsInGpose
            && TryCreateTarget(DalamudUtilService.GposeTarget, out var target)
                ? target
                : null;
    }

    public unsafe IReadOnlyList<ActorIdentity> GetActors()
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!_dalamudUtil.IsInGpose)
            return [];

        var actors = new List<ActorIdentity>();
        foreach (var descriptor in _actors.GposeDescriptors)
        {
            if (descriptor.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc
                && _actors.TryGetLiveActor(descriptor, out var actor))
                actors.Add(CreateIdentity(actor, descriptor));
        }

        actors.Sort(static (left, right) => left.TableIndex.CompareTo(right.TableIndex));
        return actors;
    }

    public Task<ActorIdentity?> FindActorAsync(nint address)
    {
        bool tracked = _actors.TryGetTrackedDescriptor(address, out var descriptor);
        return _dalamudUtil.RunOnFrameworkThread(() => tracked
            ? CreateIdentity(descriptor, 0)
            : FindActor(address, 0));
    }

    public unsafe ActorIdentity? FindGposeMirror(string name)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!_dalamudUtil.IsInGpose || string.IsNullOrEmpty(name))
            return null;

        ActorIdentity? result = null;
        foreach (var descriptor in _actors.GposeDescriptors)
        {
            // gpose tools can rename an actor without changing its lifetime
            if (descriptor.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc
                && _actors.TryGetLiveActor(descriptor, out var actor)
                && string.Equals(actor->NameString ?? string.Empty, name, StringComparison.Ordinal)
                && (result is null || descriptor.ObjectIndex < result.Value.TableIndex))
            {
                result = CreateIdentity(actor, descriptor);
            }
        }

        return result;
    }

    private unsafe ActorIdentity? FindActor(nint address, int firstIndex)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!_actors.TryResolveDescriptorByAddressOnFrameworkThread(address, out var descriptor))
            return null;

        return CreateIdentity(descriptor, firstIndex);
    }

    private unsafe ActorIdentity? CreateIdentity(ActorObjectService.ActorDescriptor descriptor, int firstIndex)
    {
        _dalamudUtil.EnsureIsOnFramework();
        return _actors.TryGetLiveActor(descriptor, out var actor)
            && actor->ObjectKind == NativeObjectKind.Pc
            && actor->ObjectIndex >= firstIndex
                ? CreateIdentity(actor, descriptor)
                : null;
    }

    public unsafe nint ResolveAddress(ActorIdentity target)
    {
        _dalamudUtil.EnsureIsOnFramework();
        return _actors.TryGetLiveActor(target.Descriptor, out var actor)
            && actor->ObjectKind == NativeObjectKind.Pc
                ? (nint)actor : nint.Zero;
    }

    public unsafe bool SetTarget(ActorIdentity target)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!_dalamudUtil.IsInGpose || !target.Descriptor.IsInGpose)
            return false;

        var address = ResolveAddress(target);
        if (address == nint.Zero)
            return false;

        DalamudUtilService.GposeTarget = (GameObject*)address;
        return true;
    }

    private unsafe bool TryCreateTarget(GameObject* actor, out ActorIdentity target)
    {
        target = default;
        if (FindActor((nint)actor, GposeIndexUtils.GposeCameraIndex) is not { } identity)
            return false;
        target = identity;
        return true;
    }

    private static unsafe ActorIdentity CreateIdentity(GameObject* actor, ActorObjectService.ActorDescriptor descriptor)
        => new(descriptor, actor->NameString ?? string.Empty);
}
