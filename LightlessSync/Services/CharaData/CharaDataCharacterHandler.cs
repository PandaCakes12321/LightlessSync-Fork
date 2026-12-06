using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.Services;

internal sealed class CharaDataCharacterHandler : DisposableMediatorSubscriberBase
{
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly GposeActorService _gposeActors;
    private readonly IpcManager _ipcManager;
    private readonly PenumbraTempCollectionJanitor _tempCollectionJanitor;
    private readonly Lock _handledCharaLock = new();
    private readonly Dictionary<int, HandledCharaDataEntry> _handledCharaData = [];
    private readonly Dictionary<int, SemaphoreSlim> _appearanceSlots = [];

    internal IReadOnlyList<HandledCharaDataEntry> GetHandledCharaData()
    {
        lock (_handledCharaLock)
        {
            return _handledCharaData.Values.ToArray();
        }
    }

    public CharaDataCharacterHandler(ILogger<CharaDataCharacterHandler> logger, LightlessMediator mediator,
        GameObjectHandlerFactory gameObjectHandlerFactory, GposeActorService gposeActors, IpcManager ipcManager,
        PenumbraTempCollectionJanitor tempCollectionJanitor)
        : base(logger, mediator)
    {
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _gposeActors = gposeActors;
        _ipcManager = ipcManager;
        _tempCollectionJanitor = tempCollectionJanitor;
        mediator.Subscribe<GposeEndMessage>(this, _ => RevertAllInBackground());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        RevertAllInBackground();
    }

    internal async ValueTask<AppearanceSlot> AcquireAppearanceSlotAsync(int tableIndex, CancellationToken token)
    {
        SemaphoreSlim slot;
        lock (_handledCharaLock)
        {
            if (!_appearanceSlots.TryGetValue(tableIndex, out slot!))
            {
                slot = new(1, 1);
                _appearanceSlots.Add(tableIndex, slot);
            }
        }

        await slot.WaitAsync(token).ConfigureAwait(false);
        return new(slot);
    }

    internal readonly struct AppearanceSlot(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore?.Release();
    }

