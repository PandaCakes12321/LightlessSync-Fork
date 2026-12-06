using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public class IpcProvider : IHostedService, IMediatorSubscriber
{
    private readonly ILogger<IpcProvider> _logger;
    private readonly IDalamudPluginInterface _pi;
    private readonly CharaDataManager _charaDataManager;
    private readonly List<IpcRegister> _ipcRegisters = [];
    private readonly Lock _handlerLock = new();
    private readonly HashSet<GameObjectHandler> _activeGameObjectHandlers = [];

    public LightlessMediator Mediator { get; init; }

    internal IpcProvider(ILogger<IpcProvider> logger, IDalamudPluginInterface pi,
        CharaDataManager charaDataManager, LightlessMediator lightlessMediator)
    {
        _logger = logger;
        _pi = pi;
        _charaDataManager = charaDataManager;
        Mediator = lightlessMediator;

        Mediator.Subscribe<GameObjectHandlerCreatedMessage>(this, (msg) =>
        {
            if (msg.IsPlayerRelated) return;
            lock (_handlerLock)
            {
                _activeGameObjectHandlers.Add(msg.GameObjectHandler);
            }
        });
        Mediator.Subscribe<GameObjectHandlerDestroyedMessage>(this, (msg) =>
        {
            if (msg.IsPlayerRelated) return;
            lock (_handlerLock)
            {
                _activeGameObjectHandlers.Remove(msg.GameObjectHandler);
            }
        });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting IpcProviderService");
        _ipcRegisters.Add(RegisterFunc<string, IGameObject, bool>("LightlessSync.LoadMcdf", LoadMcdf));
        _ipcRegisters.Add(RegisterFunc<string, IGameObject, Task<bool>>("LightlessSync.LoadMcdfAsync", LoadMcdfAsync));
        _ipcRegisters.Add(RegisterFunc("LightlessSync.GetHandledAddresses", GetHandledAddresses));
        _logger.LogInformation("Started IpcProviderService");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stopping IpcProvider Service");
        foreach (var register in _ipcRegisters)
        {
            register.Dispose();
        }
        _ipcRegisters.Clear();
        lock (_handlerLock)
        {
            _activeGameObjectHandlers.Clear();
        }
        Mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private async Task<bool> LoadMcdfAsync(string path, IGameObject target)
        => await _charaDataManager.LoadAndApplyMcdfToTargetAsync(path, target.Address).ConfigureAwait(false);

    private bool LoadMcdf(string path, IGameObject target)
    {
        var address = target.Address;
        _ = ApplyFileFromSynchronousIpcAsync(path, address);

        return true;
    }

    private async Task ApplyFileFromSynchronousIpcAsync(string path, nint address)
    {
        try
        {
            await _charaDataManager.LoadAndApplyMcdfToTargetAsync(path, address).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply MCDF from synchronous IPC for actor {Address:X}", address);
        }
    }

    private List<nint> GetHandledAddresses()
    {
        lock (_handlerLock)
        {
            HashSet<nint> addresses = [];
            foreach (var handler in _activeGameObjectHandlers)
            {
                if (handler.Address != nint.Zero)
                {
                    addresses.Add(handler.Address);
                }
            }

            return [.. addresses];
        }
    }

    private IpcRegister RegisterFunc(string label, Func<List<nint>> handler)
    {
        var provider = _pi.GetIpcProvider<List<nint>>(label);
        provider.RegisterFunc(handler);
        return new IpcRegister(provider.UnregisterFunc);
    }

    private IpcRegister RegisterFunc<T1, T2, TRet>(string label, Func<T1, T2, TRet> handler)
    {
        var provider = _pi.GetIpcProvider<T1, T2, TRet>(label);
        provider.RegisterFunc(handler);
        return new IpcRegister(provider.UnregisterFunc);
    }

    private sealed class IpcRegister : IDisposable
    {
        private readonly Action _unregister;
        private bool _disposed;

        public IpcRegister(Action unregister)
        {
            _unregister = unregister;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _unregister();
            _disposed = true;
        }
    }
}
