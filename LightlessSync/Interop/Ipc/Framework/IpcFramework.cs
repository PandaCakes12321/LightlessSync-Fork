using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc.Framework;

public enum IpcConnectionState
{
    Unknown = 0,
    MissingPlugin = 1,
    VersionMismatch = 2,
    PluginDisabled = 3,
    NotReady = 4,
    Available = 5,
    Error = 6,
    ModsDisabled = 7,
}

internal sealed class OptionalPluginUnavailableForCaptureException(
    string pluginName,
    IpcConnectionState state,
    Exception? innerException = null)
    : InvalidOperationException($"{pluginName} is unavailable for capture ({state}); preserve its last value.",
        innerException)
{
    public IpcConnectionState State { get; } = state;
}

public sealed record IpcServiceDescriptor(string InternalName, string DisplayName, Version MinimumVersion);

public interface IIpcService : IDisposable
{
    IpcServiceDescriptor Descriptor { get; }
    IpcConnectionState State { get; }
    bool APIAvailable { get; }
    void CheckAPI();
    void CheckPluginState();
}

public abstract class IpcInteropBase(IpcServiceBase owner) : IDisposable
{
    private int _closed;

    protected IpcConnectionState State => Volatile.Read(ref _closed) != 0 ? IpcConnectionState.PluginDisabled : owner.InteropState;

    protected bool IsAvailable => State == IpcConnectionState.Available;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            DisposeCore();
    }

    protected virtual void DisposeCore() { }
}

