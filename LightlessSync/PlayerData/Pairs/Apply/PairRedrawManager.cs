using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Combines and performs redraw requests for one pair handler.</summary>
internal sealed class PairRedrawManager(
    ILogger logger,
    IpcManager ipcManager,
    DalamudUtilService dalamudUtil)
{
    private readonly record struct QueuedRedraws(
        PairRedrawDecision PlayerDecision,
        int OwnedSlots);

    private const int DeferredTextureReapplyFrames = 5;

    private readonly Lock _lock = new();
    private readonly PairPlayerRedrawState _playerState = new();
    private int _queuedOwnedSlots;

    public void Reset()
    {
        lock (_lock)
        {
            _playerState.Reset();
            _queuedOwnedSlots = 0;
        }
    }

    public void BeginPlayerScope(PairChangeType playerChanges)
    {
        lock (_lock)
        {
            _playerState.BeginScope();

            _playerState.QueuePending(playerChanges);
        }
    }

    public void AbortPlayerScope()
    {
        lock (_lock)
        {
            if (!_playerState.TryPrepareCompletion(false, PairChangeType.None, out _))
            {
                return;
            }

            _queuedOwnedSlots = 0;
        }
    }

    public void QueueNextApplyPlayerRedraw(PairRedrawDecision decision)
    {
        if (decision == PairRedrawDecision.None)
        {
            return;
        }

        lock (_lock)
        {
            _playerState.QueueNextApply(decision);
        }
    }

    public bool QueueIntegrationRedraw(PairChangeType changes, IntegrationRedrawIntent intent)
    {
        var decision = intent switch
        {
            IntegrationRedrawIntent.SoftReapply => PairRedrawDecision.SoftReapply,
            IntegrationRedrawIntent.HardRedraw => PairRedrawDecision.HardRedraw,
            _ => PairRedrawDecision.None
        };
        if (decision == PairRedrawDecision.None)
        {
            return false;
        }

        lock (_lock)
        {
            _playerState.QueueModChange(decision, changes);
        }

        return true;
    }

    public void QueuePlannedRedraws(PairRedrawPlan plan)
    {
        if (plan.Entries.IsDefaultOrEmpty)
            return;

        lock (_lock)
        {
            foreach (var redraw in plan.Entries)
            {
                if (redraw.ObjectKind == ObjectKind.Player)
                {
                    _playerState.QueuePlannedRedraw(redraw.Decision, redraw.Causes);
                }
                else if (Array.IndexOf(PairTrackedObjectKinds.Owned, redraw.ObjectKind) is >= 0 and var slot)
                {
                    _queuedOwnedSlots |= 1 << slot;
                }
            }
        }
    }

    public async Task<PairRedrawDecision> CompletePlayerScopeAsync(GameObjectHandler handler,
        PairApplyTargetContext? targetContext,
        PairOwnedObjectSyncCoordinator ownedObjectSyncCoordinator,
        Guid applicationId,
        PairChangeType appliedTypes,
        CancellationToken token)
    {
        if (!TryPrepareQueuedRedraws(appliedTypes, out var redraws))
        {
            return PairRedrawDecision.None;
        }

        try
        {
            if (redraws.PlayerDecision != PairRedrawDecision.None)
            {
                var context = targetContext ?? throw new InvalidOperationException(
                    "The pair actor target is unavailable for redraw completion.");
                await ExecutePlayerRedrawAsync(handler, context, redraws.PlayerDecision).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            if (redraws.OwnedSlots != 0)
            {
                using var timing = OperationTimingProfile.MeasureCurrent("redraw.owned_queue");
                var ownedKinds = PairTrackedObjectKinds.Owned;
                for (var slot = 0; slot < ownedKinds.Length; slot++)
                {
                    if ((redraws.OwnedSlots & (1 << slot)) != 0)
                        ownedObjectSyncCoordinator.RequestRedrawIfRendered(ownedKinds[slot], applicationId);
                }
            }

            token.ThrowIfCancellationRequested();
            CommitPreparedRedraws();
            return redraws.PlayerDecision;
        }
        catch
        {
            AbortPreparedRedraws();
            throw;
        }
    }

    private bool TryPrepareQueuedRedraws(PairChangeType appliedTypes, out QueuedRedraws redraws)
    {
        lock (_lock)
        {
            if (!_playerState.TryPrepareCompletion(true, appliedTypes, out var playerDecision))
            {
                redraws = default;
                return false;
            }

            redraws = new QueuedRedraws(playerDecision, _queuedOwnedSlots);
            return true;
        }
    }

    private void CommitPreparedRedraws()
    {
        lock (_lock)
        {
            _playerState.CommitCompletion();
            _queuedOwnedSlots = 0;
        }
    }

    private void AbortPreparedRedraws()
    {
        lock (_lock)
        {
            _playerState.AbortCompletion();
            _queuedOwnedSlots = 0;
        }
    }

    private async Task ExecutePlayerRedrawAsync(GameObjectHandler handler, PairApplyTargetContext context,
        PairRedrawDecision redrawDecision)
    {
        switch (redrawDecision)
        {
            case PairRedrawDecision.HardRedraw:
                using (OperationTimingProfile.MeasureCurrent("redraw.penumbra"))
                    await ExecuteHardRedrawAsync(handler, context).ConfigureAwait(false);
                break;
            case PairRedrawDecision.DeferredSoftReapply:
                using (OperationTimingProfile.MeasureCurrent("redraw.deferred_wait"))
                    await dalamudUtil.WaitForFrameworkFramesAsync(DeferredTextureReapplyFrames, context.CancellationToken)
                        .ConfigureAwait(false);
                goto case PairRedrawDecision.SoftReapply;
            case PairRedrawDecision.SoftReapply:
                using (OperationTimingProfile.MeasureCurrent("redraw.glamourer_reapply"))
                {
                    var succeeded = await dalamudUtil.RunOnFrameworkAsync(() =>
                        context.ExecuteOnValidatedTarget(
                            target => ipcManager.Glamourer.TryReapplyByObjectIndexOnFrameworkThread(logger,
                                target.ObjectIndex, context.ApplicationId), out var reapplied) && reapplied,
                            context.CancellationToken)
                        .ConfigureAwait(false);
                    if (!succeeded)
                        throw new InvalidOperationException("Glamourer could not reapply the pair actor.");
                }
                break;
        }
    }

    private async Task ExecuteHardRedrawAsync(GameObjectHandler handler, PairApplyTargetContext context)
    {
        bool RequestRedraw(PairTarget admitted)
        {
            if (dalamudUtil.IsZoning)
                return false;

            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("[{ApplicationId}] Calling on IPC: PenumbraRedrawDirect ({Address:X}/{ObjectIndex})",
                    context.ApplicationId, (long)admitted.Address, admitted.ObjectIndex);
            return ipcManager.Penumbra.TryRequestImmediateRedraw(admitted.ObjectIndex, RedrawType.Redraw);
        }

        if (!await ipcManager.Penumbra.RunApplicationBoundRedrawOperationAsync(logger, handler,
                _ => context.ExecuteOnValidatedTarget(RequestRedraw, out var requested) && requested, context.CancellationToken)
                .ConfigureAwait(false))
            throw new InvalidOperationException("Penumbra could not redraw the pair actor.");
    }
}
