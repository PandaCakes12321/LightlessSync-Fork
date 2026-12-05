using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using Luna;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace LightlessSync.Interop.Ipc.Penumbra;

public sealed class PenumbraRedraw(
    IpcServiceBase owner,
    IDalamudPluginInterface pluginInterface,
    DalamudUtilService dalamudUtil,
    LightlessMediator mediator,
    RedrawManager redrawManager) : PenumbraBase(owner, dalamudUtil)
{
    private readonly RedrawObject _penumbraRedraw = new(pluginInterface);

    private readonly EventSubscriber<nint, int> _penumbraObjectIsRedrawn = GameObjectRedrawn.Subscriber(pluginInterface,
        (objectAddress, objectTableIndex) =>
            mediator.Publish(new PenumbraRedrawMessage(objectAddress, objectTableIndex)));

    public void CancelPendingRedraws()
    {
        redrawManager.Cancel();
    }

    public bool TryRequestImmediateRedraw(int objectIndex, RedrawType redrawType)
        => RequestRedraw(objectIndex, redrawType, ProfileZone.PairDirectRedrawRequest);

    private bool RequestRedraw(int objectIndex, RedrawType redrawType, ProfileZone zone)
    {
        using var profile = LightlessProfiler.Measure(zone);
        if (!IsAvailable)
        {
            return false;
        }

        _penumbraRedraw.Invoke(objectIndex, redrawType);
        return true;
    }

    public Task<bool> TryRequestImmediateRedrawAsync(int objectIndex, RedrawType redrawType, CancellationToken token)
    {
        return DalamudUtil.RunOnFrameworkAsync(() => TryRequestImmediateRedraw(objectIndex, redrawType), token);
    }

    public Task RedrawAsync(ILogger logger, GameObjectHandler handler, CancellationToken token)
    {
        if (!IsAvailable || DalamudUtil.IsZoning)
            return Task.CompletedTask;

        return redrawManager.RunLocalRedrawAsync(logger, handler, character =>
            !DalamudUtil.IsZoning && RequestRedraw(character.ObjectIndex, RedrawType.Redraw, ProfileZone.PairRedrawRequest), token);
    }

    /// <summary>
    /// Performs a hard redraw under the caller's existing pair apply reservation.
    /// It still waits for the target to become ready and for the redraw to finish.
    /// </summary>
    internal Task<bool> RunApplicationBoundRedrawOperationAsync(ILogger logger, GameObjectHandler handler,
        Func<ICharacter, bool> operation, CancellationToken token)
    {
        if (!IsAvailable || DalamudUtil.IsZoning)
        {
            return Task.FromResult(false);
        }

        return redrawManager.RunPairRedrawAsync(logger, handler, operation, token);
    }

    protected override void DisposeCore()
    {
        _penumbraObjectIsRedrawn.Dispose();
    }
}
