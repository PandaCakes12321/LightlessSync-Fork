using Dalamud.Networking.Http;
using LightlessSync.API.Dto.User;
using LightlessSync.API.Routing;
using LightlessSync.API.SignalR;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Routing;
using LightlessSync.WebAPI.SignalR.Utils;
using MessagePack;
using MessagePack.Resolvers;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace LightlessSync.WebAPI.SignalR;

/// <summary>
/// Builds the main SignalR connection. ApiController owns the returned HubConnection.
/// </summary>
public sealed class HubFactory(
    ILogger<HubFactory> logger,
    ILoggerProvider pluginLog,
    [FromKeyedServices(GatewayDirectory.HttpClientKey)] HttpClient serviceHttpClient,
    HappyEyeballsCallback happyEyeballs)
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    private static readonly ClientCapabilitiesDto ClientCapabilities = CreateClientCapabilities(
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown");

    internal static ClientCapabilitiesDto CreateClientCapabilities(string clientVersion)
        => new(
            ClientVersion: clientVersion,
            DeltaUpdates: true,
            TemporarySync: true);

    internal HubConnection Create(ServerStorage server, HubAuthentication authentication,
        Action connectionUnavailable)
    {
        var transportType = server.HttpTransportType switch
        {
            HttpTransportType.ServerSentEvents => HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.LongPolling => HttpTransportType.LongPolling,
            _ => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
        };

        logger.LogDebug("Building new HubConnection for {ServiceUri} through {Origin} using transport {Transport}",
            authentication.Route.ServiceUri, authentication.Route.BaseUri, transportType);
        var msgpackOptions = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.Lz4Block)
            .WithResolver(ContractlessStandardResolver.Instance)
            .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumObjectGraphDepth(128)
                .WithMaximumDecompressedSize(64 * 1024 * 1024));

        return new HubConnectionBuilder()
            .WithUrl(new Uri(authentication.Route.BaseUri, ILightlessHub.Path), options =>
            {
                options.HttpMessageHandlerFactory = handler =>
                {
                    handler.Dispose();
                    return new ServiceOriginHandler(ServiceOriginHandler.CreateTransport(happyEyeballs), authentication.Route.BaseUri);
                };
                options.WebSocketFactory = (context, cancellationToken) => ServiceOriginHandler.ConnectWebSocketAsync(
                    context, serviceHttpClient, authentication.Route.BaseUri, cancellationToken);
                options.AccessTokenProvider = authentication.GetAccessTokenAsync;
                options.Transports = transportType;
                options.Headers.Add(ClientCapabilitiesDto.ClientCapabilitiesHeader, ClientCapabilities.ToHeaderValue());
            })
            .AddMessagePackProtocol(options => options.SerializerOptions = msgpackOptions)
            .WithAuthenticationRefresh(options => options.EnableAutoRefresh = false)
            .WithAutomaticReconnect(new HubRetryPolicy(authentication.RecoverTransportAuthentication, connectionUnavailable,
                reselectFailedGateway: server.EnableGateways && server.PreferredGatewayId is null && !authentication.Route.IsDirect))
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders().AddProvider(pluginLog);
                logging.SetMinimumLevel(LogLevel.Information);
            })
            .Build();
    }

    public async Task DisposeAsync(HubConnection hub)
    {
        logger.LogDebug("Disposing HubConnection");
        using var shutdownCts = new CancellationTokenSource(ShutdownTimeout);
        try
        {
            await hub.StopAsync(shutdownCts.Token)
                .WaitAndObserveAsync(shutdownCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested)
        {
            logger.LogWarning("HubConnection stop exceeded the {timeoutSeconds} second shutdown timeout", ShutdownTimeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "HubConnection stop failed during cleanup");
        }

        try
        {
            await hub.DisposeAsync().AsTask()
                .WaitAndObserveAsync(shutdownCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested)
        {
            logger.LogWarning("HubConnection disposal exceeded the shutdown timeout");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "HubConnection disposal failed during cleanup");
        }
        logger.LogDebug("HubConnection cleanup finished");
    }
}