    public async Task RevertChara(ActorIdentity actor, Guid? cPlusId, Guid penumbraCollection, bool revertGlamourer = true)
    {
        Guid applicationId = Guid.NewGuid();
        try
        {
            using var handler = await TryCreateGameObjectHandler(actor).ConfigureAwait(false);
            if (handler != null && revertGlamourer)
            {
                await _ipcManager.Glamourer.RevertAsync(
                    Logger, handler, applicationId, CancellationToken.None).ConfigureAwait(false);
            }
            if (cPlusId != null)
            {
                await _ipcManager.CustomizePlus.RevertByIdAsync(cPlusId).ConfigureAwait(false);
            }
            if ((await TryRemoveCollectionAsync(applicationId, penumbraCollection).ConfigureAwait(false)).Removed)
            {
                penumbraCollection = Guid.Empty;
            }
            if (handler != null)
            {
                await _ipcManager.Penumbra.RedrawAsync(Logger, handler, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _tempCollectionJanitor.RelinquishCollectionForCleanupRetry(penumbraCollection);
        }
    }

    internal void TrackTemporaryCollection(Guid id, McdfExtractionDirectory? extraction)
    {
        if (id == Guid.Empty) return;

        _tempCollectionJanitor.Register(id, extraction?.DirectoryPath);
        extraction?.TransferToCollection();
    }

    internal async Task<(bool Removed, PenumbraApiEc? Status)> TryRemoveCollectionAsync(Guid applicationId,
        Guid collection, CancellationToken token = default)
    {
        var result = await _ipcManager.Penumbra.RemoveTemporaryCollectionAsync(Logger, applicationId, collection, token)
            .ConfigureAwait(false);
        bool removed = PenumbraCollections.IsRemovalAcknowledged(result);
        if (removed)
            await _tempCollectionJanitor.UnregisterCharaCollectionAsync(collection).ConfigureAwait(false);

        return (removed, result);
    }

    internal async Task RevertPreviousAppearanceAsync(ActorIdentity actor)
    {
        if (TakeHandledChara(actor) is { } handled)
            await RevertChara(handled.Actor, handled.CustomizePlus, handled.PenumbraCollection).ConfigureAwait(false);
    }

    internal async Task RevertHandledChara(HandledCharaDataEntry? handled, bool despawnActor = false)
    {
        if (handled == null) return;

        using var slot = await AcquireAppearanceSlotAsync(handled.Actor.TableIndex, CancellationToken.None).ConfigureAwait(false);
        if (!TakeHandledChara(handled)) return;

        await RevertChara(handled.Actor, handled.CustomizePlus, handled.PenumbraCollection).ConfigureAwait(false);
        if (despawnActor && handled.SpawnedByLightless)
            await _ipcManager.Brio.DespawnActorAsync(handled.Actor).ConfigureAwait(false);
    }

    internal async Task DespawnUnclaimedActorAsync(ActorIdentity actor)
    {
        using var slot = await AcquireAppearanceSlotAsync(actor.TableIndex, CancellationToken.None).ConfigureAwait(false);
        if (GetHandledChara(actor) is null)
            await _ipcManager.Brio.DespawnActorAsync(actor).ConfigureAwait(false);
    }

    internal void AddHandledChara(HandledCharaDataEntry handledCharaDataEntry)
    {
        if (handledCharaDataEntry.Actor.Address == nint.Zero
            || _gposeActors.ResolveAddress(handledCharaDataEntry.Actor) != handledCharaDataEntry.Actor.Address)
            throw new InvalidOperationException("The character changed during data application.");

        lock (_handledCharaLock)
        {
            _handledCharaData[handledCharaDataEntry.Actor.TableIndex] = handledCharaDataEntry;
        }
    }

    public void UpdateHandledData(Dictionary<string, CharaDataMetaInfoExtendedDto?> newData)
    {
        lock (_handledCharaLock)
        {
            foreach (var handledData in _handledCharaData.Values)
            {
                if (newData.TryGetValue(handledData.MetaInfo.FullId, out var metaInfo) && metaInfo != null)
                {
                    handledData.MetaInfo = metaInfo;
                }
            }
        }
    }

    internal async Task<GameObjectHandler?> TryCreateGameObjectHandler(ActorIdentity target)
    {
        var handler = await _gameObjectHandlerFactory.CreateAsync(ObjectKind.Player,
            () => _gposeActors.ResolveAddress(target), false).ConfigureAwait(false);
        if (handler.Address == nint.Zero)
        {
            handler.Dispose();
            return null;
        }
        return handler;
    }

    internal HandledCharaDataEntry? GetHandledChara(ActorIdentity actor)
    {
        lock (_handledCharaLock)
        {
            return actor.Descriptor.Lifetime is { } lifetime
                && _handledCharaData.TryGetValue(actor.TableIndex, out var handled)
                && ReferenceEquals(lifetime, handled.Actor.Descriptor.Lifetime)
                ? handled
                : null;
        }
    }

    private HandledCharaDataEntry? TakeHandledChara(ActorIdentity actor)
    {
        lock (_handledCharaLock)
        {
            // Only the current actor can replace the appearance owned by this slot.
            return _gposeActors.IsCurrentLifetime(actor) && _handledCharaData.Remove(actor.TableIndex, out var handled)
                ? handled
                : null;
        }
    }

    private bool TakeHandledChara(HandledCharaDataEntry expected)
    {
        lock (_handledCharaLock)
        {
            if (!_handledCharaData.TryGetValue(expected.Actor.TableIndex, out var handled)
                || !ReferenceEquals(handled, expected))
            {
                return false;
            }

            _handledCharaData.Remove(expected.Actor.TableIndex);
            return true;
        }
    }

    private void RevertAllInBackground()
    {
        foreach (var chara in GetHandledCharaData())
            _ = RevertInBackgroundAsync(chara);
    }

    private async Task RevertInBackgroundAsync(HandledCharaDataEntry handled)
    {
        try
        {
            await RevertHandledChara(handled).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to revert handled character during background cleanup");
        }
    }
}
