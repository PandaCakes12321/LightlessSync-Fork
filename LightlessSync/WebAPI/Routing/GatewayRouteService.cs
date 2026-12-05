using LightlessSync.API.Routing;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

namespace LightlessSync.WebAPI.Routing
{
    public sealed class GatewayRouteService
    {
        private static readonly TimeSpan SelectionGracePeriod = TimeSpan.FromMilliseconds(100);
        internal static readonly GatewayService[] Services =
        [
            new(new Uri("https://sync.lightless-sync.org/"),
            [
                new("prod-files1-fr", "France 1", new Uri("https://gateway1-fr.lightless-sync.org/")),
                new("prod-files2-fr", "France 2", new Uri("https://gateway2-fr.lightless-sync.org/")),
                new("prod-files1-uk", "United Kingdom 1", new Uri("https://gateway1-uk.lightless-sync.org/")),
                new("prod-files2-uk", "United Kingdom 2", new Uri("https://gateway2-uk.lightless-sync.org/")),
                new("prod-files1-us-east", "US East 1", new Uri("https://gateway1-us-east.lightless-sync.org/")),
                new("prod-files2-us-east", "US East 2", new Uri("https://gateway2-us-east.lightless-sync.org/")),
                new("prod-files1-us-west", "US West 1", new Uri("https://gateway1-us-west.lightless-sync.org/")),
                new("prod-files2-us-west", "US West 2", new Uri("https://gateway2-us-west.lightless-sync.org/")),
            ]),
        ];

        private readonly HttpClient _http;
        private readonly ILogger<GatewayRouteService> _logger;
        private readonly Dictionary<Uri, ServiceState> _states = [];

        private sealed class ServiceState(GatewayDiscovery discovery)
        {
            internal readonly GatewayDiscovery Discovery = discovery;
            internal readonly SemaphoreSlim SelectionLock = new(1, 1);
            internal readonly ConcurrentDictionary<Uri, DateTimeOffset> FailedUntil = new();
            internal ServiceRoute? Selected;
            internal string? LastFailure;
            internal string? LastSuccessfulGateway;
            internal GatewayEndpoint[] Approved = discovery.GetApproved();
        }

        public GatewayRouteService([FromKeyedServices(GatewayDirectory.HttpClientKey)] HttpClient http, ILogger<GatewayRouteService> logger)
            : this(Services, http, logger)
        {
        }

        internal GatewayRouteService(GatewayService[] services, HttpClient http,
            ILogger<GatewayRouteService> logger)
        {
            _http = http;
            _logger = logger;
            foreach (GatewayService service in services)
                _states.Add(service.ServiceUri, new ServiceState(new GatewayDiscovery(service, http)));
        }

        public async Task<ServiceRoute> SelectAsync(ServerStorage server, CancellationToken cancellationToken)
        {
            ServiceRoute direct = ServiceRoute.Direct(server.ServerUri);
            if (!server.EnableGateways)
                return direct;
            string? preferredGatewayId = server.PreferredGatewayId;
            if (!_states.TryGetValue(direct.BaseUri, out ServiceState? state))
            {
                if (preferredGatewayId is null)
                    return direct;
                throw new HttpRequestException("The selected gateway is not available for this service. Choose Automatic or another gateway.",
                    null, HttpStatusCode.ServiceUnavailable);
            }

            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await state.SelectionLock.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                ServiceRoute? selected = null;
                if (preferredGatewayId is null && !IsTemporarilyUnavailable(state, direct.BaseUri)
                    && await TryProbeRouteAsync(direct, deadline.Token).ConfigureAwait(false) is not null)
                    selected = direct;

                if (selected is null)
                {
                    await state.Discovery.RefreshAsync(deadline.Token).ConfigureAwait(false);
                    state.Approved = state.Discovery.GetApproved();
                    List<(ServiceRoute Route, int Priority)> candidates = [];
                    foreach (GatewayEndpoint endpoint in state.Approved)
                        if (preferredGatewayId is null
                            ? !IsTemporarilyUnavailable(state, endpoint.BaseUri)
                            : string.Equals(endpoint.Id, preferredGatewayId, StringComparison.Ordinal))
                            candidates.Add((new ServiceRoute(direct.ServiceUri, endpoint.BaseUri, endpoint.Id, endpoint.Name), endpoint.Priority));

                    if (preferredGatewayId is not null && candidates.Count == 0)
                    {
                        state.LastFailure = "The selected gateway is no longer available. Choose Automatic or another gateway.";
                        throw new HttpRequestException(state.LastFailure, null, HttpStatusCode.ServiceUnavailable);
                    }

                    selected = await ProbeCandidatesAsync(candidates, state, deadline.Token).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (selected is null)
                {
                    state.LastFailure = preferredGatewayId is null
                        ? "Couldn't connect to the service. Check your internet connection or try again later."
                        : "Couldn't connect through the selected gateway. Choose Automatic or another gateway, or try again later.";
                    throw new HttpRequestException(state.LastFailure, null, HttpStatusCode.ServiceUnavailable);
                }
                if (state.Selected != selected)
                    _logger.LogInformation("Selected service route {route} for {service}", selected.Name, direct.BaseUri);
                return state.Selected = selected;
            }
            finally
            {
                state.SelectionLock.Release();
            }
        }

