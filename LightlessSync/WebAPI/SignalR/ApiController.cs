using Dalamud.Utility;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.API.Dto.Chat;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.User;
using LightlessSync.API.SignalR;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Notifications;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Utils;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI.Routing;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;

namespace LightlessSync.WebAPI;

#pragma warning disable MA0040
public sealed partial class ApiController : DisposableMediatorSubscriberBase, ILightlessHub
{
    private enum InboundRouteKind
    {
        PairShard,
        GroupShard
    }

    private sealed record InboundDispatchItem(
        ConnectionInboundCallbackScope Scope,
        long Sequence,
        InboundRouteKind RouteKind,
        string? ShardKey,
        string Description,
        Action Action);

    private sealed record ShardedInboundWorkItem(
        ConnectionInboundCallbackScope Scope,
        InboundRouteKind RouteKind,
        string ShardKey,
        string Description,
        Action Action);

    private sealed class InboundShard
    {
        public InboundShard()
        {
            Channel = System.Threading.Channels.Channel.CreateUnbounded<ShardedInboundWorkItem>(new UnboundedChannelOptions()
            {
                SingleReader = true,
                SingleWriter = false
            });
        }

        public Channel<ShardedInboundWorkItem> Channel { get; }
    }

    private sealed class ConnectionOperation
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task CancellationCompletion { get; set; } = Task.CompletedTask;
    }

    /// <summary>
    /// TransportHandle represents a physical SignalR connection. It allows other methods
    /// to ask 'which hub produced this callback?' by checking reference equality. That
    /// allows us to avoid (in a fairly concise way) subtle ordering bugs like:
    /// (1) old hub connection enqueues a handler, (2) we reconnect, (3) handler is fired.
    /// With TransportHandle, (3) can determine 'that's not my current handle anymore, ignore it.'
    ///
    /// And most importantly of all, it hides that complexity from downstream consumers
    /// like Lightfinder and Temp Sync.
    /// </summary>
    private sealed class TransportHandle
    {
        private readonly ApiController _owner;
        private readonly Func<Exception?, Task> _closed;
        private readonly Func<Exception?, Task> _reconnecting;
        private readonly Func<string?, Task> _reconnected;
        private ConnectionInboundCallbackScope? _callbacks;
        private bool _attached = true;

        public TransportHandle(
            ApiController owner,
            HubConnection hub,
            ServerStorage server,
            HubAuthentication authentication)
        {
            _owner = owner;
            Hub = hub;
            Server = server;
            Authentication = authentication;
            _closed = OnClosed;
            _reconnecting = OnReconnecting;
            _reconnected = OnReconnected;
            Hub.Closed += _closed;
            Hub.Reconnecting += _reconnecting;
            Hub.Reconnected += _reconnected;
        }

        public HubConnection Hub { get; }
        public ServerStorage Server { get; }
        public HubAuthentication Authentication { get; }
        public bool SupportsAuthenticationRefresh { get; set; }
        public ServiceRoute Route => Authentication.Route;
        public JwtIdentifier Identifier => Authentication.Identifier;

        public ConnectionInboundCallbackScope? Callbacks => _callbacks;

        public void InstallCallbacks(ConnectionInboundCallbackScope callbacks)
        {
            _callbacks?.Retire();
            _callbacks = callbacks;
        }

        public void RetireCallbacks()
        {
            _callbacks?.Retire();
            _callbacks = null;
        }

        public void DetachHandlers()
        {
            if (!_attached)
                return;

            _attached = false;
            RetireCallbacks();
            Hub.Closed -= _closed;
            Hub.Reconnecting -= _reconnecting;
            Hub.Reconnected -= _reconnected;
        }

        private Task OnClosed(Exception? exception)
        {
            _ = _owner.LightlessHubOnClosedAsync(this, exception);
            return Task.CompletedTask;
        }

        private Task OnReconnecting(Exception? exception)
        {
            _ = _owner.LightlessHubOnReconnectingAsync(this, exception);
            return Task.CompletedTask;
        }

        private Task OnReconnected(string? connectionId)
        {
            _ = _owner.LightlessHubOnReconnectedAsync(this);
            return Task.CompletedTask;
        }
    }

    public const string MainServer = "Follow the light (Official Central Server)";
    public const string MainServiceUri = "wss://sync.lightless-sync.org";
    private static readonly TimeSpan ConnectionAttemptTimeout = TimeSpan.FromSeconds(60);
    private const int PairInboundShardCount = 8;
    private const int GroupInboundShardCount = 4;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly HubFactory _hubFactory;
    private readonly PairManager _pairManager;
    private readonly PairPauseService _pauseService;
    private readonly ServerConfigurationManager _serverManager;
    private readonly ApiConnectionSessionSource _connectionSessionSource;
    private readonly IntonerLayoutCatalogService _intonerLayoutCatalog;
    private readonly TokenProvider _tokenProvider;
    private readonly GatewayRouteService _routes;
    private readonly Channel<InboundDispatchItem> _inboundDispatchChannel = Channel.CreateUnbounded<InboundDispatchItem>(new UnboundedChannelOptions()
    {
        SingleReader = true,
        SingleWriter = false
    });
    private readonly InboundShard[] _pairInboundShards = [.. Enumerable.Range(0, PairInboundShardCount).Select(static _ => new InboundShard())];
    private readonly InboundShard[] _groupInboundShards = [.. Enumerable.Range(0, GroupInboundShardCount).Select(static _ => new InboundShard())];
    private readonly InboundShard[] _inboundShards;
    private readonly ConcurrentDictionary<string, long> _groupDeleteSequenceByGid = new(StringComparer.Ordinal);
    private readonly Lock _inboundDispatchLock = new();
    private readonly Lock _connectionLock = new();
    private readonly SemaphoreSlim _connectionLifecycleSem = new(1, 1);
    private readonly ReaderWriterLockSlim _inboundExecutionLock = new(LockRecursionPolicy.NoRecursion);
    private readonly SortedDictionary<long, InboundDispatchItem> _pendingDispatchItems = new();
    private readonly CancellationTokenSource _inboundWorkCts = new();
    private readonly Task[] _inboundWorkerTasks;
    private readonly ManualResetEventSlim _inboundDispatchEnabled = new(initialState: true);
    private ConnectionOperation? _activeConnectionOperation;
    private ConnectionDto? _connectionDto;
    private bool _doNotNotifyOnNextInfo = false;
    private volatile TransportHandle? _transport;
    private HubConnection? _lightlessHub => _transport?.Hub;
    private ServerState _serverState;
    private long _inboundMessageSequence;
    private long _nextInboundSequenceToDispatch = 1;
    private readonly AsyncLocal<ConnectionInboundCallbackScope?> _executingInboundScope = new();
    private int _pairReseedRequested;
    private int _pairReseedRunning;
    private CensusUpdateMessage? _lastCensus;
    private IReadOnlyList<ZoneChatChannelInfoDto> _zoneChatChannels = Array.Empty<ZoneChatChannelInfoDto>();
    private IReadOnlyList<GroupChatChannelInfoDto> _groupChatChannels = Array.Empty<GroupChatChannelInfoDto>();
    private event Action<ChatMessageDto>? ChatMessageReceived;

    public ApiController(ILogger<ApiController> logger, HubFactory hubFactory, DalamudUtilService dalamudUtil,
        PairManager pairManager, PairPauseService pauseService, ServerConfigurationManager serverManager, LightlessMediator mediator,
        ApiConnectionSessionSource connectionSessionSource, IntonerLayoutCatalogService intonerLayoutCatalog,
        TokenProvider tokenProvider, GatewayRouteService routes,
        NotificationService lightlessNotificationService) : base(logger, mediator)
    {
        _hubFactory = hubFactory;
        _dalamudUtil = dalamudUtil;
        _pairManager = pairManager;
        _pauseService = pauseService;
        _serverManager = serverManager;
        _connectionSessionSource = connectionSessionSource;
        _intonerLayoutCatalog = intonerLayoutCatalog;
        _tokenProvider = tokenProvider;
        _routes = routes;
        _inboundShards = [.. _pairInboundShards, .. _groupInboundShards];

        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => DalamudUtilOnLogIn());
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => DalamudUtilOnLogOut());
        Mediator.Subscribe<CyclePauseMessage>(this, (msg) => _ = CyclePauseAsync(new PairUniqueIdentifier(msg.UserData.UID)));
        Mediator.Subscribe<CensusUpdateMessage>(this, (msg) => _lastCensus = msg);
        Mediator.Subscribe<PauseMessage>(this, (msg) => _ = PauseAsync(msg.UserData));
        Mediator.Subscribe<UnpauseMessage>(this, (msg) => _ = UnpauseAsync(msg.UserData));
        Mediator.Subscribe<RequestApplyMoodlesMessage>(this, msg => _ = RequestApplyMoodles(msg.target, msg.data));
        Mediator.Subscribe<LightlessConfigurationSavedMessage>(this, (_) => OnLightlessConfigurationSaved());
        Mediator.Subscribe<ActiveServerChangedMessage>(this, _ => OnActiveServerChanged());

        ServerState = ServerState.Offline;
        List<Task> inboundWorkerTasks = new(_inboundShards.Length + 1)
        {
            Task.Run(() => ProcessInboundDispatchAsync(_inboundWorkCts.Token), _inboundWorkCts.Token)
        };
        foreach (var shard in _inboundShards)
        {
            inboundWorkerTasks.Add(Task.Run(() => ProcessInboundShardAsync(shard, _inboundWorkCts.Token), _inboundWorkCts.Token));
        }
        _inboundWorkerTasks = [.. inboundWorkerTasks];

        if (_dalamudUtil.IsLoggedIn)
        {
            DalamudUtilOnLogIn();
        }
    }

    public string AuthFailureMessage { get; private set; } = string.Empty;

    public Version CurrentClientVersion => _connectionDto?.CurrentClientVersion ?? new Version(0, 0, 0);

    public DefaultPermissionsDto? DefaultPermissions => _connectionDto?.DefaultPreferredPermissions ?? null;
    public string DisplayName => _connectionDto?.User.AliasOrUID ?? string.Empty;

    public bool HasVanity => _connectionDto?.HasVanity ?? false;
    public bool IsAdmin => _connectionDto?.IsAdmin ?? false;
    public bool IsModerator => _connectionDto?.IsModerator ?? false;
    public bool IsModeratorOrAdmin => IsAdmin || IsModerator;
    public string TextColorHex => _connectionDto?.TextColorHex ?? string.Empty;
    public string TextGlowColorHex => _connectionDto?.TextGlowColorHex ?? string.Empty;

    public bool IsConnected => ServerState == ServerState.Connected;
    public string? ConnectedServiceUri => ConnectionSession?.ServiceUri;

    /// <summary>
    /// A fully ready API connection, if any has been established.
    ///
    /// Users of the session need to be aware that every operation can throw an
    /// OperationCanceledException, if the underlying connection is replaced
    /// or disconnected.
    /// </summary>
    internal ApiConnectionSession? ConnectionSession => _connectionSessionSource.Current;

    internal bool IsCurrentConnectionSession(ApiConnectionSession session)
        => _connectionSessionSource.IsCurrent(session);

    public bool IsCurrentVersion => (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0)) >= (_connectionDto?.CurrentClientVersion ?? new Version(0, 0, 0, 0));

    public int OnlineUsers => SystemInfoDto.OnlineUsers;

    public bool ServerAlive => ServerState is ServerState.Connected or ServerState.RateLimited or ServerState.Unauthorized or ServerState.Disconnected;

    public ServerInfo ServerInfo => _connectionDto?.ServerInfo ?? new ServerInfo();
    public ServerCapabilitiesDto ServerCapabilities => _connectionDto?.ServerCapabilities ?? new ServerCapabilitiesDto();

    public ServerState ServerState
    {
        get => _serverState;
        private set
        {
            Logger.LogDebug("New ServerState: {value}, prev ServerState: {_serverState}", value, _serverState);
            if (_serverState != value)
            {
                _serverStateChangedAt = DateTimeOffset.UtcNow;
            }
            _serverState = value;
        }
    }

    private DateTimeOffset _serverStateChangedAt = DateTimeOffset.UtcNow;
    private System.Net.HttpStatusCode? _lastFailureStatus;
    private string? _lastFailureReason;
    private DateTimeOffset? _lastFailureAt;

    private void RecordFailure(System.Net.HttpStatusCode? status, string? reason)
    {
        _lastFailureStatus = status;
        _lastFailureReason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        _lastFailureAt = DateTimeOffset.UtcNow;
    }

    private void ClearFailureRecord()
    {
        _lastFailureStatus = null;
        _lastFailureReason = null;
        _lastFailureAt = null;
    }

    // Used if the server doesn't give us a body
    private static string DefaultFailureReason(AuthFailureKind kind, string? fallback)
        => kind switch
        {
            AuthFailureKind.Reject => "Account not accepted",
            AuthFailureKind.Invalidate => "Unauthorized",
            _ => fallback ?? "Unknown",
        };

    // Note: called per-frame on diagnostic tab
    public AuthDiagnosticSnapshot GetAuthDiagnosticSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        return new AuthDiagnosticSnapshot(
            ServerState: ServerState,
            TimeInServerState: now - _serverStateChangedAt,
            LastFailureStatus: _lastFailureStatus,
            LastFailureReason: _lastFailureReason,
            TimeSinceLastFailure: _lastFailureAt is { } at ? now - at : null);
    }

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        var snapshot = GetAuthDiagnosticSnapshot();
        return new Dictionary<string, object?>
        {
            ["serverState"] = ServerState.ToString(),
            ["serverStateForSeconds"] = (int)snapshot.TimeInServerState.TotalSeconds,
            ["lastFailureStatus"] = snapshot.LastFailureStatus?.ToString(),
            ["lastFailureReason"] = snapshot.LastFailureReason,
            ["lastFailureSecondsAgo"] = snapshot.TimeSinceLastFailure is { } since ? (int)since.TotalSeconds : (object?)null,
            ["authFailureMessage"] = string.IsNullOrEmpty(AuthFailureMessage) ? null : AuthFailureMessage,
            ["onlineUsers"] = OnlineUsers,
            ["isCurrentVersion"] = IsCurrentVersion,
            ["serverExpectedVersion"] = CurrentClientVersion.ToString(),
            ["hasModifiedGameFiles"] = _dalamudUtil.HasModifiedGameFiles,
            ["isLodEnabled"] = _dalamudUtil.IsLodEnabled,
        };
    }

    public SystemInfoDto SystemInfoDto { get; private set; } = new();

    public IReadOnlyList<ZoneChatChannelInfoDto> ZoneChatChannels => _zoneChatChannels;
    public IReadOnlyList<GroupChatChannelInfoDto> GroupChatChannels => _groupChatChannels;
    public string UID => _connectionDto?.User.UID ?? string.Empty;

    public event Action? OnConnected;
    /// <summary>
    /// Subscribe to the current and new ApiConnectionSession. subscriber will be *immediately invoked*
    /// with either the current session (if one is ready) or null if not. subscriber will also be invoked
    /// when the session changes in the future.
    ///
    /// We don't use a normal `event` because it would be weird to write code like:
    /// <code>
    ///     ApiController.OnSession += HandleSession;
    /// </code>
    /// and have HandleSession get invoked *as part of that statement*.
    /// </summary>
    internal void SubscribeConnectionSession(Action<ApiConnectionSession?> subscriber)
        => _connectionSessionSource.Subscribe(subscriber);

    internal void UnsubscribeConnectionSession(Action<ApiConnectionSession?> subscriber)
        => _connectionSessionSource.Unsubscribe(subscriber);

    public async Task<bool> CheckClientHealth()
    {
        ApiConnectionSession? session = ConnectionSession;
        try
        {
            return session is not null
                && await CheckClientHealthAsync(session, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Client health check failed.");
            return false;
        }
    }

    private static Task<bool> CheckClientHealthAsync(ApiConnectionSession session, CancellationToken cancellationToken)
        => session.InvokeAsync<bool>(nameof(CheckClientHealth), [], cancellationToken);

    public async Task RefreshChatChannelsAsync()
    {
        ApiConnectionSession? session = ConnectionSession;
        if (session is null)
            return;

        await Task.WhenAll(
            GetZoneChatChannelsAsync(session, CancellationToken.None),
            GetGroupChatChannelsAsync(session, CancellationToken.None)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ZoneChatChannelInfoDto>> GetZoneChatChannelsAsync()
    {
        ApiConnectionSession? session = ConnectionSession;
        if (session is null)
            return _zoneChatChannels;

        return await GetZoneChatChannelsAsync(session, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GroupChatChannelInfoDto>> GetGroupChatChannelsAsync()
    {
        ApiConnectionSession? session = ConnectionSession;
        if (session is null)
            return _groupChatChannels;

        return await GetGroupChatChannelsAsync(session, CancellationToken.None).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<ZoneChatChannelInfoDto>> GetZoneChatChannelsAsync(
        ApiConnectionSession session,
        CancellationToken cancellationToken)
    {
        var channels = await session.InvokeAsync<IReadOnlyList<ZoneChatChannelInfoDto>>(
            nameof(ILightlessHub.GetZoneChatChannels),
            [],
            cancellationToken).ConfigureAwait(false);
        lock (_connectionLock)
        {
            if (ReferenceEquals(ConnectionSession, session))
                _zoneChatChannels = channels;
        }

        return channels;
    }

    internal async Task<IReadOnlyList<GroupChatChannelInfoDto>> GetGroupChatChannelsAsync(
        ApiConnectionSession session,
        CancellationToken cancellationToken)
    {
        var channels = await session.InvokeAsync<IReadOnlyList<GroupChatChannelInfoDto>>(
            nameof(ILightlessHub.GetGroupChatChannels),
            [],
            cancellationToken).ConfigureAwait(false);
        lock (_connectionLock)
        {
            if (ReferenceEquals(ConnectionSession, session))
                _groupChatChannels = channels;
        }

        return channels;
    }

    Task<IReadOnlyList<ZoneChatChannelInfoDto>> ILightlessHub.GetZoneChatChannels()
        => GetZoneChatChannelsAsync();

    Task<IReadOnlyList<GroupChatChannelInfoDto>> ILightlessHub.GetGroupChatChannels()
        => GetGroupChatChannelsAsync();

    public Task CreateConnectionsAsync()
        => RunConnectionOperationAsync(CreateConnectionsCoreAsync);

    internal Task SetConnectionPausedAsync(bool paused)
    {
        var server = _serverManager.CurrentServer;
        if (server.FullPause != paused)
        {
            server.FullPause = paused;
            _serverManager.Save();
        }
        return CreateConnectionsAsync();
    }

    private async Task RunConnectionOperationAsync(
        Func<CancellationToken, Task> operation,
        TransportHandle? origin = null,
        ConnectionDisconnectReason retiredReason = ConnectionDisconnectReason.SessionEnded)
    {
        if (_inboundWorkCts.IsCancellationRequested)
            return;

        CancellationTokenSource operationCts;
        ConnectionOperation connectionOperation;
        TransportHandle? transportToDispose;
        ApiConnectionSession? endedSession;
        Task supersededOperationCancellation = Task.CompletedTask;
        Task sessionRetirement = Task.CompletedTask;
        _inboundExecutionLock.EnterWriteLock();
        try
        {
            lock (_connectionLock)
            {
                if (origin is not null && !ReferenceEquals(origin, _transport))
                    return;

                if (_activeConnectionOperation is { } superseded)
                {
                    superseded.CancellationCompletion = superseded.Cancellation.CancelAsync();
                    supersededOperationCancellation = superseded.CancellationCompletion;
                }
                transportToDispose = origin is null ? _transport : null;
                if (transportToDispose is not null)
                {
                    _transport = null;
                    transportToDispose.DetachHandlers(); // clear handlers now
                }

                connectionOperation = new ConnectionOperation();
                operationCts = connectionOperation.Cancellation;
                _activeConnectionOperation = connectionOperation;
                endedSession = ConnectionSession;
                if (endedSession is not null)
                {
                    sessionRetirement = endedSession.End();
                    _connectionSessionSource.SetCurrent(session: null);
                }
            }

            if (endedSession is not null && retiredReason != ConnectionDisconnectReason.PluginUnload)
                _pairManager.ClearTemporaryPairs(TemporarySyncChangeReason.SessionEnded);
        }
        finally
        {
            _inboundExecutionLock.ExitWriteLock();
        }

        var acquiredSemaphore = false;
        try
        {
            // dispose a claimed transport first so its pending calls cannot block the lifecycle lock
            await ShutdownSequence.RunAsync(
                    () => Task.WhenAll(supersededOperationCancellation, sessionRetirement),
                    transportToDispose is null ? null : () => DisposeTransportAsync(transportToDispose), async () =>
                    {
                        await _connectionLifecycleSem.WaitAsync(operationCts.Token).ConfigureAwait(false);
                        acquiredSemaphore = true;
                        operationCts.Token.ThrowIfCancellationRequested();
                        if (origin is null)
                            await ClearConnectionStateAsync(retiredReason).ConfigureAwait(false);
                        operationCts.Token.ThrowIfCancellationRequested();
                        await operation(operationCts.Token).ConfigureAwait(false);
                    })
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operationCts.IsCancellationRequested)
        {
        }
        finally
        {
            if (acquiredSemaphore)
                _connectionLifecycleSem.Release();
            Task cancellationCompletion;
            lock (_connectionLock)
            {
                if (ReferenceEquals(_activeConnectionOperation, connectionOperation))
                    _activeConnectionOperation = null;
                cancellationCompletion = connectionOperation.CancellationCompletion;
            }
            try
            {
                await cancellationCompletion.ConfigureAwait(false);
            }
            finally
            {
                operationCts.Dispose();
            }
        }
    }

    private async Task CreateConnectionsCoreAsync(CancellationToken token)
    {
        if (!_serverManager.ShownCensusPopup && !_serverManager.SetupPending)
        {
            Mediator.Publish(new OpenCensusPopupMessage());
            try
            {
                while (!_serverManager.ShownCensusPopup && !_serverManager.SetupPending)
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }

        Logger.LogDebug("CreateConnections called");

        var server = _serverManager.CurrentServer;
        if (server.FullPause)
        {
            Logger.LogInformation("Not recreating Connection, paused");
            _connectionDto = null;
            await StopConnectionCoreAsync(ServerState.Disconnected).ConfigureAwait(false);
            return;
        }

        (string OAuthToken, string UID)? oauth2 = null;
        if (!server.UseOAuth2)
        {
            var secretKey = _serverManager.GetSecretKey(server, out bool multi);
            if (multi)
            {
                Logger.LogWarning("Multiple secret keys for current character");
                _connectionDto = null;
                PublishDuplicateCharacterAlert();
                await StopConnectionCoreAsync(ServerState.MultiChara).ConfigureAwait(false);
                return;
            }

            if (secretKey.IsNullOrEmpty())
            {
                Logger.LogWarning("No secret key set for current character");
                _connectionDto = null;
                await StopConnectionCoreAsync(ServerState.NoSecretKey).ConfigureAwait(false);
                return;
            }
        }
        else
        {
            oauth2 = _serverManager.GetOAuth2(server, out var multi, out var misconfigReason);
            if (multi)
            {
                Logger.LogWarning("Multiple secret keys for current character");
                _connectionDto = null;
                PublishDuplicateCharacterAlert();
                await StopConnectionCoreAsync(ServerState.MultiChara).ConfigureAwait(false);
                return;
            }

            if (!oauth2.HasValue)
            {
                Logger.LogWarning("OAuth2 not configured for current character: {reason}", misconfigReason);
                _connectionDto = null;
                var stoppedState = misconfigReason switch
                {
                    OAuthMisconfigReason.NotSignedIn => ServerState.OAuthNotSignedIn,
                    OAuthMisconfigReason.CharacterNotRegistered => ServerState.OAuthCharacterNotRegistered,
                    OAuthMisconfigReason.UidNotAssigned => ServerState.OAuthUidNotAssigned,
                    _ => ServerState.OAuthNotSignedIn,
                };
                await StopConnectionCoreAsync(stoppedState).ConfigureAwait(false);
                return;
            }
        }

        await StopConnectionCoreAsync(ServerState.Disconnected).ConfigureAwait(false);

        Logger.LogInformation("Recreating Connection");
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController),
            Services.Events.EventSeverity.Informational,
            $"Starting Connection to {server.ServerName}")));

        var oauthPreflightComplete = !server.UseOAuth2;
        while (ServerState is not ServerState.Connected && !token.IsCancellationRequested)
        {
            while (!token.IsCancellationRequested &&
                   !await _dalamudUtil.GetIsPlayerPresentAsync(token).ConfigureAwait(false))
            {
                Logger.LogDebug("Player not loaded in yet, waiting");
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }

            if (token.IsCancellationRequested)
            {
                break;
            }

            AuthFailureMessage = string.Empty;
            using var attemptDeadline = new ConnectionAttemptDeadline(token, ConnectionAttemptTimeout);
            var attemptToken = attemptDeadline.Token;
            var attemptPhase = "OAuth preflight";
            var attemptStartedWithPendingOAuthPreflight = !oauthPreflightComplete;
            var attemptOAuthToken = server.OAuthToken;
            TransportHandle? attemptTransport = null;
            ServiceRoute? attemptRoute = null;

            try
            {
                attemptPhase = "service route selection";
                attemptRoute = await _routes.SelectAsync(server, attemptToken).ConfigureAwait(false);
                if (attemptStartedWithPendingOAuthPreflight)
                {
                    attemptPhase = "OAuth login-token renewal";
                    if (!await _tokenProvider.TryUpdateOAuth2LoginTokenAsync(
                                server, cancellationToken: attemptToken, route: attemptRoute)
                            .ConfigureAwait(false))
                    {
                        Logger.LogWarning("OAuth2 login token could not be updated");
                        _connectionDto = null;
                        PublishSessionExpiredAlert();
                        await StopConnectionCoreAsync(ServerState.OAuthLoginTokenStale).ConfigureAwait(false);
                        return;
                    }

                    attemptPhase = "OAuth UID lookup";
                    attemptOAuthToken = server.OAuthToken;
                    oauth2 = _serverManager.GetOAuth2(server, out _, out _);
                    if (!oauth2.HasValue)
                    {
                        await StopConnectionCoreAsync(ServerState.OAuthUidNotAssigned).ConfigureAwait(false);
                        return;
                    }

                    var uidLookup = await _serverManager.GetOAuthUidLookupForTokenAsync(
                            server,
                            attemptOAuthToken,
                            attemptToken,
                            attemptRoute)
                        .ConfigureAwait(false);
                    if (!server.IsCurrentOAuthToken(attemptOAuthToken))
                        continue;

                    if (uidLookup.Failure is { Status: System.Net.HttpStatusCode.TooManyRequests } limited)
                        throw new LightlessAuthFailureException(limited.Reason ?? "The service requested a retry delay", limited);

                    if (uidLookup.Outcome == OAuthUidLookupOutcome.InvalidSession)
                    {
                        Logger.LogWarning("OAuth2 UID lookup rejected the login session");
                        _connectionDto = null;
                        AuthFailureMessage = uidLookup.Failure?.Reason ?? string.Empty;
                        RecordFailure(uidLookup.Failure?.Status, AuthFailureMessage);
                        PublishSessionExpiredAlert();
                        await StopConnectionCoreAsync(ServerState.OAuthLoginTokenStale).ConfigureAwait(false);
                        return;
                    }

                    if (uidLookup.Outcome == OAuthUidLookupOutcome.Rejected)
                    {
                        Logger.LogWarning("OAuth2 UID lookup rejected the account");
                        _connectionDto = null;
                        AuthFailureMessage = uidLookup.Failure?.Reason ?? string.Empty;
                        RecordFailure(uidLookup.Failure?.Status, AuthFailureMessage);
                        await StopConnectionCoreAsync(ServerState.Forbidden).ConfigureAwait(false);
                        return;
                    }

                    if (uidLookup.Outcome == OAuthUidLookupOutcome.Available &&
                        !uidLookup.Uids!.ContainsKey(oauth2!.Value.UID))
                    {
                        Logger.LogWarning("Assigned UID {uid} is not on the signed-in account; refusing to connect",
                            oauth2.Value.UID);
                        _connectionDto = null;
                        await StopConnectionCoreAsync(ServerState.OAuthUidNotOnAccount).ConfigureAwait(false);
                        return;
                    }

                    oauthPreflightComplete = true;
                }

                await StopConnectionCoreAsync(ServerState.Disconnected).ConfigureAwait(false);
                ServerState = ServerState.Connecting;
                Logger.LogDebug("Building connection");

                attemptPhase = "access-token acquisition";
                Logger.LogTrace("Connection attempt entering {phase}", attemptPhase);
                var identifier = _tokenProvider.GetIdentifier(server)
                    ?? throw new InvalidOperationException("Connection authentication is unavailable");
                attemptOAuthToken = identifier.UseOAuth2 ? identifier.SecretKeyOrOAuth : null;
                var accessToken = await _tokenProvider.GetOrUpdateToken(identifier, attemptToken, attemptRoute).ConfigureAwait(false);

                attemptPhase = "SignalR transport start";
                var authentication = new HubAuthentication(_tokenProvider, identifier, accessToken, attemptRoute);
                HubConnection hub;
                try
                {
                    hub = _hubFactory.Create(server, authentication,
                        () => { if (attemptTransport is { } current) _ = NotifyConnectionUnavailableAsync(current); });
                }
                catch
                {
                    authentication.Dispose();
                    throw;
                }
                var transport = new TransportHandle(this, hub, server, authentication);
                attemptTransport = transport;
                if (!TryOwnTransport(attemptToken, transport))
                {
                    await DisposeTransportAsync(transport).ConfigureAwait(false);
                    return;
                }

                BeginInboundBootstrap(transport);

                await hub.StartAsync(attemptToken)
                    .WaitAndObserveAsync(attemptToken)
                    .ConfigureAwait(false);

                attemptPhase = "connection bootstrap";
                var connectionDto = await hub.InvokeCoreAsync<ConnectionDto>(nameof(GetConnectionDto), [], attemptToken)
                    .WaitAndObserveAsync(attemptToken)
                    .ConfigureAwait(false);
                attemptToken.ThrowIfCancellationRequested();

                var currentClientVer = Assembly.GetExecutingAssembly().GetName().Version!;

                if (connectionDto.ServerVersion != ILightlessHub.ApiVersion)
                {
                    if (connectionDto.CurrentClientVersion > currentClientVer)
                    {
                        Mediator.Publish(NotificationAlerts.Required("Client incompatible",
                            $"Your client is outdated ({currentClientVer.Major}.{currentClientVer.Minor}.{currentClientVer.Build}), current is: " +
                            $"{connectionDto.CurrentClientVersion.Major}.{connectionDto.CurrentClientVersion.Minor}.{connectionDto.CurrentClientVersion.Build}. " +
                            $"This client version is incompatible and will not be able to connect. Please update your Lightless client.",
                            NotificationType.Error));
                    }
                    await StopConnectionCoreAsync(ServerState.VersionMisMatch).ConfigureAwait(false);
                    return;
                }

                if (connectionDto.CurrentClientVersion > currentClientVer)
                {
                    Mediator.Publish(new NotificationMessage("Client outdated",
                        $"Your client is outdated ({currentClientVer.Major}.{currentClientVer.Minor}.{currentClientVer.Build}), current is: " +
                        $"{connectionDto.CurrentClientVersion.Major}.{connectionDto.CurrentClientVersion.Minor}.{connectionDto.CurrentClientVersion.Build}. " +
                        $"Please keep your Lightless client up-to-date.",
                        NotificationType.Warning));
                }

                if (!await CompleteConnectionAsync(transport, connectionDto, attemptToken).ConfigureAwait(false))
                    return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Logger.LogWarning("Connection attempt cancelled");
                return;
            }
            catch (OperationCanceledException ex) when (attemptDeadline.IsExpired)
            {
                if (attemptRoute is not null)
                    _routes.ReportFailure(attemptRoute, new TimeoutException());
                if (attemptStartedWithPendingOAuthPreflight &&
                    !oauthPreflightComplete &&
                    server.IsCurrentOAuthToken(attemptOAuthToken) &&
                    ServerConfigurationMaintenance.TryReadOAuthToken(attemptOAuthToken,
                        out var currentLoginToken) &&
                    (currentLoginToken.ValidTo == DateTime.MinValue || currentLoginToken.ValidTo > DateTime.UtcNow))
                {
                    // A network deadline must not turn a still-valid login token into an auth failure.
                    oauthPreflightComplete = true;
                }

                Logger.LogWarning(ex, "Connection attempt timed out during {phase}", attemptPhase);
                RecordFailure(null,
                    $"Connection attempt timed out during {attemptPhase} after {ConnectionAttemptTimeout.TotalSeconds:0} seconds");
                await WaitForReconnectAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                if (attemptRoute is not null)
                    _routes.ReportFailure(attemptRoute, new TimeoutException());
                Logger.LogWarning(ex, "Connection operation was canceled during {phase}", attemptPhase);
                RecordFailure(null, $"Connection operation was canceled during {attemptPhase}");
                await WaitForReconnectAsync(token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (AuthFailureClassifier.ExtractAuthFailure(ex) is null)
            {
                Logger.LogWarning(ex, "InvalidOperationException on connection");
                RecordFailure(null, $"Connection failed during {attemptPhase}: {ex.Message}");
                await StopConnectionCoreAsync(ServerState.Disconnected).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                if (attemptRoute is not null)
                    _routes.ReportFailure(attemptRoute, ex);
                Logger.LogWarning(ex, "Connection failed during {phase}", attemptPhase);
                var failure = AuthFailureClassifier.FromException(
                    ex, context: AuthFailureContext.SignalRTransport);
                AuthFailureMessage = failure.Reason ?? (ex as LightlessAuthFailureException)?.Reason ?? string.Empty;
                attemptTransport?.Authentication.RecoverTransportAuthentication(failure);
                RecordFailure(failure.Status,
                    $"Connection failed during {attemptPhase}: " + (failure.Reason ?? DefaultFailureReason(failure.Kind, ex.Message)));

                var action = ConnectionRecoveryPolicy.GetConnectionFailureAction(failure);
                if (action == ConnectionFailureAction.StopForbidden)
                {
                    await StopConnectionCoreAsync(ServerState.Forbidden).ConfigureAwait(false);
                    return;
                }
                if (action == ConnectionFailureAction.StopUnauthorized)
                {
                    if (server.UseOAuth2)
                    {
                        _serverManager.TryInvalidateOAuthSession(server, attemptOAuthToken);
                    }
                    await StopConnectionCoreAsync(ServerState.Unauthorized).ConfigureAwait(false);
                    return;
                }

                await WaitForReconnectAsync(token, failure.RetryAfter).ConfigureAwait(false);
            }
        }
    }

    private async Task WaitForReconnectAsync(CancellationToken cancellationToken, TimeSpan? retryAfter = null)
    {
        await StopConnectionCoreAsync(ServerState.Reconnecting,
            ConnectionDisconnectReason.ConnectionUnavailable).ConfigureAwait(false);
        var delay = HubRetryPolicy.GetRetryDelay(retryAfter);
        Logger.LogInformation("Retrying connection after {delay}", delay);
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private void PublishDuplicateCharacterAlert()
        => Mediator.Publish(NotificationAlerts.Required(
            "Multiple Identical Characters detected",
            "Your Service configuration has multiple characters with the same name and world set up. " +
            "Delete the duplicates in the character management to be able to connect to Lightless.",
            NotificationType.Error));

    private void PublishSessionExpiredAlert()
        => Mediator.Publish(NotificationAlerts.Required(
            "Session expired",
            "Your sign-in session expired. Open Lightless (/light) to sign in again.",
            NotificationType.Error));

    public Task CyclePauseAsync(Pair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        return CyclePauseAsync(pair.UniqueIdent);
    }

    public async Task CyclePauseAsync(PairUniqueIdentifier ident)
    {
        try
        {
            var session = ConnectionSession;
            if (session is null)
            {
                Logger.LogWarning("CyclePauseAsync: no active connection for {uid}", ident.UserId);
                return;
            }

            var result = await _pauseService.CyclePauseAsync(ident.UserId, async (paused, cancellationToken) =>
                {
                    var pair = _pairManager.GetPairByUID(ident.UserId);
                    if (pair is null)
                    {
                        return false;
                    }

                    var targetPermissions = pair.UserPair.OwnPermissions;
                    targetPermissions.SetPaused(paused);
                    return await TryUserSetPairPermissionsAsync(session,
                            new UserPermissionsDto(pair.UserData, targetPermissions), cancellationToken)
                        .ConfigureAwait(false);
                }, session.Lifetime)
                .ConfigureAwait(false);

            if (result == PairPauseCycleResult.Completed)
            {
                Logger.LogDebug("CyclePauseAsync completed pause cycle for {uid}", ident.UserId);
            }
            else
            {
                Logger.LogWarning("CyclePauseAsync did not complete for {uid}: {result}", ident.UserId, result);
            }
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("CyclePauseAsync cancelled for {uid}", ident.UserId);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "CyclePauseAsync failed for {uid}", ident.UserId);
        }
    }

    public async Task PauseAsync(UserData userData)
    {
        await SetPausedStateAsync(userData, paused: true).ConfigureAwait(false);
    }

    public async Task UnpauseAsync(UserData userData)
    {
        await SetPausedStateAsync(userData, paused: false).ConfigureAwait(false);
    }

    private async Task SetPausedStateAsync(UserData userData, bool paused)
    {
        var pair = _pairManager.GetPairByUID(userData.UID);
        if (pair is null)
        {
            Logger.LogWarning("SetPausedStateAsync: pair {uid} not found", userData.UID);
            return;
        }

        var permissions = pair.UserPair.OwnPermissions;
        permissions.SetPaused(paused);
        await UserSetPairPermissions(new UserPermissionsDto(userData, permissions)).ConfigureAwait(false);
    }

    public Task<ConnectionDto> GetConnectionDto()
        => _lightlessHub!.InvokeAsync<ConnectionDto>(nameof(GetConnectionDto));

    public Task ShutdownAsync(
        ServerState state = ServerState.Disconnected,
        ConnectionDisconnectReason reason = ConnectionDisconnectReason.SessionEnded)
        => StopConnectionAsync(state, reason);

    protected override void Dispose(bool disposing)
    {
        try
        {
            StopConnectionAsync(ServerState.Disconnected).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Ignoring shutdown error during ApiController dispose");
        }

        base.Dispose(disposing);

        ResetInboundWork();
        _inboundDispatchChannel.Writer.TryComplete();
        foreach (var shard in _inboundShards)
        {
            shard.Channel.Writer.TryComplete();
        }

        try
        {
            ShutdownSequence.RunAsync(_inboundWorkCts.CancelAsync, async () =>
            {
                try
                {
                    await Task.WhenAll(_inboundWorkerTasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // stopping inbound workers
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Inbound worker failed during ApiController dispose");
                }
            }).GetAwaiter().GetResult();
        }
        finally
        {
            _inboundWorkCts.Dispose();
            _inboundDispatchEnabled.Dispose();
            _inboundExecutionLock.Dispose();
            _connectionLifecycleSem.Dispose();
        }
    }

    private void DalamudUtilOnLogIn()
    {
        ObserveConnectionConfiguration();
        var charaName = _dalamudUtil.GetPlayerName();
        var worldId = _dalamudUtil.GetHomeWorldId();
        var auth = _serverManager.CurrentServer.Authentications.Snapshot.Find(f => string.Equals(f.CharacterName, charaName, StringComparison.Ordinal) && f.WorldId == worldId);

        // Auto login to new, unregistered characters so that they get an "add a character" button
        // (instead of a prompt saying "this character has auto login disabled" - which isn't 100% true,
        // because there is no character config at all...)
        if (auth is null || auth.AutoLogin)
        {
            Logger.LogInformation("Logging into {chara}", charaName);
            _ = Task.Run(CreateConnectionsAsync);
        }
        else
        {
            Logger.LogInformation("Not logging into {chara}, auto login disabled", charaName);
            _ = Task.Run(async () => await StopConnectionAsync(ServerState.NoAutoLogon).ConfigureAwait(false));
        }
    }

    private void DalamudUtilOnLogOut()
    {
        _ = StopConnectionAsync(ServerState.Disconnected);
        ServerState = ServerState.Offline;
    }

    private ConnectionConfigurationSignature? _lastSeenConnectionConfiguration;

    private void OnLightlessConfigurationSaved()
    {
        // config saves cover unrelated settings, so only reconnect when connection inputs change
        if (!ObserveConnectionConfiguration()) return;
        _ = CreateConnectionsAsync();
    }

    private void OnActiveServerChanged()
    {
        ObserveConnectionConfiguration();
        _ = CreateConnectionsAsync();
    }

    private bool ObserveConnectionConfiguration()
    {
        var signature = ComputeConnectionConfigurationSignature();
        ConnectionConfigurationSignature? previous;
        lock (_connectionLock)
        {
            previous = _lastSeenConnectionConfiguration;
            if (signature == previous)
                return false;
            _lastSeenConnectionConfiguration = signature;
        }

        if (previous is not null && ChangesIntonerCatalogIdentity(previous, signature))
        {
            _intonerLayoutCatalog.PrepareForConnection(
                signature.ServiceUri,
                signature.UseOAuth2 ? signature.Uid : null);
        }

        return true;
    }

    internal static bool ChangesIntonerCatalogIdentity(
        ConnectionConfigurationSignature previous,
        ConnectionConfigurationSignature current)
    {
        if (!string.Equals(previous.ServiceUri, current.ServiceUri, StringComparison.OrdinalIgnoreCase)
            || previous.UseOAuth2 != current.UseOAuth2)
            return true;

        return current.UseOAuth2
            ? !string.Equals(previous.Uid, current.Uid, StringComparison.Ordinal)
            : !string.Equals(
                previous.CredentialFingerprint,
                current.CredentialFingerprint,
                StringComparison.Ordinal);
    }

    private ConnectionConfigurationSignature ComputeConnectionConfigurationSignature()
    {
        var server = _serverManager.CurrentServer;
        var oauth = _serverManager.GetOAuth2(out _, out var reason);
        var credential = server.UseOAuth2
            ? server.OAuthToken
            : _serverManager.GetSecretKey(out _);
        return ConnectionConfigurationSignature.Create(
            _serverManager.CurrentServerIndex,
            server,
            credential,
            oauth?.UID,
            reason);
    }

    private void InitializeApiHooks(TransportHandle transport, ConnectionInboundCallbackScope scope)
    {
        var hub = transport.Hub;
        Logger.LogDebug("Installing connection-owned API callbacks");

        RegisterInbound(scope, hub, nameof(Client_DownloadReady), (Guid value) => _ = Client_DownloadReady(value));
        RegisterInbound(scope, hub, nameof(Client_ReceiveServerMessage),
            (MessageSeverity severity, string message) => _ = Client_ReceiveServerMessage(severity, message));
        RegisterInbound(scope, hub, nameof(Client_ReceiveBroadcastPairRequest),
            (UserPairNotificationDto value) => _ = Client_ReceiveBroadcastPairRequest(value));
        RegisterInbound(scope, hub, nameof(Client_UpdateSystemInfo),
            (SystemInfoDto value) => _ = Client_UpdateSystemInfo(value));

        RegisterInbound(scope, hub, nameof(Client_UserSendOffline), (UserDto value) => _ = Client_UserSendOffline(value));
        RegisterInbound(scope, hub, nameof(Client_UserAddClientPair),
            (UserPairDto value) => _ = Client_UserAddClientPair(value));
        RegisterInbound(scope, hub, nameof(Client_TemporarySyncPairChanged),
            (TemporarySyncPairDto value) => _ = Client_TemporarySyncPairChanged(value));
        RegisterIntonerCatalogInvalidation(scope, hub);
        RegisterInbound(scope, hub, nameof(Client_UserReceiveCharacterData),
            (OnlineUserCharaDataDto value) => _ = Client_UserReceiveCharacterData(value));
        RegisterInbound(scope, hub, nameof(Client_PairReceiveVisualSingle),
            (PairInboundDto<PairVisualDeltaDto> value) => _ = Client_PairReceiveVisualSingle(value));
        RegisterInbound(scope, hub, nameof(Client_PairReceiveVisualDelta),
            (PairInboundDto<PairVisualDeltaDto> value) => _ = Client_PairReceiveVisualDelta(value));
        RegisterInbound(scope, hub, nameof(Client_PairReceiveModDelta),
            (OnlineUserModDataDto value) => _ = Client_PairReceiveModDelta(value));
        RegisterInbound(scope, hub, nameof(Client_UserRemoveClientPair),
            (UserDto value) => _ = Client_UserRemoveClientPair(value));
        RegisterInbound(scope, hub, nameof(Client_UserSendOnline),
            (OnlineUserIdentDto value) => _ = Client_UserSendOnline(value));
        RegisterInbound(scope, hub, nameof(Client_UserUpdateDecoration),
            (UserDecorationDto value) => _ = Client_UserUpdateDecoration(value));
        RegisterInbound(scope, hub, nameof(Client_UserUpdateOtherPairPermissions),
            (UserPermissionsDto value) => _ = Client_UserUpdateOtherPairPermissions(value));
        RegisterInbound(scope, hub, nameof(Client_UserUpdateSelfPairPermissions),
            (UserPermissionsDto value) => _ = Client_UserUpdateSelfPairPermissions(value));
        RegisterInbound(scope, hub, nameof(Client_UserReceiveUploadStatus),
            (UserDto value) => _ = Client_UserReceiveUploadStatus(value));
        RegisterInbound(scope, hub, nameof(Client_UserUpdateProfile),
            (UserDto value) => _ = Client_UserUpdateProfile(value));
        RegisterInbound(scope, hub, nameof(Client_UserUpdateDefaultPermissions),
            (DefaultPermissionsDto value) => _ = Client_UserUpdateDefaultPermissions(value));
        RegisterInbound(scope, hub, nameof(Client_UpdateUserIndividualPairStatusDto),
            (UserIndividualPairStatusDto value) => _ = Client_UpdateUserIndividualPairStatusDto(value));

        RegisterInbound(scope, hub, nameof(Client_GroupChangePermissions),
            (GroupPermissionDto value) => _ = Client_GroupChangePermissions(value));
        RegisterCatalogInvalidatingInbound(scope, hub, nameof(Client_GroupDelete),
            (GroupDto value) => _ = Client_GroupDelete(value));
        RegisterInbound(scope, hub, nameof(Client_GroupPairChangeUserInfo),
            (GroupPairUserInfoDto value) => _ = Client_GroupPairChangeUserInfo(value));
        RegisterInbound(scope, hub, nameof(Client_GroupPairJoined),
            (GroupPairFullInfoDto value) => _ = Client_GroupPairJoined(value));
        RegisterCatalogInvalidatingInbound(scope, hub, nameof(Client_GroupPairLeft),
            (GroupPairDto value) => _ = Client_GroupPairLeft(value));
        RegisterInbound(scope, hub, nameof(Client_GroupSendFullInfo),
            (GroupFullInfoDto value) => _ = Client_GroupSendFullInfo(value));
        RegisterInbound(scope, hub, nameof(Client_GroupSendInfo), (GroupInfoDto value) => _ = Client_GroupSendInfo(value));
        RegisterInbound(scope, hub, nameof(Client_GroupSendProfile),
            (GroupProfileDto value) => _ = Client_GroupSendProfile(value));
        RegisterInbound(scope, hub, nameof(Client_GroupChangeUserPairPermissions),
            (GroupPairUserPermissionDto value) => _ = Client_GroupChangeUserPairPermissions(value));
        RegisterInbound(scope, hub, nameof(Client_ChatReceive), (ChatMessageDto value) => _ = Client_ChatReceive(value));

        RegisterInbound(scope, hub, nameof(Client_GposeLobbyJoin), (UserData value) => _ = Client_GposeLobbyJoin(value));
        RegisterInbound(scope, hub, nameof(Client_GposeLobbyLeave), (UserData value) => _ = Client_GposeLobbyLeave(value));
        RegisterInbound(scope, hub, nameof(Client_GposeLobbyPushCharacterData),
            (CharaDataDownloadDto value) => _ = Client_GposeLobbyPushCharacterData(value));
        RegisterInbound(scope, hub, nameof(Client_GposeLobbyPushPoseData),
            (UserData user, PoseData data) => _ = Client_GposeLobbyPushPoseData(user, data));
        RegisterInbound(scope, hub, nameof(Client_GposeLobbyPushWorldData),
            (UserData user, WorldData data) => _ = Client_GposeLobbyPushWorldData(user, data));
        RegisterInbound(scope, hub, nameof(Client_SendLocationToClient),
            (LocationDto value, DateTimeOffset time) => _ = Client_SendLocationToClient(value, time));
        RegisterInbound(scope, hub, nameof(Client_ApplyMoodles),
            (UserData user, string data) => _ = Client_ApplyMoodles(user, data));
    }

    private static void RegisterInbound<T>(ConnectionInboundCallbackScope scope, HubConnection hub, string method,
        Action<T> callback)
    {
        scope.Own(hub.On<T>(method, value =>
        {
            scope.Post(() => callback(value));
        }));
    }

    private void RegisterIntonerCatalogInvalidation(
        ConnectionInboundCallbackScope scope,
        HubConnection hub)
    {
        scope.Own(hub.On(nameof(Client_IntonerLayoutCatalogChanged), () =>
        {
            scope.TryObserve(() => _ = Client_IntonerLayoutCatalogChanged());
        }));
        scope.Own(hub.On<List<IntonerLayoutActivationKeyDto>>(nameof(Client_IntonerLayoutCatalogEntriesChanged), keys =>
        {
            scope.TryObserve(() => _ = Client_IntonerLayoutCatalogEntriesChanged(keys));
        }));
    }

    private void RegisterCatalogInvalidatingInbound<T>(
        ConnectionInboundCallbackScope scope,
        HubConnection hub,
        string method,
        Action<T> callback)
    {
        scope.Own(hub.On<T>(method, value =>
        {
            if (scope.TryObserve(() => _ = Client_IntonerLayoutCatalogChanged()))
                scope.Post(() => callback(value));
        }));
    }

    private static void RegisterInbound<T1, T2>(ConnectionInboundCallbackScope scope, HubConnection hub, string method,
        Action<T1, T2> callback)
    {
        scope.Own(hub.On<T1, T2>(method, (first, second) =>
        {
            scope.Post(() => callback(first, second));
        }));
    }

    private readonly HashSet<Action<ChatMessageDto>> _chatHandlers = new();

    public void RegisterChatMessageHandler(Action<ChatMessageDto> handler)
    {
        if (_chatHandlers.Add(handler))
        {
            ChatMessageReceived += handler;
        }
    }

    public void UnregisterChatMessageHandler(Action<ChatMessageDto> handler)
    {
        if (_chatHandlers.Remove(handler))
        {
            ChatMessageReceived -= handler;
        }
    }

    private async Task LoadBootstrapStateAsync(
        HubConnection hub,
        CancellationToken cancellationToken)
    {
        await _pairManager.WaitForPendingRuntimeCleanupAsync(cancellationToken)
            .ConfigureAwait(false);
        _pairManager.BeginBootstrapOnlineBuffering();
        try
        {
            var censusData = BuildOnlinePairsCensusData();
            var groupsTask = hub.InvokeCoreAsync<List<GroupFullInfoDto>>(
                nameof(GroupsGetAll), [], cancellationToken);
            var pairedClientsTask = hub.InvokeCoreAsync<List<UserFullPairDto>>(
                nameof(UserGetPairedClients), [], cancellationToken);
            var onlinePairsTask = hub.InvokeCoreAsync<List<OnlineUserIdentDto>>(
                nameof(UserGetOnlinePairs), [censusData], cancellationToken);
            await Task.WhenAll(groupsTask, pairedClientsTask, onlinePairsTask)
                .WaitAndObserveAsync(cancellationToken)
                .ConfigureAwait(false);

            var groups = await groupsTask.ConfigureAwait(false);
            var pairedClients = await pairedClientsTask.ConfigureAwait(false);
            var onlinePairs = await onlinePairsTask.ConfigureAwait(false);

            Logger.LogDebug(
                "Loaded bootstrap snapshot: {groupCount} groups, {pairCount} paired clients, {onlinePairCount} online pairs",
                groups.Count,
                pairedClients.Count,
                onlinePairs.Count);
            cancellationToken.ThrowIfCancellationRequested();
            _pairManager.ApplyBootstrapSnapshot(groups, pairedClients, onlinePairs);
        }
        finally
        {
            _pairManager.EndBootstrapOnlineBuffering();
        }
    }

    private async Task<bool> CompleteConnectionAsync(TransportHandle transport, ConnectionDto connectionDto,
        CancellationToken cancellationToken)
    {
        await LoadBootstrapStateAsync(transport.Hub, cancellationToken).ConfigureAwait(false);
        transport.SupportsAuthenticationRefresh = connectionDto.ServerCapabilities?.SupportsAuthenticationRefresh == true;
        if (TryPublishReadySession(transport, connectionDto, cancellationToken) is null)
            return false;

        ActivateInboundCallbacks(transport);
        _routes.ConnectionSucceeded(transport.Route);
        ClearFailureRecord();
        OnConnected?.Invoke();
        Mediator.Publish(new ConnectedMessage(connectionDto));
        return true;
    }

    internal void RequestPairInboundFullReseed(string reason)
    {
        Interlocked.Exchange(ref _pairReseedRequested, 1);
        if (Interlocked.CompareExchange(ref _pairReseedRunning, 1, 0) == 0)
        {
            _ = ProcessPairInboundFullReseedRequestsAsync(reason);
        }
    }

    private async Task ProcessPairInboundFullReseedRequestsAsync(string reason)
    {
        try
        {
            while (Interlocked.Exchange(ref _pairReseedRequested, 0) != 0)
            {
                if (!IsConnected)
                {
                    continue;
                }

                Logger.LogDebug("Requesting fresh pair state after {reason}", reason);
                // querying online pairs also announces this client, prompting peers to resend full state
                await UserGetOnlinePairs(BuildOnlinePairsCensusData()).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed requesting fresh pair state after {reason}", reason);
        }
        finally
        {
            Interlocked.Exchange(ref _pairReseedRunning, 0);
            if (Volatile.Read(ref _pairReseedRequested) != 0)
            {
                RequestPairInboundFullReseed(reason);
            }
        }
    }

    private CensusDataDto? BuildOnlinePairsCensusData()
    {
        if (!_serverManager.SendCensusData || _lastCensus == null)
        {
            return null;
        }

        var world = _dalamudUtil.GetWorldId();
        var dto = new CensusDataDto((ushort)world, _lastCensus.RaceId, _lastCensus.TribeId, _lastCensus.Gender);
        Logger.LogDebug("Attaching Census Data: {data}", dto);
        return dto;
    }

    private Task LightlessHubOnClosedAsync(TransportHandle transport, Exception? arg)
    {
        transport.RetireCallbacks();
        return RunConnectionOperationAsync(async cancellationToken =>
        {
            var failure = AuthFailureClassifier.FromException(arg, context: AuthFailureContext.SignalRTransport);
            transport.Authentication.RecoverTransportAuthentication(failure);
            _routes.ReportFailure(transport.Route, arg);
            var action = ConnectionRecoveryPolicy.GetConnectionFailureAction(failure);
            RecordFailure(failure.Status, "Connection recovery: " + (failure.Reason ?? arg?.Message ?? "no error was provided"));
            if (action != ConnectionFailureAction.Retry)
            {
                if (action == ConnectionFailureAction.StopUnauthorized && transport.Identifier.UseOAuth2)
                    _serverManager.TryInvalidateOAuthSession(transport.Server, transport.Identifier.SecretKeyOrOAuth);
                await StopConnectionCoreAsync(action == ConnectionFailureAction.StopForbidden
                    ? ServerState.Forbidden : ServerState.Unauthorized).ConfigureAwait(false);
                return;
            }
            Logger.LogInformation(arg, "Restarting connection");
            await WaitForReconnectAsync(cancellationToken, failure.RetryAfter).ConfigureAwait(false);
            await CreateConnectionsCoreAsync(cancellationToken).ConfigureAwait(false);
        }, transport, ConnectionDisconnectReason.ConnectionUnavailable);
    }

    private Task LightlessHubOnReconnectedAsync(TransportHandle transport)
        => RunConnectionOperationAsync(
            cancellationToken => RestoreReconnectedTransportAsync(transport, cancellationToken),
            origin: transport);

    private async Task RestoreReconnectedTransportAsync(
        TransportHandle transport,
        CancellationToken cancellationToken)
    {
        using var attemptDeadline = new ConnectionAttemptDeadline(cancellationToken, ConnectionAttemptTimeout);
        var attemptToken = attemptDeadline.Token;
        var hub = transport.Hub;
        ServerState = ServerState.Reconnecting;
        try
        {
            if (transport.Callbacks is null)
                BeginInboundBootstrap(transport);
            var connectionDto = await hub.InvokeCoreAsync<ConnectionDto>(nameof(GetConnectionDto), [], attemptToken)
                .WaitAndObserveAsync(attemptToken)
                .ConfigureAwait(false);
            attemptToken.ThrowIfCancellationRequested();

            if (connectionDto.ServerVersion != ILightlessHub.ApiVersion)
            {
                await StopConnectionCoreAsync(ServerState.VersionMisMatch).ConfigureAwait(false);
                return;
            }
            await CompleteConnectionAsync(transport, connectionDto, attemptToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogDebug("Reconnected API bootstrap was superseded");
        }
        catch (OperationCanceledException ex) when (attemptDeadline.IsExpired)
        {
            Logger.LogWarning(ex, "Reconnected API bootstrap timed out; restarting connection");
            RecordFailure(null,
                $"Reconnected API bootstrap timed out after {ConnectionAttemptTimeout.TotalSeconds:0} seconds");
            _ = LightlessHubOnClosedAsync(transport, ex);
        }
        catch (Exception ex)
        {
            // Keep retrying transient failures. With the way our deploys work, the server can be
            // unstable through the deployment, until it finishes.
            Logger.LogWarning(ex, "Failure to obtain data after reconnection");
            RecordFailure(null, "Reconnected API bootstrap failed: " + ex.Message);
            _ = LightlessHubOnClosedAsync(transport, ex);
        }
    }

    private Task LightlessHubOnReconnectingAsync(TransportHandle transport, Exception? arg)
    {
        transport.RetireCallbacks();
        return RunConnectionOperationAsync(_ =>
        {
            _doNotNotifyOnNextInfo = true;
            BeginInboundBootstrap(transport);
            ServerState = ServerState.Reconnecting;
            Logger.LogWarning(arg, "Connection interrupted... Reconnecting");
            Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Warning,
                $"Connection interrupted, reconnecting to {transport.Server.ServerName}")));
            return Task.CompletedTask;
        }, origin: transport);
    }

    private async Task NotifyConnectionUnavailableAsync(TransportHandle transport)
    {
        try
        {
            await _connectionLifecycleSem.WaitAsync(transport.Authentication.Lifetime).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(transport, _transport) || transport.Hub.State != HubConnectionState.Reconnecting)
                    return;

                Mediator.Publish(new NotificationMessage("Connection lost", "Connection lost to server",
                    NotificationType.Warning, TimeSpan.FromSeconds(10)));
                Mediator.Publish(new DisconnectedMessage(ConnectionDisconnectReason.ConnectionUnavailable));
            }
            finally
            {
                _connectionLifecycleSem.Release();
            }
        }
        catch (OperationCanceledException) when (transport.Authentication.Lifetime.IsCancellationRequested)
        {
            // the transport was retired before its retry notification
        }
    }

    private async Task RefreshTokenAsync(TransportHandle transport, CancellationToken lifetime, CancellationToken ct)
    {
        try
        {
            await RefreshTokenCoreAsync(transport, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            if (ConnectionRecoveryPolicy.CanKeepAccessToken(GetAcknowledgedTokenValidTo(transport), DateTime.UtcNow))
                throw;

            Logger.LogWarning("Connection authentication renewal timed out near token expiry; reconnecting");
            await ReconnectForTokenRefreshAsync(transport).ConfigureAwait(false);
        }
    }

    private async Task RefreshTokenCoreAsync(TransportHandle transport, CancellationToken ct)
    {
        string token;
        try
        {
            token = await _tokenProvider.GetOrUpdateToken(transport.Identifier, ct, transport.Route).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            await HandleTokenRefreshFailureAsync(transport, ex).ConfigureAwait(false);
            return;
        }

        ct.ThrowIfCancellationRequested();
        if (string.Equals(token, transport.Authentication.AcknowledgedToken, StringComparison.Ordinal))
            return;

        if (!transport.SupportsAuthenticationRefresh)
        {
            Logger.LogInformation("Server does not support connection authentication refresh; reconnecting with renewed token");
            await ReconnectForTokenRefreshAsync(transport).ConfigureAwait(false);
            return;
        }

        try
        {
            await transport.Hub.RefreshAuthenticationAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            transport.Authentication.AuthenticationRefreshed(token);
            Logger.LogDebug("Connection authentication refreshed");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            await HandleTokenRefreshFailureAsync(transport, ex, AuthFailureContext.SignalRTransport).ConfigureAwait(false);
        }
    }

    private static DateTime GetAcknowledgedTokenValidTo(TransportHandle transport)
        => ServerConfigurationMaintenance.TryReadOAuthToken(transport.Authentication.AcknowledgedToken, out var jwt)
            ? jwt.ValidTo : DateTime.MinValue;

    private Task ReconnectForTokenRefreshAsync(TransportHandle transport, TimeSpan? retryAfter = null)
        => RunConnectionOperationAsync(async cancellationToken =>
        {
            _doNotNotifyOnNextInfo = true;
            if (retryAfter is not null)
                await WaitForReconnectAsync(cancellationToken, retryAfter).ConfigureAwait(false);
            await CreateConnectionsCoreAsync(cancellationToken).ConfigureAwait(false);
        }, origin: transport);

    private async Task HandleTokenRefreshFailureAsync(TransportHandle transport, Exception ex,
        AuthFailureContext context = AuthFailureContext.AuthenticationEndpoint)
    {
        var verifiedFailure = AuthFailureClassifier.ExtractAuthFailure(ex);
        var failure = verifiedFailure ?? AuthFailureClassifier.FromException(ex, context: context);
        var validTo = GetAcknowledgedTokenValidTo(transport);
        var utcNow = DateTime.UtcNow;
        var action = context == AuthFailureContext.SignalRTransport
            ? ConnectionRecoveryPolicy.GetHubRefreshFailureAction(failure, validTo, utcNow)
            : ConnectionRecoveryPolicy.GetTokenRefreshFailureAction(verifiedFailure, validTo, utcNow);
        RecordFailure(failure.Status, "Token refresh: " + (failure.Reason ?? ex.Message));
        if (action == TokenRefreshFailureAction.KeepConnection)
        {
            Logger.LogWarning(ex, "Could not refresh connection authentication; keeping the active connection and retrying later");
            return;
        }

        if (action == TokenRefreshFailureAction.Reconnect)
        {
            Logger.LogWarning(ex, "Could not refresh connection authentication; reconnecting");
            await ReconnectForTokenRefreshAsync(transport, failure.RetryAfter).ConfigureAwait(false);
            return;
        }

        await RunConnectionOperationAsync(async _ =>
        {
            AuthFailureMessage = failure.Reason ?? string.Empty;
            if (action == TokenRefreshFailureAction.StopUnauthorized && transport.Identifier.UseOAuth2)
                _serverManager.TryInvalidateOAuthSession(transport.Server, transport.Identifier.SecretKeyOrOAuth);

            await StopConnectionCoreAsync(action == TokenRefreshFailureAction.StopForbidden
                ? ServerState.Forbidden : ServerState.Unauthorized).ConfigureAwait(false);
        }, origin: transport).ConfigureAwait(false);
    }

    private Task StopConnectionAsync(
        ServerState state,
        ConnectionDisconnectReason reason = ConnectionDisconnectReason.SessionEnded)
        => RunConnectionOperationAsync(
            _ => StopConnectionCoreAsync(state, reason),
            retiredReason: reason);

    private async Task StopConnectionCoreAsync(
        ServerState state,
        ConnectionDisconnectReason reason = ConnectionDisconnectReason.SessionEnded)
    {
        TransportHandle? transport;
        lock (_connectionLock)
        {
            transport = _transport;
            _transport = null;
            transport?.DetachHandlers();
        }

        try
        {
            if (transport is not null)
            {
                await ShutdownSequence.RunAsync(
                        () => ClearConnectionStateAsync(reason),
                        () => DisposeTransportAsync(transport))
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            ServerState = state;
        }
    }

    private async Task DisposeTransportAsync(TransportHandle transport)
    {
        transport.DetachHandlers();
        Logger.LogInformation("Stopping existing connection");
        await ShutdownSequence.RunAsync(() =>
                {
                    transport.Authentication.Dispose();
                    return Task.CompletedTask;
                },
                () => _hubFactory.DisposeAsync(transport.Hub))
            .ConfigureAwait(false);

        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Informational,
            $"Stopping existing connection to {transport.Server.ServerName}")));
    }

    private async Task ClearConnectionStateAsync(ConnectionDisconnectReason reason)
    {
        var session = ConnectionSession;
        try
        {
            if (session is not null)
            {
                Task sessionRetirement = session.End();
                _connectionSessionSource.SetCurrent(null);
                await sessionRetirement.ConfigureAwait(false);
            }
        }
        finally
        {
            ResetInboundWork();
            Mediator.Publish(new DisconnectedMessage(reason));
            _connectionDto = null;
            _zoneChatChannels = Array.Empty<ZoneChatChannelInfoDto>();
            _groupChatChannels = Array.Empty<GroupChatChannelInfoDto>();
            ServerState = ServerState.Disconnected;
        }
    }

    private bool TryOwnTransport(
        CancellationToken cancellationToken,
        TransportHandle transport)
    {
        lock (_connectionLock)
        {
            if (cancellationToken.IsCancellationRequested
                || !ReferenceEquals(transport.Server, _serverManager.CurrentServer))
                return false;

            _transport = transport;
            return true;
        }
    }

    private ApiConnectionSession? TryPublishReadySession(
        TransportHandle transport,
        ConnectionDto connectionDto,
        CancellationToken cancellationToken)
    {
        ApiConnectionSession session;
        lock (_connectionLock)
        {
            if (cancellationToken.IsCancellationRequested
                || !ReferenceEquals(transport, _transport)
                || !ReferenceEquals(transport.Server, _serverManager.CurrentServer)
                || transport.Hub.State != HubConnectionState.Connected
                || !ServiceUrisEqual(transport.Route.ServiceUri, _serverManager.CurrentApiUrl))
            {
                return null;
            }

            session = new ApiConnectionSession(
                transport.Hub,
                connectionDto,
                transport.Server,
                transport.Identifier,
                transport.Route);
            _connectionDto = connectionDto;
            ServerState = ServerState.Connected;
            _connectionSessionSource.SetCurrent(session);
            transport.Authentication.Connected();
        }

        return session;
    }

    private static bool ServiceUrisEqual(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && string.Equals(
                left.Trim().TrimEnd('/'),
                right.Trim().TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);

    private long NextInboundMessageSequence()
        => Interlocked.Increment(ref _inboundMessageSequence);

    private void DispatchPairInboundWork(string userUid, string description, Action action)
    {
        DispatchPairInboundWork(userUid, description, _ => action());
    }

    private void DispatchPairSyncDataWork(string userUid, string description, Action action)
        => DispatchPairInboundWork(userUid, description, action);

    private void DispatchPairInboundWork(string userUid, string description, Action<long> action)
    {
        var scope = CaptureInboundCallbackScope();
        if (scope is null)
        {
            return;
        }

        var sequence = NextInboundMessageSequence();
        ExecuteSafely(() =>
            QueueInboundDispatchWork(scope, sequence, InboundRouteKind.PairShard, userUid, description,
                () => action(sequence)));
    }

    private void DispatchGroupInboundWork(string groupId, string description, Action action)
    {
        DispatchGroupInboundWork(groupId, description, _ => action());
    }

    private void DispatchGroupInboundWork(string groupId, string description, Action<long> action)
    {
        var scope = CaptureInboundCallbackScope();
        if (scope is null)
        {
            return;
        }

        var sequence = NextInboundMessageSequence();
        ExecuteSafely(() => QueueInboundDispatchWork(scope, sequence, InboundRouteKind.GroupShard, groupId, description,
            () => action(sequence)));
    }

    private ConnectionInboundCallbackScope? CaptureInboundCallbackScope()
    {
        if (_executingInboundScope.Value is { } executing)
        {
            return executing.IsActive ? executing : null;
        }

        lock (_connectionLock)
        {
            return _transport?.Callbacks is { IsActive: true } active ? active : null;
        }
    }

    private void QueueInboundDispatchWork(ConnectionInboundCallbackScope scope, long sequence, InboundRouteKind routeKind,
        string? shardKey, string description, Action action)
    {
        if (_inboundWorkCts.IsCancellationRequested || !scope.IsActive)
        {
            return;
        }

        if (!_inboundDispatchChannel.Writer.TryWrite(new InboundDispatchItem(scope, sequence, routeKind, shardKey,
                description, action)))
        {
            Logger.LogWarning("Failed to queue inbound work {description} with sequence {sequence}", description, sequence);
        }
    }

    private void QueueShardedInboundWork(ShardedInboundWorkItem workItem)
    {
        if (_inboundWorkCts.IsCancellationRequested)
        {
            return;
        }

        if (!workItem.Scope.IsActive)
        {
            return;
        }

        var shard = GetInboundShards(workItem.RouteKind)[GetInboundShardIndex(workItem.ShardKey, workItem.RouteKind)];
        if (!shard.Channel.Writer.TryWrite(workItem))
        {
            Logger.LogWarning("Failed to queue inbound {route} work {description} for {key}", GetInboundRouteName(workItem.RouteKind), workItem.Description, workItem.ShardKey);
        }
    }

    private async Task ProcessInboundDispatchAsync(CancellationToken token)
    {
        try
        {
            while (await _inboundDispatchChannel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_inboundDispatchChannel.Reader.TryRead(out var workItem))
                {
                    List<InboundDispatchItem>? readyWorkItems = null;
                    lock (_inboundDispatchLock)
                    {
                        if (!workItem.Scope.IsActive
                            || workItem.Sequence < _nextInboundSequenceToDispatch)
                        {
                            continue;
                        }

                        _pendingDispatchItems[workItem.Sequence] = workItem;
                        readyWorkItems = DrainReadyInboundDispatchUnsafe();
                    }

                    foreach (var readyWorkItem in readyWorkItems)
                    {
                        DispatchInboundWork(readyWorkItem, token);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping inbound dispatcher
        }
    }

    private async Task ProcessInboundShardAsync(InboundShard shard, CancellationToken token)
    {
        try
        {
            while (await shard.Channel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (shard.Channel.Reader.TryRead(out var workItem))
                    ExecuteShardedInboundWork(workItem);
            }
        }
        catch (OperationCanceledException)
        {
            // stopping pair inbound shard
        }
    }

    private void DispatchInboundWork(InboundDispatchItem workItem, CancellationToken token)
    {
        _inboundDispatchEnabled.Wait(token);

        if (!workItem.Scope.IsActive)
        {
            return;
        }

        QueueShardedInboundWork(new ShardedInboundWorkItem(workItem.Scope, workItem.RouteKind, workItem.ShardKey!,
            workItem.Description, workItem.Action));
    }

    private void ExecuteShardedInboundWork(ShardedInboundWorkItem workItem)
    {
        if (!workItem.Scope.IsActive)
        {
            return;
        }

        _inboundExecutionLock.EnterReadLock();
        try
        {
            if (!workItem.Scope.IsActive)
            {
                return;
            }

            workItem.Action();
        }
        catch (Exception ex)
        {
            Logger.LogCritical(ex,
                "Error processing inbound {route} work {description} for {key}",
                GetInboundRouteName(workItem.RouteKind),
                workItem.Description,
                workItem.ShardKey);
        }
        finally
        {
            _inboundExecutionLock.ExitReadLock();
        }
    }

    private List<InboundDispatchItem> DrainReadyInboundDispatchUnsafe()
    {
        List<InboundDispatchItem> readyWorkItems = [];
        while (_pendingDispatchItems.Remove(_nextInboundSequenceToDispatch, out var workItem))
        {
            readyWorkItems.Add(workItem);
            _nextInboundSequenceToDispatch++;
        }

        return readyWorkItems;
    }

    private void BeginInboundBootstrap(TransportHandle transport)
    {
        _inboundDispatchEnabled.Reset();
        ResetInboundWork(resumeDispatch: false);

        var scope = new ConnectionInboundCallbackScope(ExecuteInboundCallback);
        transport.InstallCallbacks(scope);
        InitializeApiHooks(transport, scope);
    }

    private void ActivateInboundCallbacks(TransportHandle transport)
    {
        ConnectionInboundCallbackScope? scope;
        ApiConnectionSession? session;
        lock (_connectionLock)
        {
            if (!ReferenceEquals(transport, _transport))
            {
                return;
            }

            scope = transport.Callbacks;
            session = ConnectionSession;
        }

        if (scope is null || session is null)
        {
            return;
        }

        _inboundDispatchEnabled.Set();
        scope.Activate();

        _ = ConnectionMaintenance.RunAsync(
            async ct => { _ = await CheckClientHealthAsync(session, ct).ConfigureAwait(false); },
            ct => RefreshTokenAsync(transport, session.Lifetime, ct),
            session.Lifetime,
            ex => Logger.LogWarning(ex, "Connection maintenance failed"));
    }

    private void ExecuteInboundCallback(ConnectionInboundCallbackScope? scope, Action action)
    {
        if (scope is null)
        {
            return;
        }

        var takeReadLock = !_inboundExecutionLock.IsReadLockHeld;
        if (takeReadLock)
            _inboundExecutionLock.EnterReadLock();
        try
        {
            if (!scope.IsActive)
            {
                return;
            }

            var previous = _executingInboundScope.Value;
            _executingInboundScope.Value = scope;
            using var mediatorScope = MediatorExecutionScope.Enter(scope);
            try
            {
                action();
            }
            finally
            {
                _executingInboundScope.Value = previous;
            }
        }
        finally
        {
            if (takeReadLock)
                _inboundExecutionLock.ExitReadLock();
        }
    }

    private void ResetInboundWork(bool resumeDispatch = true)
    {
        _inboundExecutionLock.EnterWriteLock();
        try
        {
            _groupDeleteSequenceByGid.Clear();

            lock (_inboundDispatchLock)
            {
                _pendingDispatchItems.Clear();
                _nextInboundSequenceToDispatch = Interlocked.Read(ref _inboundMessageSequence) + 1;
            }
        }
        finally
        {
            _inboundExecutionLock.ExitWriteLock();
            if (resumeDispatch)
            {
                _inboundDispatchEnabled.Set();
            }
        }
    }

    private void RecordGroupDeleteBarrier(string groupId, long sequence)
    {
        _groupDeleteSequenceByGid.AddOrUpdate(
            groupId,
            sequence,
            (_, currentSequence) => Math.Max(currentSequence, sequence));
    }

    private bool ShouldSkipStaleGroupMembershipWork(string groupId, long sequence)
        => _groupDeleteSequenceByGid.TryGetValue(groupId, out var deleteSequence)
            && deleteSequence > sequence;

    private InboundShard[] GetInboundShards(InboundRouteKind routeKind)
        => routeKind switch
        {
            InboundRouteKind.PairShard => _pairInboundShards,
            InboundRouteKind.GroupShard => _groupInboundShards,
            _ => throw new InvalidOperationException($"Route {routeKind} is not sharded")
        };

    private int GetInboundShardIndex(string shardKey, InboundRouteKind routeKind)
    {
        var hashCode = StringComparer.Ordinal.GetHashCode(shardKey);
        var shardCount = routeKind == InboundRouteKind.PairShard ? _pairInboundShards.Length : _groupInboundShards.Length;
        return (hashCode & int.MaxValue) % shardCount;
    }

    private static string GetInboundRouteName(InboundRouteKind routeKind)
        => routeKind switch
        {
            InboundRouteKind.PairShard => "pair",
            InboundRouteKind.GroupShard => "group",
            _ => "exclusive"
        };
}
#pragma warning restore MA0040
