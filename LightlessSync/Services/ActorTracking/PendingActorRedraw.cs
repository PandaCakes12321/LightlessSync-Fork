using LightlessSync.PlayerData.Handlers;
using LightlessSync.Utils;
using System.Runtime.ExceptionServices;

namespace LightlessSync.Services.ActorTracking;

internal sealed class PendingActorRedraw(
    GameObjectHandler? handler,
    GameObjectHandler.ObjectIdentity target,
    CancellationToken cancellationToken,
    long requestedAt,
    Func<ActorDrawReadinessService.ActorDrawQuery>? readOwnedDraw = null)
{
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource<(bool Completed, ExceptionDispatchInfo? Failure)> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ActorDrawProbeSchedule _schedule = new(requestedAt, ActorDrawReadinessService.ActiveRedrawPollIntervalMs);
    private bool _shown;
    private bool _unlinked;
    private bool _observedDrawTransition;
    private nint _relinkedDraw;

    public GameObjectHandler? Handler { get; } = handler;
    public Func<ActorDrawReadinessService.ActorDrawQuery>? ReadOwnedDraw { get; } = readOwnedDraw;
    public GameObjectHandler.ObjectIdentity Target { get; } = target;
    public CancellationToken Token { get; } = cancellationToken;
    public bool IsCompleted => _completion.Task.IsCompleted;

    public void Complete(bool completed) => _completion.TrySetResult((completed, null));

    public void Cancel() => _completion.TrySetCanceled(Token);

    public void Fail(Exception failure) => _completion.TrySetResult((false, ExceptionDispatchInfo.Capture(failure)));

    public async Task<bool> WaitForCompletionAsync(TimeSpan timeout)
    {
        (bool Completed, ExceptionDispatchInfo? Failure) result;
        try
        {
            result = await _completion.Task.WaitAsync(timeout, Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }

        result.Failure?.Throw();
        return result.Completed;
    }

    public void ObserveShow(DateTime frame, long now)
    {
        lock (_lock)
        {
            if (_shown)
                return;

            _shown = true;
            _schedule.StartBurst(frame, now);
        }
    }

    public void ObserveUnlink(nint drawObject)
    {
        lock (_lock)
        {
            if (drawObject == Target.DrawObjectAddress)
                _unlinked = true;
            if (drawObject == _relinkedDraw)
                _relinkedDraw = nint.Zero;
        }
    }

    public void ObserveLink(nint drawObject, DateTime frame)
    {
        if (drawObject == nint.Zero)
            return;

        lock (_lock)
        {
            if (_relinkedDraw == drawObject || (!_unlinked && drawObject == Target.DrawObjectAddress))
                return;

            _relinkedDraw = drawObject;
            _schedule.Wake(frame);
        }
    }

    public void WakeFromNative()
        => _schedule.WakeFromNative();

    public bool TryBeginProbe(DateTime frame, long now)
    {
        lock (_lock)
            return _schedule.TryBegin(frame, now);
    }

    public bool ObservesCompletedDraw(ActorDrawReadinessService.ActorDrawQuery query)
    {
        lock (_lock)
        {
            if (query.IsDrawing)
            {
                _observedDrawTransition |= (query.DrawObjectAddress == nint.Zero
                        && query.DrawCondition == NativeObjectDrawCondition.DrawObjectZero)
                    || (_shown && query.DrawCondition is NativeObjectDrawCondition.ModelInSlotLoaded
                        or NativeObjectDrawCondition.ModelFilesInSlotLoaded or NativeObjectDrawCondition.RenderFlags);
                return false;
            }

            return query.DrawObjectAddress != nint.Zero && (query.DrawObjectAddress != Target.DrawObjectAddress
                || query.DrawObjectAddress == _relinkedDraw || _observedDrawTransition);
        }
    }
}