        public void ConnectionSucceeded(ServiceRoute route)
        {
            if (!_states.TryGetValue(route.ServiceOrigin, out ServiceState? state))
                return;
            state.Selected = route;
            state.LastFailure = null;
            state.FailedUntil.TryRemove(route.BaseUri, out _);
            state.LastSuccessfulGateway = route.GatewayId;
        }

        private static bool IsTemporarilyUnavailable(ServiceState state, Uri origin)
            => state.FailedUntil.TryGetValue(origin, out DateTimeOffset until) && until > DateTimeOffset.UtcNow;

        public void ReportFailure(ServiceRoute route, Exception? exception)
        {
            if (!IsRouteFailure(exception) || !_states.TryGetValue(route.ServiceOrigin, out ServiceState? state))
                return;
            state.FailedUntil[route.BaseUri] = DateTimeOffset.UtcNow.AddSeconds(30 + Random.Shared.Next(15));
            state.LastFailure = route.IsDirect
                ? "Couldn't connect directly to the service."
                : $"Couldn't connect through {route.Name}.";
        }

        internal static bool IsRouteFailure(Exception? exception)
        {
            if (exception is null)
                return true;
            Stack<Exception> pending = new([exception]);
            bool networkFailure = false;
            while (pending.TryPop(out Exception? current))
            {
                if (current is LightlessAuthFailureException { Failure.Kind: not AuthFailureKind.Transient })
                    return false;
                HttpStatusCode? status = current switch
                {
                    LightlessAuthFailureException auth => auth.Failure.Status,
                    HttpRequestException http => http.StatusCode,
                    _ => null,
                };
                if (status is not (null or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
                    return false;
                networkFailure |= status is not null || current is HttpRequestException or TimeoutException or IOException
                    or System.Net.Sockets.SocketException or WebSocketException;
                if (current is AggregateException aggregate)
                {
                    foreach (Exception inner in aggregate.InnerExceptions)
                        pending.Push(inner);
                }
                else if (current.InnerException is { } inner)
                    pending.Push(inner);
            }
            return networkFailure;
        }

        public (ServiceRoute? Route, string? Failure) GetStatus(ServerStorage server)
        {
            return ServerConfigurationMaintenance.TryGetHttpBaseUri(server.ServerUri, out Uri origin)
                && _states.TryGetValue(origin, out ServiceState? state)
                ? (state.Selected, state.LastFailure) : (null, null);
        }

        public GatewayEndpoint[] GetApproved(ServerStorage server)
        {
            return ServerConfigurationMaintenance.TryGetHttpBaseUri(server.ServerUri, out Uri origin)
                && _states.TryGetValue(origin, out ServiceState? state) ? state.Approved : [];
        }

        private async Task<ServiceRoute?> ProbeCandidatesAsync(List<(ServiceRoute Route, int Priority)> candidates,
            ServiceState state, CancellationToken cancellationToken)
        {
            if (candidates.Count == 0)
                return null;

            bool IsPrevious(ServiceRoute route) => route == state.Selected
                || string.Equals(route.GatewayId, state.LastSuccessfulGateway, StringComparison.Ordinal);
            int previousIndex = candidates.FindIndex(candidate => IsPrevious(candidate.Route));
            if (previousIndex > 0)
            {
                var previous = candidates[previousIndex];
                candidates.RemoveAt(previousIndex);
                candidates.Insert(0, previous);
            }
            using CancellationTokenSource probes = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using SemaphoreSlim concurrency = new(4, 4);
            TaskCompletionSource available = new(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<(ServiceRoute Route, int Priority, double Milliseconds)?> ProbeAsync((ServiceRoute Route, int Priority) candidate)
            {
                bool entered = false;
                try
                {
                    await concurrency.WaitAsync(probes.Token).ConfigureAwait(false);
                    entered = true;
                    if (await TryProbeRouteAsync(candidate.Route, probes.Token).ConfigureAwait(false) is not { } latency)
                        return null;
                    available.TrySetResult();
                    return (candidate.Route, candidate.Priority, latency);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                finally
                {
                    if (entered)
                        concurrency.Release();
                }
            }

            var pending = Task.WhenAll(candidates.Select(ProbeAsync));
            await Task.WhenAny(pending, available.Task).ConfigureAwait(false);
            if (!pending.IsCompleted)
            {
                await Task.WhenAny(pending, Task.Delay(SelectionGracePeriod, cancellationToken)).ConfigureAwait(false);
                await probes.CancelAsync().ConfigureAwait(false);
            }
            var results = await pending.ConfigureAwait(false);
            double fastest = results.Min(result => result?.Milliseconds ?? double.MaxValue);
            ServiceRoute? best = null;
            (int Previous, int Priority, double Latency) bestScore = (int.MaxValue, int.MaxValue, double.MaxValue);
            foreach (var result in results)
            {
                if (result is not { } healthy || healthy.Milliseconds > fastest + SelectionGracePeriod.TotalMilliseconds)
                    continue;
                var score = (IsPrevious(healthy.Route) ? 0 : 1, healthy.Priority, healthy.Milliseconds);
                if (score.CompareTo(bestScore) >= 0)
                    continue;
                best = healthy.Route;
                bestScore = score;
            }
            return best;
        }

        private async Task<double?> TryProbeRouteAsync(ServiceRoute route, CancellationToken cancellationToken)
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if (!route.IsDirect)
                {
                    byte[] bytes = await ReadAsync(GatewayDirectory.StatusPath).ConfigureAwait(false);
                    GatewayStatusDto? status = JsonSerializer.Deserialize<GatewayStatusDto>(bytes, GatewayDirectory.JsonOptions);
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    if (status is null || status.Version != GatewayDirectory.Version || !string.Equals(status.GatewayId, route.GatewayId, StringComparison.Ordinal)
                        || status.ServiceUri != route.ServiceOrigin || status.Ready != GatewayCapabilities.All
                        || status.CheckedAt > now.AddSeconds(5) || now - status.CheckedAt > TimeSpan.FromSeconds(15))
                    {
                        _logger.LogDebug("Gateway status rejected for {origin}: identity, capabilities or freshness did not match", route.BaseUri);
                        return null;
                    }
                    await Task.WhenAll(GatewayDirectory.Roles.Keys.Where(role => !string.Equals(role, "hub", StringComparison.Ordinal))
                        .Select(role => ReadAsync(GatewayDirectory.ProbePrefix + role))).ConfigureAwait(false);
                }
                long start = Stopwatch.GetTimestamp();
                await ReadAsync(route.IsDirect ? "/health/ready" : GatewayDirectory.ProbePrefix + "hub").ConfigureAwait(false);
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Service route probe timed out for {origin}", route.BaseUri);
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or JsonException)
            {
                if (ex is not (OperationCanceledException or HttpRequestException))
                    _logger.LogDebug("Service route probe failed for {origin}: {failure}", route.BaseUri, ex.GetType().Name);
                return null;
            }

            async Task<byte[]> ReadAsync(string path)
            {
                try
                {
                    return await GatewayDiscovery.ReadPublicAsync(_http, new Uri(route.BaseUri, path), 4096, deadline.Token)
                        .ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    _logger.LogDebug("Service route probe failed for {origin} at {path}: HTTP {status}, transport {error}",
                        route.BaseUri, path, ex.StatusCode, ex.HttpRequestError);
                    throw;
                }
            }
        }
    }
}