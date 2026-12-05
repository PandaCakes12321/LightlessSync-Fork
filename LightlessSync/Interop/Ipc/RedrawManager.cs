using Dalamud.Game.ClientState.Objects.Types;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public class RedrawManager(
    LightlessMediator lightlessMediator,
    ActorDrawReadinessService actorDrawReadiness)
{
    private readonly SemaphoreSlim _redrawSemaphore = new(2, 2);
    private readonly Lock _disposalLock = new();
    private CancellationTokenSource _disposalCts = new();

    internal async Task<TResult> RunWithRedrawSlotAsync<TResult>(Func<CancellationToken, Task<TResult>> action,
        CancellationToken token)
    {
        using var cancellation = CreateRedrawCancellation(token);
        using (OperationTimingProfile.MeasureCurrent("redraw.slot_wait"))
            await _redrawSemaphore.WaitAsync(cancellation.Token).ConfigureAwait(false);

        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            return await action(cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            _redrawSemaphore.Release();
        }
    }

    internal Task<bool> RunLocalRedrawAsync(ILogger logger, GameObjectHandler handler,
        Func<ICharacter, bool> action, CancellationToken token)
        => RunWithRedrawSlotAsync(redrawToken =>
            ExecuteRedrawAsync(logger, handler, action, redrawToken, trackDrawCompletion: false), token);

    internal async Task<bool> RunPairRedrawAsync(ILogger logger, GameObjectHandler handler,
        Func<ICharacter, bool> action, CancellationToken token)
    {
        using var cancellation = CreateRedrawCancellation(token);
        return await ExecuteRedrawAsync(logger, handler, action, cancellation.Token, trackDrawCompletion: true)
            .ConfigureAwait(false);
    }

    private async Task<bool> ExecuteRedrawAsync(ILogger logger, GameObjectHandler handler,
        Func<ICharacter, bool> action, CancellationToken token, bool trackDrawCompletion)
    {
        var redrawId = Guid.NewGuid();
        PendingActorRedraw? trackedRedraw = null;
        lightlessMediator.Publish(new PenumbraStartRedrawMessage(redrawId, handler.Address));

        try
        {
            const int requestTimeoutMs = 15000;
            const int completionTimeoutMs = 30000;
            bool requested = false;
            bool invoked;
            using (OperationTimingProfile.MeasureCurrent("redraw.invoke_wait"))
            {
                invoked = await actorDrawReadiness.InvokeOnFrameworkWhenNotDrawingAsync(logger, handler,
                        RequestOnFrameworkThread, requestTimeoutMs, token,
                        accelerateRedraw: trackDrawCompletion)
                    .ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            if (!invoked || !requested)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("[{redrawId}] Redraw did not start for {handler} (admitted={admitted})", redrawId, handler, invoked);
                return false;
            }

            if (!trackDrawCompletion && logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("[{redrawId}] Requested local redraw for {handler}", redrawId, handler);

            bool drawCompleted;
            using (OperationTimingProfile.MeasureCurrent("redraw.post_wait"))
            {
                drawCompleted = trackedRedraw is { } tracked
                    ? await tracked.WaitForCompletionAsync(TimeSpan.FromMilliseconds(completionTimeoutMs)).ConfigureAwait(false)
                    : await actorDrawReadiness.WaitUntilNotDrawingAsync(logger, handler,
                        ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(completionTimeoutMs), token)
                        .ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            if (!drawCompleted && logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("[{redrawId}] Redraw wait did not complete for {handler}", redrawId, handler);
            return drawCompleted;

            void RequestOnFrameworkThread(ICharacter character, GameObjectHandler.ObjectIdentity readyTarget)
            {
                if (!trackDrawCompletion)
                {
                    requested = action(character);
                    return;
                }

                var pending = actorDrawReadiness.TryTrackRedraw(handler, readyTarget, token);
                if (pending is null)
                    return;

                try
                {
                    requested = action(character);
                    if (requested)
                        trackedRedraw = pending;
                }
                finally
                {
                    if (!requested)
                        actorDrawReadiness.StopTrackingRedraw(pending);
                }
            }
        }
        finally
        {
            if (trackedRedraw is not null)
                actorDrawReadiness.StopTrackingRedraw(trackedRedraw);
            lightlessMediator.Queue(new PenumbraEndRedrawMessage(redrawId), executionGuard: null);
        }
    }

    internal void Cancel()
    {
        CancellationTokenSource previous;
        lock (_disposalLock)
        {
            previous = _disposalCts;
            _disposalCts = new CancellationTokenSource();
        }

        previous.CancelDispose();
    }

    private CancellationTokenSource CreateRedrawCancellation(CancellationToken token)
    {
        lock (_disposalLock)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(token, _disposalCts.Token);
        }
    }
}
