using Dalamud.Game.ClientState.Objects.Types;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

/// <summary>Reports whether a redraw request failed, was unnecessary, or was sent.</summary>
internal enum PenumbraRedrawOperationResult
{
    Failed,
    Skipped,
    Applied
}

public class RedrawManager(
    LightlessMediator lightlessMediator,
    ActorDrawReadinessService actorDrawReadiness)
{
    private readonly SemaphoreSlim _redrawSemaphore = new(2, 2);
    private readonly Lock _disposalLock = new();
    private CancellationTokenSource _disposalCts = new();

    public async Task RunWithRedrawSlotAsync(Func<CancellationToken, Task> action, CancellationToken token)
    {
        using var cancellation = CreateRedrawCancellation(token);
        using (OperationTimingProfile.MeasureCurrent("redraw.slot_wait"))
        {
            await _redrawSemaphore.WaitAsync(cancellation.Token).ConfigureAwait(false);
        }

        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            await action(cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            _redrawSemaphore.Release();
        }
    }

    public async Task<TResult> RunWithRedrawSlotAsync<TResult>(Func<CancellationToken, Task<TResult>> action,
        CancellationToken token)
    {
        using var cancellation = CreateRedrawCancellation(token);
        using (OperationTimingProfile.MeasureCurrent("redraw.slot_wait"))
        {
            await _redrawSemaphore.WaitAsync(cancellation.Token).ConfigureAwait(false);
        }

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

    public Task PenumbraRedrawInternalAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Action<ICharacter> action,
        CancellationToken token)
        => PenumbraRedrawInternalAsync(
            logger,
            handler,
            applicationId,
            character =>
            {
                action(character);
                return true;
            },
            token);

    public async Task<bool> PenumbraRedrawInternalAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Func<ICharacter, bool> action,
        CancellationToken token)
    {
        var result = await PenumbraRedrawInternalAsync(
                logger,
                handler,
                applicationId,
                character => action(character)
                    ? PenumbraRedrawOperationResult.Applied
                    : PenumbraRedrawOperationResult.Failed,
                token)
            .ConfigureAwait(false);
        return result != PenumbraRedrawOperationResult.Failed;
    }

    internal async Task<PenumbraRedrawOperationResult> PenumbraRedrawInternalAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Func<ICharacter, PenumbraRedrawOperationResult> action,
        CancellationToken token)
    {
        var redrawId = Guid.NewGuid();
        lightlessMediator.Publish(new PenumbraStartRedrawMessage(redrawId, handler.Address));

        try
        {
            using var disposalCancellation = CreateRedrawCancellation(token);
            var disposalToken = disposalCancellation.Token;
            using var actionCts = CancellationTokenSource.CreateLinkedTokenSource(disposalToken);
            actionCts.CancelAfter(TimeSpan.FromSeconds(15));

            var operationResult = PenumbraRedrawOperationResult.Failed;
            bool invoked;
            using (OperationTimingProfile.MeasureCurrent("redraw.invoke_wait"))
            {
                invoked = await actorDrawReadiness
                    .InvokeOnFrameworkWhenNotDrawingAsync(
                        logger,
                        handler,
                        applicationId,
                        character => operationResult = action(character),
                        15000,
                        actionCts.Token)
                    .ConfigureAwait(false);
            }

            if (!invoked || operationResult == PenumbraRedrawOperationResult.Failed)
            {
                actionCts.Token.ThrowIfCancellationRequested();
                if (!invoked)
                {
                    logger.LogDebug("[{applicationId}] Redraw action skipped because target was unavailable or still drawing for {handler}", applicationId, handler);
                }

                return PenumbraRedrawOperationResult.Failed;
            }

            if (operationResult == PenumbraRedrawOperationResult.Applied
                && !disposalToken.IsCancellationRequested)
            {
                bool drawCompleted;
                using (OperationTimingProfile.MeasureCurrent("redraw.post_wait"))
                {
                    drawCompleted = await actorDrawReadiness
                        .WaitUntilNotDrawingAsync(
                            logger,
                            handler,
                            applicationId,
                            ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(30000),
                            disposalToken)
                        .ConfigureAwait(false);
                }

                if (!drawCompleted)
                {
                    disposalToken.ThrowIfCancellationRequested();
                    logger.LogDebug("[{applicationId}] Redraw draw wait did not complete for {handler}", applicationId, handler);
                    return PenumbraRedrawOperationResult.Failed;
                }
            }

            disposalToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            return operationResult;
        }
        finally
        {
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
