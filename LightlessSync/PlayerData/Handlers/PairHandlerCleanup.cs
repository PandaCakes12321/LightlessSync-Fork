using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    private static readonly TimeSpan TerminalCleanupTimeout = TimeSpan.FromSeconds(60);

    private async Task RunTerminalCleanupAsync(string reason, CancellationToken cancellationToken)
    {
        var applicationId = Guid.NewGuid();
        CancelRuntimeOperations(reason);
        SetVisibility(false, reason);
        SetUploading(false);
        var quiescence = _cleanupQuiescenceGate.BeginTerminalQuiescence();
        Task pauseTransition;
        lock (_pauseTransitionGate)
        {
            pauseTransition = _pauseTransitionTask;
        }

        try
        {
            await _visibleReplacement.StopAsync().ConfigureAwait(false);
            await WaitForTerminalMutationDrainAsync(quiescence, pauseTransition).ConfigureAwait(false);
        }
        catch
        {
            // Disposal must still clean up even if stopping current work failed.
        }

        var name = PlayerName;
        var cleanupTarget = CaptureCleanupTarget();
        var user = _pair.UserData;
        var alias = this.GetAliasOrIdent();

        try
        {
            ClearDownloadState();
            if (!string.IsNullOrEmpty(name))
            {
                Mediator.Publish(new EventMessage(new Event(name, user, nameof(PairHandler), EventSeverity.Informational,
                    "Disposing User")));
            }
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Error on disposal of {name}", name);
        }

        if (cancellationToken.IsCancellationRequested || IsGameFrameworkExiting())
        {
            await _ownedObjectSyncCoordinator.RetireAsync(reason, false, CancellationToken.None).ConfigureAwait(false);
            Logger.LogWarning("Runtime is stopping, skipping external disposal for {name} ({user})", name, alias);
            return;
        }

        try
        {
            await _retirementAppearanceRelease.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TerminalCleanupTimeout);
            await ShutdownSequence.RunAsync(
                    () => _ownedObjectSyncCoordinator.RetireAsync(reason, true, cts.Token),
                    () => RunOrderedCleanupAsync(applicationId, reason, PairCleanupMode.RevertAndReleaseStructuralSources,
                        cleanupTarget, cts.Token))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogDebug("External disposal cancelled for {handler}", GetLogIdentifier());
        }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Async disposal revert failed for {handler}", GetLogIdentifier());
        }
    }

    internal static Task WaitForTerminalMutationDrainAsync(Task quiescence, Task pauseTransition)
    {
        return Task.WhenAll(quiescence, pauseTransition);
    }

    private PairTarget? CaptureCleanupTarget(PairTarget? capturedTarget = null)
    {
        return capturedTarget is not null ? capturedTarget :
            TryCapturePlayerCleanupTarget(out var currentTarget) ? currentTarget : null;
    }

    private async Task<PairCleanupReport?> RunOrderedCleanupAsync(Guid applicationId, string reason, PairCleanupMode mode,
        PairTarget? cleanupTarget, CancellationToken cancellationToken)
    {
        if (!IsRealizationLifetimeCurrent(_realizationHandlerLease))
        {
            return null;
        }

        await _integrationLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = new PairCleanupContext(applicationId, reason, mode, cleanupTarget, this, _effectReceipts,
                PairCleanupScope.Handler, _penumbraSession)
            {
                RedrawWork = cleanupTarget is { IsValid: true } ? new(CaptureOwnedCleanupDraws) : null,
            };
            var run = _integrationCleanupRunner.CreateRun(context);
            var report = context.ReleasesStructuralSources
                ? await _integrationCleanupRunner.RunUntilCompleteAsync(run, cancellationToken).ConfigureAwait(false)
                : await _integrationCleanupRunner.RunWithRetriesAsync(run, cancellationToken).ConfigureAwait(false);
            if (report.RequiresRetry)
            {
                Logger.LogWarning(
                    "[{applicationId}] Ordered cleanup for {handler} during {reason} exhausted its retry window: {steps}",
                    applicationId, GetLogIdentifier(), reason,
                    string.Join("; ", report.IncompleteSteps.Select(static step => $"{step.Step}: {step.Reason}")));
            }

            return report;
        }
        finally
        {
            _integrationLifecycleGate.Release();
        }
    }

    private async ValueTask<PairCleanupStepResult> RunCleanupRedrawBarrierAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        if (context.Target is not { } cleanupTarget)
        {
            return PairCleanupStepResult.Retry("cleanup redraw target is unavailable");
        }

        var penumbra = _ipcManager.Penumbra;
        if (!penumbra.APIAvailable)
        {
            return PairCleanupStepResult.Retry("Penumbra is unavailable for the cleanup redraw barrier");
        }

        using var redrawCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        redrawCancellation.CancelAfter(TimeSpan.FromSeconds(10));
        var redrawToken = redrawCancellation.Token;
        var work = context.RedrawWork;
        Task<bool>[]? pending = null;
        if (work is { PendingOwned.Count: > 0 })
        {
            pending = new Task<bool>[work.PendingOwned.Count + 1];
            for (int i = 0; i < work.PendingOwned.Count; ++i)
                pending[i] = _actorDrawReadiness.WaitForOwnedCleanupRedrawAsync(work.PendingOwned[i], RequestRedraw, redrawToken);
        }

        var player = work?.PlayerSettled == true ? Task.FromResult(true) : RequestPlayerRedrawAsync();
        if (pending is not null)
            pending[^1] = player;
        bool playerSettled;
        try
        {
            await (pending is null ? player : Task.WhenAll((Task[])pending)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (redrawCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Keep the sources while a queued redraw may still be pending.
        }
        finally
        {
            playerSettled = player.IsCompletedSuccessfully && player.Result;
            if (work is not null)
            {
                work.PlayerSettled = playerSettled;
                if (pending is not null)
                    for (int i = pending.Length - 2; i >= 0; --i)
                        if (pending[i].IsCompletedSuccessfully && pending[i].Result)
                            work.PendingOwned.RemoveAt(i);
            }
        }

        if (!playerSettled)
        {
            playerSettled = !await context.RevalidateTargetAsync(cancellationToken).ConfigureAwait(false);
            if (work is not null)
                work.PlayerSettled = playerSettled;
        }

        if (!playerSettled)
            return PairCleanupStepResult.Retry("player cleanup redraw did not complete");
        return context.HasPendingOwnedRedraws
            ? PairCleanupStepResult.Retry("owned cleanup redraw did not complete")
            : PairCleanupStepResult.Completed();

        bool RequestRedraw(ushort index)
            => !_dalamudUtil.IsZoning && penumbra.TryRequestImmediateRedraw(index, RedrawType.Redraw);

        Task<bool> RequestPlayerRedrawAsync()
        {
            var handler = CurrentGameObjectHandler;
            if (handler is null || handler.Address == nint.Zero || handler.Address != cleanupTarget.Address)
                return Task.FromResult(false);

            return penumbra.RunApplicationBoundRedrawOperationAsync(Logger, handler, _ =>
            {
                bool requested = false;
                bool admitted = ExecutePlayerTargetEffectOnFrameworkThread(cleanupTarget,
                    target => requested = RequestRedraw((ushort)target.ObjectIndex), redrawToken, requireVisible: false);
                return admitted && requested;
            }, redrawToken);
        }
    }

    private IEnumerable<ActorObjectService.ActorDescriptor> CaptureOwnedCleanupDraws(PairTarget target)
    {
        if (CurrentGameObjectHandler is not { } handler || handler.Address != target.Address)
            yield break;

        foreach (var actor in _actorObjectService.GetOwnedActorCandidates(handler.EntityId))
        {
            if (!actor.IsInGpose
                && actor.OwnedKind is ObjectKind.MinionOrMount or ObjectKind.Pet or ObjectKind.Companion or ObjectKind.FashionAccessory
                && _actorObjectService.TryReadRedrawRuntimeState(actor, out var state)
                && state is { DrawObjectAddress: not 0 })
                yield return actor;
        }
    }

    bool IPairTargetEffectAdmission.IsHandlerLifetimeCurrent(PairHandlerRealizationLease handlerLease)
    {
        return IsRealizationLifetimeCurrent(handlerLease);
    }

    bool IPairTargetEffectAdmission.ExecuteApplyTargetOnFrameworkThread(PairTarget target, Func<PairTarget, bool> action,
        CancellationToken cancellationToken, out bool actionSucceeded)
    {
        return ExecutePlayerApplyTargetOnFrameworkThread(target, action, cancellationToken, out actionSucceeded);
    }

    ValueTask<bool> IPairTargetEffectAdmission.ExecuteCleanupTargetAsync(PairTarget target, Action<PairTarget>? action,
        CancellationToken cancellationToken)
    {
        return ExecutePlayerCleanupTargetAsync(target, action ?? (static _ => { }), cancellationToken);
    }

    ValueTask<PairCleanupStepResult> IPairTargetEffectAdmission.RunCleanupRedrawBarrierAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        return RunCleanupRedrawBarrierAsync(context, cancellationToken);
    }
}
