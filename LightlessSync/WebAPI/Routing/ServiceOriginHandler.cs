using Dalamud.Networking.Http;
using LightlessSync.API.Routing;
using Microsoft.AspNetCore.Http.Connections.Client;
using System.Net.WebSockets;
using System.Net;
using System.Net.Http.Headers;

namespace LightlessSync.WebAPI.Routing
{
    internal sealed class ServiceOriginHandler(HttpMessageHandler innerHandler, Uri origin) : DelegatingHandler(innerHandler)
    {
        internal static SocketsHttpHandler CreateTransport(HappyEyeballsCallback happyEyeballs) => new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = CreateConnectCallback(happyEyeballs),
        };

        // Dalamud's callback has a bug: it never completes if both IPv4/IPv6 are canceled or time out.
        // This leaks a connection pool thread, and blocks later connections to that host.
        // This is a workaround for that.
        internal static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> CreateConnectCallback(
            HappyEyeballsCallback happyEyeballs)
            => (context, token) => WaitForConnectionAsync(happyEyeballs.ConnectCallback(context, token).AsTask(), token);

        internal static async ValueTask<Stream> WaitForConnectionAsync(Task<Stream> connection, CancellationToken token)
        {
            try
            {
                return await connection.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _ = DisposeAbandonedConnectionAsync(connection);
                throw;
            }

            static async Task DisposeAbandonedConnectionAsync(Task<Stream> connection)
            {
                try
                {
                    var stream = await connection.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // The request is already canceled. Observe any late connection or disposal failure here.
                }
            }
        }

        internal static async ValueTask<WebSocket> ConnectWebSocketAsync(WebSocketConnectionContext context,
            HttpClient client, Uri origin, CancellationToken cancellationToken)
        {
            UriBuilder destination = new(context.Uri)
            {
                Scheme = string.Equals(context.Uri.Scheme, "wss", StringComparison.Ordinal) ? Uri.UriSchemeHttps : Uri.UriSchemeHttp,
            };
            if (!GatewayUri.SameOrigin(destination.Uri, origin))
                throw new HttpRequestException("WebSocket negotiation attempted to leave the selected origin");
            ClientWebSocket socket = new();
            socket.Options.CollectHttpResponseDetails = true;
            try
            {
                foreach (KeyValuePair<string, string> header in context.Options.Headers)
                    socket.Options.SetRequestHeader(header.Key, header.Value);
                socket.Options.SetRequestHeader("X-Requested-With", "XMLHttpRequest");
                if (context.Options.AccessTokenProvider is { } getToken)
                {
                    string? token = await getToken().ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(token))
                        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
                }

                await socket.ConnectAsync(context.Uri, client, cancellationToken).ConfigureAwait(false);
                return socket;
            }
            catch (WebSocketException ex) when ((int)socket.HttpStatusCode >= 300)
            {
                HttpStatusCode status = socket.HttpStatusCode;
                RetryConditionHeaderValue? retryAfter = null;
                if (socket.HttpResponseHeaders?.TryGetValue("Retry-After", out IEnumerable<string>? values) == true)
                    RetryConditionHeaderValue.TryParse(values.FirstOrDefault(), out retryAfter);
                socket.Dispose();
                if (status == HttpStatusCode.TooManyRequests)
                    throw new ServiceRateLimitException(ServiceRateLimitException.ReadRetryAfter(retryAfter));
                throw new HttpRequestException("WebSocket handshake was rejected by the service", ex, status);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is null || !GatewayUri.SameOrigin(request.RequestUri, origin))
                throw new HttpRequestException("Service negotiation attempted to leave the selected origin");
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
                return response;
            using (response)
                throw new ServiceRateLimitException(ServiceRateLimitException.ReadRetryAfter(response.Headers.RetryAfter));
        }
    }
}