public abstract class IpcServiceBase(
    ILogger logger,
    LightlessMediator mediator,
    IDalamudPluginInterface pluginInterface,
    IpcServiceDescriptor descriptor) : DisposableMediatorSubscriberBase(logger, mediator), IIpcService
{
    private readonly List<IpcInteropBase> _interops = [];
    private readonly List<Action> _disposeActions = [];
    private readonly Lock _lifetimeLock = new();
    private int _closed;
    private ConnectionTransition _transition = new(IpcConnectionState.Unknown);

    public IpcServiceDescriptor Descriptor { get; } = descriptor;

    private ConnectionTransition? ActiveTransition => Volatile.Read(ref _closed) != 0 ? null : Volatile.Read(ref _transition);
    public IpcConnectionState State => ActiveTransition?.State ?? IpcConnectionState.PluginDisabled;
    internal IpcConnectionState InteropState => ActiveTransition?.InteropState ?? IpcConnectionState.PluginDisabled;

    internal object? ReadyConnection => ActiveTransition is { InteropState: IpcConnectionState.Available } ready ? ready : null;

    public bool APIAvailable => State == IpcConnectionState.Available;

    private void EnsureCaptureAvailable()
    {
        var state = State;
        if (state == IpcConnectionState.Available)
        {
            return;
        }

        throw new OptionalPluginUnavailableForCaptureException(Descriptor.DisplayName, state);
    }

    protected T CaptureAuthoritative<T>(Func<T> capture)
    {
        EnsureCaptureAvailable();
        try
        {
            return capture();
        }
        catch (Exception exception)
        {
            ThrowIfCaptureBecameUnavailable(exception);
            throw;
        }
    }

    protected async Task<T> CaptureAuthoritativeAsync<T>(DalamudUtilService dalamudUtil, Func<T> capture,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureCaptureAvailable();
        return await dalamudUtil.RunOnFrameworkThread(() => CaptureAuthoritative(capture), cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void ThrowIfCaptureBecameUnavailable(Exception captureFailure)
    {
        if (captureFailure is OperationCanceledException or OptionalPluginUnavailableForCaptureException)
        {
            return;
        }

        CheckAPI();
        if (State != IpcConnectionState.Available)
        {
            throw new OptionalPluginUnavailableForCaptureException(Descriptor.DisplayName, State, captureFailure);
        }
    }

    public virtual void CheckAPI()
    {
        if (ActiveTransition is { } observed)
            UpdateState(EvaluateState(), observed);
    }

    public virtual void CheckPluginState()
    {
        if (ActiveTransition is not { } observed)
            return;

        var pluginState = EvaluatePluginState();
        if (pluginState != IpcConnectionState.Available)
        {
            UpdateState(pluginState, observed);
        }
        else if (observed.State != IpcConnectionState.Available)
        {
            CheckAPI();
        }
    }

    protected virtual IpcConnectionState EvaluateState()
    {
        return EvaluatePluginState();
    }

    protected IpcConnectionState EvaluateAvailableState(Func<IpcConnectionState> evaluatePluginApi)
    {
        var state = EvaluatePluginState();
        if (state != IpcConnectionState.Available)
        {
            return state;
        }

        try
        {
            return evaluatePluginApi();
        }
        catch (IpcNotReadyError)
        {
            return IpcConnectionState.NotReady;
        }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Failed to query {Service} IPC API state", Descriptor.DisplayName);
            return IpcConnectionState.Error;
        }
    }

    protected virtual IpcConnectionState EvaluatePluginState()
    {
        try
        {
            var plugin = pluginInterface.InstalledPlugins.Where(p =>
                    string.Equals(p.InternalName, Descriptor.InternalName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.IsLoaded)
                .FirstOrDefault();

            return plugin switch
            {
                null => IpcConnectionState.MissingPlugin,
                { IsLoaded: false, IsOutdated: true } => IpcConnectionState.VersionMismatch,
                _ when plugin.Version < Descriptor.MinimumVersion =>
                    plugin.IsLoaded ? IpcConnectionState.VersionMismatch : IpcConnectionState.NotReady,
                { IsLoaded: false } => IpcConnectionState.PluginDisabled,
                _ => IpcConnectionState.Available
            };
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to evaluate IPC state for {Service}", Descriptor.DisplayName);
            return IpcConnectionState.Error;
        }
    }

    protected T CallIpcOr<T>(Func<T> call, T fallback, string failureMessage, params object?[] messageArguments)
    {
        if (!APIAvailable)
        {
            return fallback;
        }

        try
        {
            return call();
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, failureMessage, messageArguments);
            return fallback;
        }
    }

    protected void SubscribeIpc<TResult>(ICallGateSubscriber<TResult> subscriber, Action handler)
    {
        SubscribeIpc(() => subscriber.Subscribe(handler), () => subscriber.Unsubscribe(handler));
    }

    protected void SubscribeIpc<T, TResult>(ICallGateSubscriber<T, TResult> subscriber, Action<T> handler)
    {
        SubscribeIpc(() => subscriber.Subscribe(handler), () => subscriber.Unsubscribe(handler));
    }

    protected void SubscribeIpc<T1, T2, TResult>(ICallGateSubscriber<T1, T2, TResult> subscriber, Action<T1, T2> handler)
    {
        SubscribeIpc(() => subscriber.Subscribe(handler), () => subscriber.Unsubscribe(handler));
    }

    private void SubscribeIpc(Action subscribe, Action unsubscribe)
    {
        subscribe();
        DisposeWithService(unsubscribe);
    }

    protected void DisposeWithService(Action dispose)
    {
        lock (_lifetimeLock)
        {
            if (Volatile.Read(ref _closed) == 0)
            {
                _disposeActions.Add(dispose);
                return;
            }
        }

        dispose();
    }

    protected TInterop RegisterInterop<TInterop>(TInterop interop) where TInterop : IpcInteropBase
    {
        lock (_lifetimeLock)
        {
            if (Volatile.Read(ref _closed) == 0)
            {
                _interops.Add(interop);
                return interop;
            }
        }

        interop.Dispose();
        throw new ObjectDisposedException(Descriptor.DisplayName);
    }

    protected void SetConnectionState(IpcConnectionState newState)
    {
        while (ActiveTransition is { } observed && !UpdateState(newState, observed)) { }
    }

    internal void InvalidateConnection()
    {
        Interlocked.Exchange(ref _transition, new ConnectionTransition(IpcConnectionState.NotReady, invalidated: true));
    }

    private bool UpdateState(IpcConnectionState newState, ConnectionTransition observed)
    {
        if (observed.State == newState && !observed.Invalidated)
            return true;
        var transition = new ConnectionTransition(newState);
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _transition, transition, observed), observed))
            return false;
        if (Volatile.Read(ref _closed) == 0)
        {
            OnConnectionStateChanged(observed.State, newState);
            transition.Ready = true;
        }
        return true;
    }

    protected virtual void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        Logger.LogTrace("{Service} IPC state transitioned from {Previous} to {Current}", Descriptor.DisplayName, previous,
            current);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_lifetimeLock)
                Interlocked.Exchange(ref _closed, 1);
        }
        base.Dispose(disposing);

        if (!disposing)
        {
            return;
        }

        for (var i = _interops.Count - 1; i >= 0; --i)
        {
            _interops[i].Dispose();
        }

        _interops.Clear();
        foreach (var dispose in _disposeActions)
        {
            dispose();
        }
        _disposeActions.Clear();
    }

    private sealed class ConnectionTransition(IpcConnectionState state, bool invalidated = false)
    {
        public readonly IpcConnectionState State = state;
        public readonly bool Invalidated = invalidated;
        public volatile bool Ready;
        public IpcConnectionState InteropState => State == IpcConnectionState.Available && !Ready ? IpcConnectionState.NotReady : State;
    }
}
