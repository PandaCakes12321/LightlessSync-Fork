using LightlessSync.PlayerData.Handlers;

namespace LightlessSync.Services.ActorTracking;

internal sealed class ActorRuntimeStateCache(
    Func<nint, ActorObjectService.ObjectRuntimeState?> readState)
{
    private readonly Dictionary<nint, CachedState> _samples = [];
    private DateTime _frame;

    /// <summary> called on the framework thread before polling or from the update event </summary>
    public void BeginFrame(DateTime frame)
    {
        if (_frame == frame)
            return;

        _samples.Clear();
        _frame = frame;
    }

    /// <summary> reads a polling sample for the exact actor and draw object on the framework thread </summary>
    public ActorObjectService.ObjectRuntimeState? ReadForPolling(GameObjectHandler.ObjectIdentity identity,
        DateTime frame)
    {
        BeginFrame(frame);
        if (_samples.TryGetValue(identity.Address, out var cached) && cached.Identity == identity)
            return cached.State;

        _samples.Remove(identity.Address);
        var state = ReadState(identity);
        if (state is { } sample && sample.Address == identity.Address && sample.ObjectIndex == identity.ObjectIndex)
            _samples[identity.Address] = new CachedState(identity, sample);

        return state;
    }

    public TResult WithFreshState<TResult>(GameObjectHandler.ObjectIdentity identity,
        Func<ActorObjectService.ObjectRuntimeState?, TResult> action)
    {
        try
        {
            return action(ReadFresh(identity));
        }
        finally
        {
            _samples.Remove(identity.Address);
        }
    }

    public ActorObjectService.ObjectRuntimeState? ReadFresh(GameObjectHandler.ObjectIdentity identity)
    {
        _samples.Remove(identity.Address);
        return ReadState(identity);
    }

    private ActorObjectService.ObjectRuntimeState? ReadState(GameObjectHandler.ObjectIdentity identity)
    {
        if (!identity.IsPresent)
            return null;

        return readState(identity.Address);
    }

    private readonly record struct CachedState(
        GameObjectHandler.ObjectIdentity Identity, ActorObjectService.ObjectRuntimeState State);
}
