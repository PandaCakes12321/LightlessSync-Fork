using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.OAuth;

// Wires together the four internal oauth2 services
public sealed class OAuth2StateService : DisposableMediatorSubscriberBase
{
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly TokenProvider _tokenProvider;
    private readonly Lazy<ApiController> _apiController;

    private readonly OAuth2CapabilityProbe _capability;
    private readonly OAuth2SignInCoordinator _signIn;
    private readonly OAuth2TokenInspector _token;
    private readonly OAuth2UidDirectory _uid;

    public event Action<ServerStorage>? StateChanged;

    public OAuth2StateService(
        ILogger<OAuth2StateService> logger,
        LightlessMediator mediator,
        ServerConfigurationManager serverConfigurationManager,
        TokenProvider tokenProvider,
        Lazy<ApiController> apiController,
        OAuth2CapabilityProbe capability,
        OAuth2SignInCoordinator signIn,
        OAuth2TokenInspector token,
        OAuth2UidDirectory uid)
        : base(logger, mediator)
    {
        _serverConfigurationManager = serverConfigurationManager;
        _tokenProvider = tokenProvider;
        _apiController = apiController;
        _capability = capability;
        _signIn = signIn;
        _token = token;
        _uid = uid;

        // Check oauth2 compatibility when server config changes
        // (note, we don't check compat on startup, since all the UI
        // components that need it trigger the fetch themselves)
        Mediator.Subscribe<ActiveServerChangedMessage>(this, msg =>
        {
            var server = ResolveServerByUri(msg.ServerUrl);
            if (server is null) return;
            _capability.Invalidate(server);
            StateChanged?.Invoke(server);
        });

        _capability.Changed += RaiseStateChanged;
        _signIn.Changed += RaiseStateChanged;
        _uid.Changed += RaiseStateChanged;

        _signIn.SignedIn += OnSignedIn;

        // Refresh UIDs after reconnect
        _apiController.Value.OnConnected += OnApiConnected;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _capability.Changed -= RaiseStateChanged;
            _signIn.Changed -= RaiseStateChanged;
            _uid.Changed -= RaiseStateChanged;
            _signIn.SignedIn -= OnSignedIn;
            _apiController.Value.OnConnected -= OnApiConnected;
        }
        base.Dispose(disposing);
    }

    // Core of the oauth2 implementation: this checks all sorts of things,
    // and the UI is set up to understand these states and what buttons
    // to show the user to allow them to drive toward the `Linked` state
    public OAuth2UiState ComputeState(ServerStorage server)
    {
        if (!server.UseOAuth2) return OAuth2UiState.Disconnected;
        if (_signIn.IsSigningIn(server)) return OAuth2UiState.SigningIn;
        if (_capability.IsFetching(server)) return OAuth2UiState.Unknown;
        var cap = _capability.Get(server);
        if (cap is null) return OAuth2UiState.Unknown;
        if (cap.SupportsNone) return OAuth2UiState.Unsupported;
        if (!cap.SupportsAny) return OAuth2UiState.Unknown; // some provider still unknown, none supported yet
        if (string.IsNullOrEmpty(server.OAuthToken)) return OAuth2UiState.Disconnected;
        if (_token.IsStale(server)) return OAuth2UiState.Stale;
        var currentAuth = _uid.GetCurrentCharacterAuth(server);
        if (currentAuth is not { UID.Length: > 0 })
            return OAuth2UiState.LinkedNoUid;

        if (_uid.GetState(server) is UidFetchState.Loaded loaded
            && !loaded.Uids.Contains(currentAuth.UID, StringComparer.Ordinal))
            return OAuth2UiState.LinkedWrongUid;
        return OAuth2UiState.Linked;
    }

    // Below: delegates for the internal oauth2 services, so that most downstream deps
    // can just use this service instead of reaching into the sub-services
    public void EnsureCapabilityFetched(ServerStorage server) => _capability.Ensure(server);
    public void InvalidateCapability(ServerStorage server) => _capability.Invalidate(server);
    public OAuth2CapabilityInfo? GetCapability(ServerStorage server) => _capability.Get(server);

    public Task SignInAsync(ServerStorage server, OAuth2Provider provider, OAuth2UrlHandling urlHandling = OAuth2UrlHandling.OpenBrowser) => _signIn.Start(server, provider, urlHandling);
    public OAuth2SignInLink? GetPendingSignInLink(ServerStorage server) => _signIn.GetPendingLink(server);
    public void CancelSignIn(ServerStorage server) => _signIn.Cancel(server);
    public bool CancelSignIn(ServerStorage server, Guid attemptId) => _signIn.Cancel(server, attemptId);
    public OAuth2SignInConfirmation? GetPendingSignInConfirmation(ServerStorage server) => _signIn.GetPendingConfirmation(server);
    public bool ConfirmSignIn(ServerStorage server, Guid attemptId) => _signIn.Confirm(server, attemptId);
    public OAuth2SignInFailure? GetLastSignInFailure(ServerStorage server) => _signIn.LastFailure(server);

    public OAuth2Provider? GetLinkedProvider(ServerStorage server) => _token.Provider(server);
    public string? GetLinkedUsername(ServerStorage server) => _token.Username(server);

    public Task RefreshUidsAsync(ServerStorage server) => _uid.RefreshAsync(server);
    public IReadOnlyList<string>? GetCachedUids(ServerStorage server) => _uid.Get(server);
    public UidFetchState? GetUidFetchState(ServerStorage server) => _uid.GetState(server);
    public void SetUidForCurrentCharacter(ServerStorage server, string uid) => _uid.SetForCurrentCharacter(server, uid);
    public IReadOnlyList<string> GetCharactersUsingUid(ServerStorage server, string uid) => _uid.GetCharactersUsingUid(server, uid);
    public Authentication? GetCurrentCharacterAuth(ServerStorage server) => _uid.GetCurrentCharacterAuth(server);
    public void NotifyPanelVisible(ServerStorage server) => _uid.NotifyPanelVisible(server);

    public async Task RenewTokenAsync(ServerStorage server)
    {
        try
        {
            if (await _tokenProvider.TryUpdateOAuth2LoginTokenAsync(server, true).ConfigureAwait(false))
            {
                await _apiController.Value.CreateConnectionsAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            StateChanged?.Invoke(server);
        }
    }

    public void Unlink(ServerStorage server)
    {
        _signIn.OnUnlink(server);
        _capability.OnUnlink(server);
        _token.OnUnlink(server);
        _uid.OnUnlink(server);
        _serverConfigurationManager.InvalidateOAuthSession(server);
        StateChanged?.Invoke(server);
    }

    private void OnApiConnected()
    {
        var server = _serverConfigurationManager.CurrentServer;
        if (server is null || !server.UseOAuth2 || string.IsNullOrEmpty(server.OAuthToken))
            return;
        _ = _uid.RefreshAsync(server);
    }

    private Task OnSignedIn(ServerStorage server, OAuth2Provider provider)
    {
        if (!_serverConfigurationManager.SetupPending)
            _ = _apiController.Value.CreateConnectionsAsync();
        return Task.CompletedTask;
    }

    private ServerStorage? ResolveServerByUri(string serverUrl)
    {
        var urls = _serverConfigurationManager.GetServerApiUrls();
        for (var i = 0; i < urls.Length; i++)
        {
            if (string.Equals(urls[i], serverUrl, StringComparison.OrdinalIgnoreCase))
                return _serverConfigurationManager.GetServerByIndex(i);
        }
        return null;
    }

    private void RaiseStateChanged(ServerStorage server) => StateChanged?.Invoke(server);
}
