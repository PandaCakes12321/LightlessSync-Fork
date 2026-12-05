using Dalamud.Plugin.Services;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.LightFinder;

public sealed class LightFinderPlayerService : DisposableMediatorSubscriberBase
{
    private readonly ApiController              _apiController;
    private readonly IFramework                 _framework;
    private readonly DalamudUtilService         _dalamudUtilService;
    private readonly ActorObjectService         _actorObjectService;
    private readonly LightFinderScannerService  _scannerService;
    private readonly LightlessProfileManager    _profileManager;
    private readonly PairManager                _pairManager;

    private readonly Lock _snapshotLock = new();
    private IReadOnlyList<LightFinderPlayer> _snapshot = [];
    private int _snapshotVersion;
    private int _builtSnapshotVersion = -1;

    public LightFinderPlayerService(
        ILogger<LightFinderPlayerService> logger,
        ApiController apiController,
        IFramework framework,
        DalamudUtilService dalamudUtilService,
        ActorObjectService actorObjectService,
        LightFinderScannerService scannerService,
        LightlessProfileManager profileManager,
        PairManager pairManager,
        LightlessMediator mediator)
        : base(logger, mediator)
    {
        _apiController      = apiController;
        _framework          = framework;
        _dalamudUtilService = dalamudUtilService;
        _actorObjectService = actorObjectService;
        _scannerService     = scannerService;
        _profileManager     = profileManager;
        _pairManager        = pairManager;

        Mediator.Subscribe<LightfinderBroadcastCacheChangedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<BroadcastStatusChangedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<ActorAddressTrackedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<ActorAddressUntrackedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<ActorAddressReplacedMessage>(this, _ => InvalidateSnapshot());
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidateSnapshot());
    }

    internal int SnapshotVersion => Volatile.Read(ref _snapshotVersion);

    public IReadOnlyList<LightFinderPlayer> GetNearbyPlayers()
    {
        int version = SnapshotVersion;
        if (_builtSnapshotVersion == version)
        {
            return _snapshot;
        }

        if (!_framework.IsInFrameworkUpdateThread)
        {
            return Volatile.Read(ref _snapshot);
        }

        lock (_snapshotLock)
        {
            version = SnapshotVersion;
            if (_builtSnapshotVersion == version)
            {
                return _snapshot;
            }

            _snapshot = BuildSnapshot();
            _builtSnapshotVersion = version;
            return _snapshot;
        }
    }

    public void Target(LightFinderPlayer player)
        => _ = _dalamudUtilService.TargetPlayerAsync(player.Actor);

    public async Task OpenProfileAsync(LightFinderPlayer player)
    {
        if (player.Pair is { } pair)
        {
            Mediator.Publish(new ProfileOpenRequestedMessage(pair));
            return;
        }

        var profileUser = await _profileManager.LoadLightfinderProfileAsync(player.HashedCid).ConfigureAwait(false);
        if (profileUser is null)
        {
            Mediator.Publish(new NotificationMessage(
                "Lightfinder",
                "Unable to load this player's Lightless profile.",
                NotificationType.Warning,
                TimeSpan.FromSeconds(4)));
            return;
        }

        Mediator.Publish(new ProfileOpenRequestedMessage(profileUser, LightfinderCid: player.HashedCid));
    }

    public async Task SendPairRequestAsync(LightFinderPlayer player)
    {
        try
        {
            await _apiController.TryPairWithContentId(player.HashedCid).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to send pair request to {HashedCid}", player.HashedCid);
            Mediator.Publish(new NotificationMessage(
                "Lightfinder",
                "Unable to send the pair request.",
                NotificationType.Error,
                TimeSpan.FromSeconds(4)));
        }
    }

    private IReadOnlyList<LightFinderPlayer> BuildSnapshot()
    {
        List<KeyValuePair<string, LightFinderBroadcastEntry>> broadcasts = _scannerService.GetActiveBroadcasts(excludeLocal: true);
        if (broadcasts.Count == 0)
        {
            return [];
        }

        Dictionary<string, Pair> visiblePairs = BuildVisiblePairIndex();
        var players = new List<LightFinderPlayer>(broadcasts.Count);
        foreach ((string hashedCid, _) in broadcasts)
        {
            if (!_actorObjectService.TryGetTrackedActorByHash(hashedCid, out ActorObjectService.ActorDescriptor actor))
            {
                continue;
            }

            visiblePairs.TryGetValue(hashedCid, out Pair? pair);
            players.Add(new LightFinderPlayer(
                hashedCid,
                _dalamudUtilService.GetWorldNameFromPlayerAddress(actor.Address),
                actor,
                pair));
        }

        players.Sort(static (left, right) =>
        {
            int nameOrder = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return nameOrder != 0
                ? nameOrder
                : StringComparer.OrdinalIgnoreCase.Compare(left.World, right.World);
        });
        return players;
    }

    private Dictionary<string, Pair> BuildVisiblePairIndex()
    {
        var pairs = new Dictionary<string, Pair>(StringComparer.OrdinalIgnoreCase);
        foreach (Pair pair in _pairManager.EnumeratePairs())
        {
            if (!pair.IsVisible)
            {
                continue;
            }

            AddPairIdentifier(pairs, pair.Ident, pair);
            AddPairIdentifier(pairs, pair.LastKnownIdent, pair);
            AddPairIdentifier(pairs, pair.GetPlayerNameHash(), pair);
        }

        return pairs;
    }

    private static void AddPairIdentifier(Dictionary<string, Pair> pairs, string identifier, Pair pair)
    {
        if (!string.IsNullOrEmpty(identifier))
        {
            pairs.TryAdd(identifier, pair);
        }
    }

    private void InvalidateSnapshot()
    {
        Interlocked.Increment(ref _snapshotVersion);
        Mediator.Publish(new LightfinderNearbyPlayersChangedMessage());
    }
}

public readonly record struct LightFinderPlayer(
    string HashedCid,
    string? World,
    ActorObjectService.ActorDescriptor Actor,
    Pair? Pair)
{
    public string Name => Actor.Name;
    public string DisplayName { get; } = string.IsNullOrEmpty(World) ? Actor.Name : $"{Actor.Name} ({World})";
}
