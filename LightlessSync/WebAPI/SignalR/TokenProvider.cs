using LightlessSync.API.Routes;
using LightlessSync.API.Routing;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Notifications;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Routing;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net.Http.Headers;

namespace LightlessSync.WebAPI.SignalR;

public sealed class TokenProvider : IDisposable, IMediatorSubscriber
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly HttpClient _httpClient;
    private readonly ILogger<TokenProvider> _logger;
    private readonly ServerConfigurationManager _serverManager;
    private readonly TimeProvider _clock;
    private TokenState _tokenState = new();
    private readonly SemaphoreSlim _tokenUpdateLock = new(1, 1);

    private sealed class TokenState
    {
        internal readonly ConcurrentDictionary<JwtIdentifier, string> Tokens = new();
        internal readonly ConcurrentDictionary<JwtIdentifier, (AuthFailure Failure, long Started)> RetryDelays = new();
        internal readonly ConcurrentDictionary<JwtIdentifier, byte> RecoveryAttempts = new();
        internal JwtIdentifier? LastIdentifier;
    }

    public TokenProvider(ILogger<TokenProvider> logger, ServerConfigurationManager serverManager, DalamudUtilService dalamudUtil, LightlessMediator lightlessMediator,
        [FromKeyedServices(GatewayDirectory.HttpClientKey)] HttpClient httpClient, TimeProvider clock)
    {
        _logger = logger;
        _serverManager = serverManager;
        _dalamudUtil = dalamudUtil;
        Mediator = lightlessMediator;
        _httpClient = httpClient;
        _clock = clock;
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => ResetTokens());
        Mediator.Subscribe<DalamudLoginMessage>(this, _ => ResetTokens());
    }

    public LightlessMediator Mediator { get; }

    public void Dispose()
    {
        Mediator.UnsubscribeAll(this);
    }

    private void ResetTokens()
    {
        Volatile.Write(ref _tokenState, new TokenState());
    }

    private void ValidateTokenState(TokenState state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(state, Volatile.Read(ref _tokenState)))
            throw new InvalidOperationException("Authentication state changed during the token request");
    }

    private async Task<string> GetNewToken(
        TokenState state,
        JwtIdentifier identifier,
        string? renewalToken,
        CancellationToken ct,
        ServiceRoute route)
    {
        ValidateTokenState(state, ct);
        if (state.RetryDelays.TryGetValue(identifier, out var retry))
        {
            var remaining = retry.Failure.RetryAfter!.Value - _clock.GetElapsedTime(retry.Started);
            if (remaining > TimeSpan.Zero)
                throw new LightlessAuthFailureException(retry.Failure.Reason ?? "Authentication retry deferred",
                    retry.Failure with { RetryAfter = remaining });
            state.RetryDelays.TryRemove(identifier, out _);
        }

        var isRenewal = !string.IsNullOrEmpty(renewalToken);
        Uri tokenUri;
        string response = string.Empty;
        HttpResponseMessage result;

        try
        {
            // GetOrUpdateToken handles a rejected access-token renewal by trying fresh authentication.
            // Notify only if that fresh authentication fails, not before the fallback runs.
            if (!isRenewal)
            {
                _logger.LogDebug("GetNewToken: Requesting");

                if (!identifier.UseOAuth2)
                {
                    tokenUri = LightlessAuth.AuthFullPath(route.BaseUri);
                    var auth = identifier.SecretKeyOrOAuth.GetHash256();
                    using var content = new FormUrlEncodedContent(
                    [
                            new KeyValuePair<string, string>("auth", auth),
                            new KeyValuePair<string, string>("charaIdent", identifier.CharaHash),
                    ]);
                    result = await _httpClient.PostAsync(tokenUri, content, ct).ConfigureAwait(false);
                }
                else
                {
                    tokenUri = LightlessAuth.AuthWithOauthFullPath(route.BaseUri);
                    using HttpRequestMessage request = new(HttpMethod.Post, tokenUri);
                    request.Content = new FormUrlEncodedContent([
                        new KeyValuePair<string, string>("uid", identifier.UID),
                        new KeyValuePair<string, string>("charaIdent", identifier.CharaHash)
                        ]);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identifier.SecretKeyOrOAuth);
                    result = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
                }
            }
            else
            {
                _logger.LogDebug("GetNewToken: Renewal");

                tokenUri = LightlessAuth.RenewTokenFullPath(route.BaseUri);
                using HttpRequestMessage request = new(HttpMethod.Get, tokenUri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", renewalToken);
                result = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            }

            using var responseMessage = result;
            response = await responseMessage.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ValidateTokenState(state, ct);
            if (responseMessage.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                throw new ServiceRateLimitException(ServiceRateLimitException.ReadRetryAfter(responseMessage.Headers.RetryAfter));
            responseMessage.EnsureSuccessStatusCode();
            if (!ServerConfigurationMaintenance.TryReadOAuthToken(response, out var jwtToken))
            {
                throw new InvalidDataException("Server returned an unreadable authentication token");
            }

            var expirationClaim = jwtToken.Claims.SingleOrDefault(c => string.Equals(c.Type, "expiration_date", StringComparison.Ordinal));
            if (expirationClaim != null && long.TryParse(expirationClaim.Value, out var expirationTicks))
            {
                _logger.LogDebug("GetNewToken: Valid until {date}, ValidClaim until {date}", jwtToken.ValidTo,
                    new DateTime(expirationTicks, DateTimeKind.Utc));
            }
            else
            {
                _logger.LogDebug("GetNewToken: Valid until {date}", jwtToken.ValidTo);
            }

            var utcNow = _clock.GetUtcNow().UtcDateTime;
            var dateTimeMinus10 = utcNow.Subtract(TimeSpan.FromMinutes(10));
            var dateTimePlus10 = utcNow.Add(TimeSpan.FromMinutes(10));
            var tokenTime = jwtToken.ValidTo.Subtract(TimeSpan.FromHours(6));
            if (tokenTime <= dateTimeMinus10 || tokenTime >= dateTimePlus10)
            {
                RemoveRenewalToken(state, identifier, renewalToken);
                Mediator.Publish(NotificationAlerts.Required("Invalid system clock", "The clock of your computer is invalid. " +
                    "Lightless will not function properly if the time zone is not set correctly. " +
                    "Please set your computer's time zone correctly and keep your clock synchronized.",
                    NotificationType.Error));
                throw new InvalidOperationException($"JwtToken is behind DateTime.UtcNow, DateTime.UtcNow is possibly wrong. DateTime.UtcNow is {utcNow}, JwtToken.ValidTo is {jwtToken.ValidTo}");
            }

        }
        catch (HttpRequestException ex)
        {
            ValidateTokenState(state, ct);
            var reason = string.IsNullOrWhiteSpace(response) ? ex.Message : response;
            var failure = AuthFailureClassifier.FromException(ex, reason);
            if (failure.Kind == AuthFailureKind.Transient && failure.RetryAfter is not null)
                state.RetryDelays[identifier] = (failure, _clock.GetTimestamp());
            if (failure.Kind is AuthFailureKind.Invalidate or AuthFailureKind.Reject)
                RemoveRenewalToken(state, identifier, renewalToken);

            _logger.LogWarning(ex, "GetNewToken: Failure to get token");
            if (!isRenewal && failure.Kind is AuthFailureKind.Invalidate or AuthFailureKind.Reject)
                Mediator.Publish(NotificationAlerts.Required("Sign-in failed", "Couldn't sign in to Lightless. Open Lightless (/light) to see the error.",
                NotificationType.Error));
            throw new LightlessAuthFailureException(reason, failure, ex);
        }
        return response;
    }

    private static void RemoveRenewalToken(TokenState state, JwtIdentifier identifier, string? renewalToken)
    {
        if (!string.IsNullOrEmpty(renewalToken))
        {
            state.Tokens.TryRemove(new KeyValuePair<JwtIdentifier, string>(identifier, renewalToken));
        }
    }

    internal bool TryRecoverAccessToken(JwtIdentifier identifier, string rejectedToken)
    {
        var state = Volatile.Read(ref _tokenState);
        if (!state.Tokens.TryGetValue(identifier, out var cachedToken)
            || !string.Equals(cachedToken, rejectedToken, StringComparison.Ordinal)
            || !state.RecoveryAttempts.TryAdd(identifier, 0))
            return false;

        return state.Tokens.TryRemove(new KeyValuePair<JwtIdentifier, string>(identifier, rejectedToken));
    }

    internal void ConnectionSucceeded(JwtIdentifier identifier)
    {
        Volatile.Read(ref _tokenState).RecoveryAttempts.TryRemove(identifier, out _);
    }

    internal JwtIdentifier? GetIdentifier(ServerStorage server)
    {
        var state = Volatile.Read(ref _tokenState);
        JwtIdentifier jwtIdentifier;
        try
        {
            var playerIdentifier = _dalamudUtil.GetPlayerNameHashed();

            if (string.IsNullOrEmpty(playerIdentifier))
            {
                var cachedIdentifier = state.LastIdentifier;
                var canUseCached = cachedIdentifier is not null && IsIdentifierCurrentForServer(cachedIdentifier, server);
                _logger.LogTrace("GetIdentifier: PlayerIdentifier was null, using cached identifier: {hasIdentifier}", canUseCached);
                return canUseCached ? cachedIdentifier : null;
            }

            if (server.UseOAuth2)
            {
                var (OAuthToken, UID) = _serverManager.GetOAuth2(server, out _, out _)
                    ?? throw new InvalidOperationException("Requested OAuth2 but received null");

                jwtIdentifier = new(server.ServerUri,
                    playerIdentifier,
                    UID, OAuthToken, UseOAuth2: true);
            }
            else
            {
                var secretKey = _serverManager.GetSecretKey(server, out _)
                    ?? throw new InvalidOperationException("Requested SecretKey but received null");

                jwtIdentifier = new(server.ServerUri,
                                    playerIdentifier,
                                    string.Empty,
                                    secretKey,
                                    UseOAuth2: false);
            }
            state.LastIdentifier = jwtIdentifier;
        }
        catch (Exception ex)
        {
            state.LastIdentifier = null;
            _logger.LogWarning(ex, "GetIdentifier: Could not get JwtIdentifier, aborting current token request");
            return null;
        }

        _logger.LogDebug("GetIdentifier: Using identifier for {apiUrl}, UID {uid}, character {character}", jwtIdentifier.ApiUrl, jwtIdentifier.UID, jwtIdentifier.CharaHash);
        return jwtIdentifier;
    }

    internal static bool IsIdentifierCurrentForServer(JwtIdentifier identifier, ServerStorage server)
    {
        if (!string.Equals(identifier.ApiUrl, server.ServerUri, StringComparison.OrdinalIgnoreCase)
            || identifier.UseOAuth2 != server.UseOAuth2)
            return false;

        if (identifier.UseOAuth2)
            return server.IsCurrentOAuthToken(identifier.SecretKeyOrOAuth);

        return true;
    }

    internal async Task<string> GetOrUpdateToken(JwtIdentifier identifier, CancellationToken ct, ServiceRoute route)
    {
        var state = Volatile.Read(ref _tokenState);
        ValidateTokenState(state, ct);
        route.ValidateService(identifier.ApiUrl);
        if (TryGetReusableToken(state, identifier, duringRenewal: false, out var cachedToken))
            return cachedToken;

        if (!_tokenUpdateLock.Wait(0, ct))
        {
            if (TryGetReusableToken(state, identifier, duringRenewal: true, out cachedToken))
                return cachedToken;
            await _tokenUpdateLock.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            ValidateTokenState(state, ct);
            string? renewalToken = null;
            if (state.Tokens.TryGetValue(identifier, out var token))
            {
                if (!ServerConfigurationMaintenance.TryReadOAuthToken(token, out var jwt))
                {
                    _logger.LogWarning("GetOrUpdate: Cached token is unreadable, requesting a new token");
                    state.Tokens.TryRemove(new KeyValuePair<JwtIdentifier, string>(identifier, token));
                }
                else
                {
                    var action = ConnectionRecoveryPolicy.GetCachedAccessTokenAction(jwt.ValidTo, _clock.GetUtcNow().UtcDateTime);
                    if (action == CachedAccessTokenAction.UseCurrent)
                    {
                        return token;
                    }

                    if (action == CachedAccessTokenAction.RequestNew)
                    {
                        _logger.LogDebug("GetOrUpdate: Cached token expired, requesting a new token");
                        state.Tokens.TryRemove(new KeyValuePair<JwtIdentifier, string>(identifier, token));
                    }
                    else
                    {
                        _logger.LogDebug(
                            "GetOrUpdate: Cached token requires renewal, token valid to: {valid}, UtcTime is {utcTime}",
                            jwt.ValidTo, _clock.GetUtcNow().UtcDateTime);
                        renewalToken = token;
                    }
                }
            }
            else
            {
                _logger.LogDebug("GetOrUpdate: Did not find token in cache, requesting a new one");
            }

            _logger.LogTrace("GetOrUpdate: Getting new token");
            string updatedToken;
            try
            {
                updatedToken = await GetNewToken(state, identifier, renewalToken, ct, route).ConfigureAwait(false);
            }
            catch (LightlessAuthFailureException ex) when (renewalToken is not null
                && ex.Failure.Kind == AuthFailureKind.Transient && ex.Failure.RetryAfter is not null
                && ex.Failure.Status != System.Net.HttpStatusCode.Conflict
                && TryGetReusableToken(state, identifier, duringRenewal: true, out cachedToken))
            {
                return cachedToken;
            }
            catch (LightlessAuthFailureException ex) when (renewalToken is not null &&
                                                            ConnectionRecoveryPolicy
                                                                .ShouldRequestNewAccessTokenAfterRenewalFailure(ex.Failure))
            {
                _logger.LogInformation(
                    "Access-token renewal was rejected; requesting a new token with the login credential");
                state.Tokens.TryRemove(new KeyValuePair<JwtIdentifier, string>(identifier, renewalToken));
                updatedToken = await GetNewToken(state, identifier, renewalToken: null, ct, route).ConfigureAwait(false);
            }

            ValidateTokenState(state, ct);
            state.Tokens[identifier] = updatedToken;
            return updatedToken;
        }
        finally
        {
            _tokenUpdateLock.Release();
        }
    }

    private bool TryGetReusableToken(TokenState state, JwtIdentifier identifier, bool duringRenewal, out string token)
    {
        if (state.Tokens.TryGetValue(identifier, out token!)
            && ReferenceEquals(state, Volatile.Read(ref _tokenState))
            && ServerConfigurationMaintenance.TryReadOAuthToken(token, out var jwt))
        {
            var utcNow = _clock.GetUtcNow().UtcDateTime;
            if (ConnectionRecoveryPolicy.GetCachedAccessTokenAction(jwt.ValidTo, utcNow) == CachedAccessTokenAction.UseCurrent)
                return true;
            if (!ConnectionRecoveryPolicy.CanKeepAccessToken(jwt.ValidTo, utcNow))
                return false;
            return duringRenewal || (state.RetryDelays.TryGetValue(identifier, out var retry)
                && _clock.GetElapsedTime(retry.Started) < retry.Failure.RetryAfter!.Value);
        }
        return false;
    }

    public async Task<bool> TryUpdateOAuth2LoginTokenAsync(ServerStorage currentServer, bool forced = false,
        CancellationToken cancellationToken = default, ServiceRoute? route = null)
    {
        await _tokenUpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await TryUpdateOAuth2LoginTokenCoreAsync(currentServer, forced, cancellationToken, route).ConfigureAwait(false);
        }
        finally
        {
            _tokenUpdateLock.Release();
        }
    }

    private async Task<bool> TryUpdateOAuth2LoginTokenCoreAsync(ServerStorage currentServer, bool forced,
        CancellationToken cancellationToken, ServiceRoute? route)
    {
        var oauthToken = currentServer.OAuthToken;
        if (string.IsNullOrEmpty(oauthToken)) return false;

        if (!ServerConfigurationMaintenance.TryReadOAuthToken(oauthToken, out var jwt))
        {
            if (currentServer.TryReplaceOAuthToken(oauthToken, replacementToken: null))
            {
                _serverManager.Save();
            }
            return false;
        }

        var utcNow = _clock.GetUtcNow().UtcDateTime;
        var action = ConnectionRecoveryPolicy.GetOAuthLoginTokenAction(jwt.ValidTo, utcNow, forced);
        if (action == OAuthLoginTokenAction.UseCurrent)
        {
            return true;
        }

        if (action == OAuthLoginTokenAction.Reauthenticate)
        {
            return false;
        }

        route ??= await _serverManager.GetRouteAsync(currentServer.ServerUri, cancellationToken).ConfigureAwait(false);
        route.ValidateService(currentServer.ServerUri);
        var tokenUri = LightlessAuth.RenewOAuthTokenFullPath(route.BaseUri);
        using HttpRequestMessage request = new(HttpMethod.Post, tokenUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", oauthToken);

        bool CanContinueWithCurrent(AuthFailure failure)
        {
            return ConnectionRecoveryPolicy.CanUseExistingOAuthLoginToken(jwt.ValidTo, _clock.GetUtcNow().UtcDateTime, forced, failure);
        }

        try
        {
            using var result = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await result.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!currentServer.IsCurrentOAuthToken(oauthToken))
            {
                return HasReadableOAuthToken(currentServer);
            }

            if (!result.IsSuccessStatusCode)
            {
                _logger.LogWarning("Could not renew OAuth2 Login token, error code {error}", result.StatusCode);
                var failure = AuthFailureClassifier.FromResponse(result.StatusCode, body,
                    AuthFailureContext.OAuthMaintenanceEndpoint);
                if (failure.ShouldInvalidateOAuthSession)
                {
                    return KeepNewerOAuthTokenOrInvalidate(currentServer, oauthToken);
                }

                if (CanContinueWithCurrent(failure))
                {
                    _logger.LogWarning(
                        "OAuth2 login token renewal was unavailable; continuing with the current valid token");
                    return true;
                }

                return false;
            }

            if (!ServerConfigurationMaintenance.TryReadOAuthToken(body, out _))
            {
                _logger.LogWarning("Could not renew OAuth2 Login token, service returned an unreadable token");
                var failure = new AuthFailure(AuthFailureKind.Transient, result.StatusCode,
                    "Unreadable OAuth login token response");
                return CanContinueWithCurrent(failure);
            }

            if (!currentServer.IsCurrentOAuthToken(oauthToken))
            {
                return HasReadableOAuthToken(currentServer);
            }

            if (!currentServer.TryReplaceOAuthToken(oauthToken, body))
            {
                return HasReadableOAuthToken(currentServer);
            }

            _serverManager.Save();
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            if (!currentServer.IsCurrentOAuthToken(oauthToken))
            {
                return HasReadableOAuthToken(currentServer);
            }

            var failure = ex is OperationCanceledException
                ? new AuthFailure(AuthFailureKind.Transient, null, "OAuth login token renewal timed out")
                : AuthFailureClassifier.FromException(ex, context: AuthFailureContext.OAuthMaintenanceEndpoint);
            if (CanContinueWithCurrent(failure))
            {
                _logger.LogWarning(ex, "OAuth2 login token renewal failed; continuing with the current valid token");
                return true;
            }

            return false;
        }
    }

    private bool KeepNewerOAuthTokenOrInvalidate(ServerStorage server, string expectedToken)
    {
        if (!_serverManager.TryInvalidateOAuthSession(server, expectedToken))
        {
            return HasReadableOAuthToken(server);
        }

        return false;
    }

    private static bool HasReadableOAuthToken(ServerStorage server)
        => ServerConfigurationMaintenance.TryReadOAuthToken(server.OAuthToken, out _);

}
