using Dalamud.Plugin.Services;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.ActorTracking;

namespace LightlessSync.Services.TemporarySync;

internal sealed class NearbyTemporarySyncSource(
    LightlessConfigService config,
    IClientState clientState,
    DalamudUtilService game,
    ActorObjectService actors) : ITemporarySyncSource
{
    private IReadOnlyDictionary<string, ActorObjectService.ActorDescriptor>? _lastVisible;
    private IReadOnlyList<nint>? _lastRendered;
    private string[] _sightings = [];

    public TemporarySyncSource Source => TemporarySyncSource.Nearby;

    public TemporarySyncObservation Capture()
    {
        uint territory = clientState.TerritoryType;
        if (!config.Current.NearbySyncEnabled || !game.IsLoggedIn || game.IsZoning || clientState.IsGPosing
            || territory > ushort.MaxValue || !NearbySyncLocation.IsPublicCity((ushort)territory))
        {
            _lastVisible = null;
            _lastRendered = null;
            _sightings = [];
            return TemporarySyncObservation.Disabled;
        }

        uint world = game.GetWorldId();
        uint instance = game.GetCurrentInstanceId();
        if (world is 0 or > ushort.MaxValue || instance > 9)
            return TemporarySyncObservation.Disabled;

        var visible = actors.VisiblePlayersByHash;
        var rendered = actors.RenderedPlayerAddresses;
        if (!ReferenceEquals(_lastVisible, visible) || !ReferenceEquals(_lastRendered, rendered))
        {
            var peers = visible.Values
                .Where(actor => !actor.IsLocalPlayer && !actor.IsInGpose && actors.HasRenderedPlayerAddress(actor.Address))
                .Select(static actor => (actor.ObjectIndex, actor.HashedContentId));
            if (visible.Count > NearbySyncLocation.MaxObservedPeers)
                peers = peers.OrderBy(static peer => peer.ObjectIndex).Take(NearbySyncLocation.MaxObservedPeers);
            _sightings = peers
                .Select(static peer => peer.HashedContentId)
                .Order(StringComparer.Ordinal)
                .ToArray();
            _lastVisible = visible;
            _lastRendered = rendered;
        }

        return TemporarySyncObservation.Ready(_sightings, new NearbySyncLocation((ushort)territory, (ushort)world, (byte)instance));
    }
}
