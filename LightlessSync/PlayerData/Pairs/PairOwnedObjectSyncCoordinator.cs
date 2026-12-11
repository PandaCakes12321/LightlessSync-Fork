using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Mediator;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Routes owned-object updates and binding events to each kind's handler.</summary>
internal sealed class PairOwnedObjectSyncCoordinator(IReadOnlyDictionary<ObjectKind, PairOwnedObjectHandler> handlers,
    Func<bool>? isDesiredPublicationBlocked = null)
    : IDisposable
{
    public void Dispose()
    {
        ForEachHandler(static handler => handler.Dispose());
    }

    public async Task CleanupCurrentBindingsAsync(string reason, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = await handler.CleanupCurrentBindingAsync(reason, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task RetireAsync(string reason, bool restoreExternalState, CancellationToken cancellationToken)
    {
        return Task.WhenAll(handlers.Values.Select(handler =>
            handler.RetireAsync(reason, restoreExternalState, cancellationToken)));
    }

    public void Reset()
    {
        ForEachHandler(static handler => handler.Reset());
    }

    public void InvalidateRemoteBaseline()
    {
        ForEachHandler(static handler => handler.InvalidateRemoteBaseline());
    }

    public void UpdateParentState(PairOwnedObjectParentState state)
    {
        ForEachHandler(handler => handler.UpdateParentState(state));
    }

    public void WakeAfterZoneCooldown()
        => ForEachHandler(static handler => handler.WakeAfterZoneCooldown());

    public void RequestRedrawIfRendered(ObjectKind kind, Guid applicationId)
    {
        if (handlers.TryGetValue(kind, out var handler))
        {
            handler.RequestRedrawIfRendered(applicationId);
        }
    }

    public void ApplyDesiredPatch(CharacterSyncPatch patch, bool forceReplay = false)
    {
        if (isDesiredPublicationBlocked?.Invoke() == true)
        {
            return;
        }

        foreach (var handler in handlers.Values)
        {
            handler.ApplyDesiredPatch(patch, forceReplay);
        }
    }

    public void RequestPluginReady(PairChangeType types)
    {
        ForEachHandler(handler => handler.RequestPluginReady(types));
    }

    public void RequestBootstrap()
    {
        ForEachHandler(static handler => handler.RequestBootstrap());
    }

    public void HandleOwnedSlotChanged(OwnedObjectSlotChangedMessage msg)
    {
        if (!handlers.TryGetValue(msg.OwnedKind, out var handler))
        {
            return;
        }

        handler.HandleSlotChanged(msg);
    }

    private void ForEachHandler(Action<PairOwnedObjectHandler> action)
    {
        foreach (var handler in handlers.Values)
        {
            action(handler);
        }
    }
}
