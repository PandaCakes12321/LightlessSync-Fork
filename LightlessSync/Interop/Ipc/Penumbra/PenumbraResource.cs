using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Luna;
using Penumbra.Api.IpcSubscribers;

namespace LightlessSync.Interop.Ipc.Penumbra;

public sealed class PenumbraResource(
    IpcServiceBase owner,
    IDalamudPluginInterface pluginInterface,
    DalamudUtilService dalamudUtil,
    LightlessMediator mediator) : PenumbraBase(owner, dalamudUtil)
{
    private readonly GetGameObjectResourcePaths _gameObjectResourcePaths = new(pluginInterface);
    private readonly ResolvePlayerPathsAsync _resolvePlayerPaths = new(pluginInterface);
    private readonly GetPlayerMetaManipulations _getPlayerMetaManipulations = new(pluginInterface);
    private readonly GetMetaManipulations _getMetaManipulations = new(pluginInterface);

    private readonly EventSubscriber<nint, string, string> _gameObjectResourcePathResolved =
        GameObjectResourcePathResolved.Subscriber(pluginInterface, (ptr, gamePath, resolvedPath) =>
        {
            if (ptr != nint.Zero && !string.Equals(gamePath, resolvedPath, StringComparison.OrdinalIgnoreCase))
            {
                mediator.Publish(new PenumbraResourceLoadMessage(ptr, gamePath, resolvedPath));
            }
        });

    public async Task<Dictionary<string, HashSet<string>>?> GetCharacterDataAsync(GameObjectHandler handler)
    {
        if (!IsAvailable)
        {
            return null;
        }

        return await DalamudUtil.RunOnFrameworkThread(() =>
            {
                if (!IsAvailable || DalamudUtil.IsZoning)
                    return null;

                handler.Refresh();
                var identity = handler.CaptureIdentity();
                return identity.IsReadyForCapture(handler.CurrentDrawCondition)
                    ? _gameObjectResourcePaths.Invoke(identity.ObjectIndex)[0]
                    : null;
            })
            .ConfigureAwait(false);
    }

    public async Task<Dictionary<string, HashSet<string>>?> GetGameObjectResourcePathsAsync(ushort objectIndex)
    {
        if (!IsAvailable)
        {
            return null;
        }

        return await DalamudUtil.RunOnFrameworkThread(() => IsAvailable ? _gameObjectResourcePaths.Invoke(objectIndex)[0] : null)
            .ConfigureAwait(false);
    }

    internal string GetPlayerMetaManipulationsForCapture()
    {
        DalamudUtil.EnsureIsOnFramework();
        if (!IsAvailable)
        {
            throw new InvalidOperationException("Penumbra IPC is unavailable");
        }

        return _getPlayerMetaManipulations.Invoke();
    }

    internal Task<PenumbraCharacterSnapshot> GetCharacterSnapshotAsync(GameObjectHandler handler,
        GameObjectHandler.ObjectIdentity identity, CancellationToken token)
    {
        return DalamudUtil.RunOnFrameworkThread(() =>
        {
            if (!IsAvailable)
                throw new InvalidOperationException("Penumbra IPC is unavailable");

            handler.EnsureSnapshotCurrent(identity);
            if (handler.GetGameObject()?.ObjectIndex is not { } objectIndex)
                throw new InvalidOperationException("The character changed before resource capture began");

            var paths = _gameObjectResourcePaths.Invoke(objectIndex)[0]
                ?? throw new InvalidOperationException("Penumbra returned no character data");
            var manipulation = _getMetaManipulations.Invoke(objectIndex);
            handler.EnsureSnapshotCurrent(identity);

            return new PenumbraCharacterSnapshot(paths, manipulation);
        }, token);
    }

    public async Task<(string[] forward, string[][] reverse)> ResolvePathsAsync(string[] forwardPaths, string[] reversePaths)
    {
        if (!IsAvailable)
        {
            return ([], []);
        }

        return await _resolvePlayerPaths.Invoke(forwardPaths, reversePaths).ConfigureAwait(false);
    }

    protected override void DisposeCore()
    {
        _gameObjectResourcePathResolved.Dispose();
    }
}

internal sealed record PenumbraCharacterSnapshot(Dictionary<string, HashSet<string>> ResolvedPaths, string ManipulationData);
