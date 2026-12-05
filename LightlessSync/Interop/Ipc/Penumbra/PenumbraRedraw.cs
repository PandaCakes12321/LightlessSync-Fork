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
            mediator.Publish(new PenumbraRedrawMessage(objectAddress, objectTableIndex, false)));

    public void CancelPendingRedraws()
    {
        redrawManager.Cancel();
    }

    public bool TryRequestImmediateRedraw(int objectIndex, RedrawType redrawType)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairDirectRedrawRequest);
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

    public Task RedrawAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
        => RedrawAsync(logger, handler, applicationId, shouldRedraw: null, token);

    internal Task<bool> RunRedrawOperationAsync(
        ILogger logger,
        GameObjectHandler handler, Guid applicationId, Func<ICharacter, bool> operation, CancellationToken token)
    {
        if (!IsAvailable || DalamudUtil.IsZoning)
        {
            return Task.FromResult(false);
        }

        return redrawManager.RunWithRedrawSlotAsync(
            redrawToken => redrawManager.PenumbraRedrawInternalAsync(logger, handler, applicationId, operation, redrawToken),
            token);
    }

    /// <summary>
    /// Performs a hard redraw without acquiring another pair-apply permit.
    /// It still waits for the target to become ready and for the redraw to finish.
    /// </summary>
    internal Task<bool> RunApplicationBoundRedrawOperationAsync(ILogger logger, GameObjectHandler handler,
        Guid applicationId, Func<ICharacter, bool> operation, CancellationToken token)
    {
        if (!IsAvailable || DalamudUtil.IsZoning)
        {
            return Task.FromResult(false);
        }

        return redrawManager.PenumbraRedrawInternalAsync(logger, handler, applicationId, operation, token);
    }

    internal Task<PenumbraRedrawOperationResult> RunApplicationBoundRedrawOperationAsync(ILogger logger,
        GameObjectHandler handler, Guid applicationId, Func<ICharacter, PenumbraRedrawOperationResult> operation,
        CancellationToken token)
    {
        if (!IsAvailable || DalamudUtil.IsZoning)
        {
            return Task.FromResult(PenumbraRedrawOperationResult.Failed);
        }

        return redrawManager.PenumbraRedrawInternalAsync(logger, handler, applicationId, operation, token);
    }

    private async Task RedrawAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Func<bool>? shouldRedraw,
        CancellationToken token)
    {
        if (!IsAvailable || DalamudUtil.IsZoning)
        {
            return;
        }

        await RunRedrawOperationAsync(logger, handler, applicationId, chara =>
            {
                if (shouldRedraw is not null && !shouldRedraw())
                {
                    return false;
                }

                using var profile = LightlessProfiler.Measure(ProfileZone.PairRedrawRequest);
                logger.LogDebug("[{ApplicationId}] Calling on IPC: PenumbraRedraw", applicationId);
                _penumbraRedraw.Invoke(chara.ObjectIndex, RedrawType.Redraw);
                return true;
            }, token)
            .ConfigureAwait(false);
    }

    protected override void DisposeCore()
    {
        _penumbraObjectIsRedrawn.Dispose();
    }
}
