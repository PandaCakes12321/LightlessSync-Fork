using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Routing;
using Microsoft.AspNetCore.SignalR.Client;

namespace LightlessSync.WebAPI.SignalR;

/// <summary>
/// ApiConnectionSession encapsulates the concept of 'the latest, ready hub connection'.
/// Being given one means the hub is ready (connection succeeded).
///
/// The lifetime CTS is canceled before the connection is replaced, whether that's
/// a disconnect/reconnect from the server, manual from the user, whatever.
///
/// This is mostly used to let services like Lightfinder not repeatedly need to check
/// 'am I still connected?', 'is this connection the latest connection?', 'did the
/// service URI change?', 'did we reconnect and I need to publish latest state?'.
/// </summary>
internal sealed class ApiConnectionSession
{
    private readonly HubConnection _hub;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetime;
    private readonly Lock _endLock = new();
    private Task? _endTask;

    internal ApiConnectionSession(
        HubConnection hub,
        ConnectionDto connection,
        ServerStorage server,
        JwtIdentifier identifier,
        ServiceRoute route)
    {
        _hub = hub;
        _lifetime = _lifetimeCts.Token;
        Connection = connection;
        Server = server;
        Identifier = identifier;
        Route = route;
    }

    internal string ServiceUri => Route.ServiceUri;
    internal ConnectionDto Connection { get; }
    internal bool SupportsIntonerLayouts => Connection.ServerCapabilities.IntonerLayouts is { Supported: true, Enabled: true };
    internal ServerStorage Server { get; }
    internal JwtIdentifier Identifier { get; }
    internal ServiceRoute Route { get; }
    public CancellationToken Lifetime => _lifetime;

    internal TemporarySyncSourceCapabilitiesDto? GetTemporarySyncCapability(TemporarySyncSource source)
    {
        if (Connection.ServerCapabilities.TemporarySync is not { Supported: true } capabilities)
            return null;

        foreach (var capability in capabilities.Sources)
            if (capability.Source == source && capability is { MaxObservedPeers: > 0, ClaimTtlSeconds: > 0 })
                return capability;

        return null;
    }

    internal async Task SendAsync(string methodName, object?[] args, CancellationToken cancellationToken)
    {
        ThrowIfCancellationRequested(cancellationToken);
        using var invocationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
        await _hub.SendCoreAsync(methodName, args, invocationCts.Token)
            .WaitAndObserveAsync(invocationCts.Token)
            .ConfigureAwait(false);
        ThrowIfCancellationRequested(cancellationToken);
    }

    internal async Task InvokeAsync(string methodName, object?[] args, CancellationToken cancellationToken)
    {
        ThrowIfCancellationRequested(cancellationToken);
        using var invocationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
        await _hub.InvokeCoreAsync(methodName, args, invocationCts.Token)
            .WaitAndObserveAsync(invocationCts.Token)
            .ConfigureAwait(false);
        ThrowIfCancellationRequested(cancellationToken);
    }

    internal async Task<TResult> InvokeAsync<TResult>(string methodName, object?[] args, CancellationToken cancellationToken)
    {
        ThrowIfCancellationRequested(cancellationToken);
        using var invocationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
        var result = await _hub.InvokeCoreAsync<TResult>(methodName, args, invocationCts.Token)
            .WaitAndObserveAsync(invocationCts.Token)
            .ConfigureAwait(false);
        ThrowIfCancellationRequested(cancellationToken);
        return result;
    }

    private void ThrowIfCancellationRequested(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Lifetime.ThrowIfCancellationRequested();
    }

    /// <summary> ends the session immediately and completes after its cancellation callbacks finish </summary>
    /// <returns> callback completion to await outside connection locks </returns>
    internal Task End()
    {
        lock (_endLock)
        {
            return _endTask ??= EndAsync();
        }
    }

    private async Task EndAsync()
    {
        try
        {
            await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifetimeCts.Dispose();
        }
    }
}
