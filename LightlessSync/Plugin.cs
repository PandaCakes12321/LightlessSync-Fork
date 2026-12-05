using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LightlessSync;

public sealed class Plugin(
    IDalamudPluginInterface pluginInterface,
    ICommandManager commandManager,
    IDataManager gameData,
    IFramework framework,
    IGameLifecycle gameLifecycle,
    IObjectTable objectTable,
    IClientState clientState,
    ICondition condition,
    IChatGui chatGui,
    IGameGui gameGui,
    IDtrBar dtrBar,
    IPluginLog pluginLog,
    ITargetManager targetManager,
    INotificationManager notificationManager,
    ITextureProvider textureProvider,
    IContextMenu contextMenu,
    IGameInteropProvider gameInteropProvider,
    IGameConfig gameConfig,
    ISigScanner sigScanner,
    IAddonLifecycle addonLifecycle,
    IPlayerState playerState) : IAsyncDalamudPlugin
{
    private readonly PluginLifecycle _lifecycle = new(
        new PluginHostDependencies(pluginInterface, commandManager, gameData, framework, objectTable, clientState,
            condition, chatGui, gameGui, dtrBar, pluginLog, targetManager, notificationManager, textureProvider,
            contextMenu, gameInteropProvider, gameConfig, sigScanner, addonLifecycle, playerState), gameLifecycle);

    public Task LoadAsync(CancellationToken cancellationToken)
    {
        return _lifecycle.LoadAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        return _lifecycle.DisposeAsync();
    }
}
