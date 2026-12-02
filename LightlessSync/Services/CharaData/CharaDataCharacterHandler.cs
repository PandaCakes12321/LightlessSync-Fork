using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

internal sealed class CharaDataCharacterHandler : DisposableMediatorSubscriberBase
{
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly GposeActorService _gposeActors;
    private readonly IpcManager _ipcManager;
    private readonly PenumbraTempCollectionJanitor _tempCollectionJanitor;
    private readonly Lock _handledCharaLock = new();
    private readonly Dictionary<int, HandledCharaDataEntry> _handledCharaData = [];

    internal IReadOnlyList<HandledCharaDataEntry> GetHandledCharaData()
    {
        lock (_handledCharaLock)
        {
            return _handledCharaData.Values.ToList();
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
        mediator.Subscribe<GposeEndMessage>(this, (_) =>
        {
            foreach (var chara in GetHandledCharaData())
            {
                FireAndForgetRevertHandledChara(chara);
            }
        });

    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var chara in GetHandledCharaData())
        {
            FireAndForgetRevertHandledChara(chara);
        }
    }

    public async Task RevertChara(ActorIdentity actor, Guid? cPlusId, Guid penumbraCollection, bool revertGlamourer = true)
    {
        Guid applicationId = Guid.NewGuid();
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
        _tempCollectionJanitor.Unregister(penumbraCollection);
        await _ipcManager.Penumbra.RemoveTemporaryCollectionAsync(
            Logger, applicationId, penumbraCollection).ConfigureAwait(false);
        if (handler != null)
        {
            await _ipcManager.Penumbra.RedrawAsync(Logger, handler, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<bool> RevertHandledChara(ActorIdentity actor)
    {
        var handled = TakeHandledChara(actor);
        if (handled == null) return false;
        await RevertChara(handled.Actor, handled.CustomizePlus, handled.PenumbraCollection).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RevertHandledChara(HandledCharaDataEntry? handled)
    {
        if (handled == null || !TakeHandledChara(handled)) return false;
        await RevertChara(handled.Actor, handled.CustomizePlus, handled.PenumbraCollection).ConfigureAwait(false);
        return true;
    }

    internal void AddHandledChara(HandledCharaDataEntry handledCharaDataEntry)
    {
        if (handledCharaDataEntry.Actor.Address == nint.Zero
            || _gposeActors.ResolveAddress(handledCharaDataEntry.Actor) != handledCharaDataEntry.Actor.Address)
            throw new InvalidOperationException("The character changed during data application.");

        _tempCollectionJanitor.Register(handledCharaDataEntry.PenumbraCollection);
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
            var handled = _handledCharaData.GetValueOrDefault(actor.TableIndex);
            return handled?.Actor.Address == actor.Address ? handled : null;
        }
    }

    private HandledCharaDataEntry? TakeHandledChara(ActorIdentity actor)
    {
        lock (_handledCharaLock)
        {
            var handled = _handledCharaData.GetValueOrDefault(actor.TableIndex);
            if (handled?.Actor.Address != actor.Address)
                return null;

            _handledCharaData.Remove(actor.TableIndex);
            return handled;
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

    private void FireAndForgetRevertHandledChara(HandledCharaDataEntry? handled)
    {
        _ = FireAndForgetRevertHandledCharaAsync(handled);
    }

    private async Task FireAndForgetRevertHandledCharaAsync(HandledCharaDataEntry? handled)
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
