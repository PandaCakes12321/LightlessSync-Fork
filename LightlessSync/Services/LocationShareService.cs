using Lifestream.Enums;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.API.Dto.User;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace LightlessSync.Services
{
    public class LocationShareService : DisposableMediatorSubscriberBase
    {
        private const int LocationRetryDelayMilliseconds = 5000;
        private readonly record struct LocationCacheEntry(LocationInfo Location, DateTimeOffset ExpiresAt);

        private sealed class SnapshotUpdates
        {
            public readonly HashSet<string> Locations = new(StringComparer.Ordinal);
            public readonly HashSet<string> SharingStatus = new(StringComparer.Ordinal);
        }

        private readonly DalamudUtilService _dalamudUtilService;
        private readonly ApiController _apiController;
        private readonly IMemoryCache _locations = new MemoryCache(new MemoryCacheOptions());
        private readonly IMemoryCache _sharingStatus = new MemoryCache(new MemoryCacheOptions());
        private readonly Lock _locationUpdateLock = new();
        private CancellationTokenSource _resetToken = new();
        private SnapshotUpdates? _snapshotUpdates;
        private TaskCompletionSource? _locationPush;
        private bool _locationPushRequested;
        private long _nextLocationPush;
        private bool _disposed;
        private uint? _lastSentInstanceId;

        public LocationShareService(ILogger<LocationShareService> logger, LightlessMediator mediator, DalamudUtilService dalamudUtilService, ApiController apiController) : base(logger, mediator)
        {
            _dalamudUtilService = dalamudUtilService;
            _apiController = apiController;


            Mediator.Subscribe<DisconnectedMessage>(this, (msg) =>
            {
                CancellationTokenSource resetToken;
                lock (_locationUpdateLock)
                {
                    if (_disposed)
                        return;
                    _lastSentInstanceId = null;
                    _locationPushRequested = false;
                    _nextLocationPush = 0;
                    _snapshotUpdates = null;
                    resetToken = _resetToken;
                    _resetToken = new();
                }
                resetToken.Cancel();
                resetToken.Dispose();
                NotifyStateChanged();
            });
            Mediator.Subscribe<ConnectedMessage>(this, (msg) =>
            {
                lock (_locationUpdateLock)
                    _nextLocationPush = 0;
                PushLocation();
                _ = RequestAllLocationAsync(_apiController.RequestAllLocationInfo);
            } );
            Mediator.Subscribe<LocationSharingMessage>(this, UpdateLocationList);
            Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ => PushLocation());
            Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => CheckInstanceChange());
        }

        private void PushLocation()
            => _ = PushLocationAsync();

        private Task PushLocationAsync()
        {
            TaskCompletionSource request;
            CancellationToken resetToken;
            lock (_locationUpdateLock)
            {
                if (_disposed)
                    return Task.CompletedTask;

                _locationPushRequested = true;
                if (_locationPush is { } active)
                    return active.Task;
                if (Environment.TickCount64 < _nextLocationPush)
                    return Task.CompletedTask;

                request = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _locationPush = request;
                resetToken = _resetToken.Token;
            }

            _ = PushPendingLocationsAsync(resetToken, request);
            return request.Task;
        }

        private async Task PushPendingLocationsAsync(CancellationToken resetToken, TaskCompletionSource request)
        {
            ApiConnectionSession? session = null;
            bool succeeded = false;
            try
            {
                while (true)
                {
                    lock (_locationUpdateLock)
                    {
                        if (!IsCurrentResetToken(resetToken))
                            return;
                        _locationPushRequested = false;
                    }

                    var mapData = await _dalamudUtilService.RunOnFrameworkThread(_dalamudUtilService.GetMapData, resetToken).ConfigureAwait(false);
                    if (resetToken.IsCancellationRequested || mapData.ServerId == 0)
                        return;

                    session = _apiController.ConnectionSession;
                    if (session is null)
                        return;
                    var user = session.Connection.User;
                    bool sent = await _apiController.UpdateLocation(session,
                        new LocationDto(new UserData(user.UID, user.AliasOrUID), mapData), resetToken).ConfigureAwait(false);

                    lock (_locationUpdateLock)
                    {
                        if (!IsCurrentResetToken(resetToken)
                            || session.Lifetime.IsCancellationRequested || !sent)
                            return;

                        _lastSentInstanceId = mapData.InstanceId;
                        _nextLocationPush = 0;
                        succeeded = true;
                        if (!_locationPushRequested)
                            return;
                        succeeded = false;
                    }
                }
            }
            catch (OperationCanceledException) when (resetToken.IsCancellationRequested || session?.Lifetime.IsCancellationRequested == true)
            {
            }
            catch (Exception ex)
            {
                if (!resetToken.IsCancellationRequested && session?.Lifetime.IsCancellationRequested != true)
                    Logger.LogWarning(ex, "Could not update shared location");
            }
            finally
            {
                lock (_locationUpdateLock)
                {
                    if (IsCurrentResetToken(resetToken) && !succeeded)
                    {
                        _locationPushRequested = true;
                        _nextLocationPush = Environment.TickCount64 + LocationRetryDelayMilliseconds;
                    }
                    if (ReferenceEquals(_locationPush, request))
                        _locationPush = null;
                }
                request.TrySetResult();
            }
        }

        /// <summary> checks the location lifetime while holding _locationUpdateLock </summary>
        private bool IsCurrentResetToken(CancellationToken resetToken)
            => !_disposed && !resetToken.IsCancellationRequested && resetToken == _resetToken.Token;

        private void CheckInstanceChange()
        {
            if (_dalamudUtilService.IsZoning || !_dalamudUtilService.IsLoggedIn || !_apiController.IsConnected) return;
            uint instance = _dalamudUtilService.GetCurrentInstanceId();
            lock (_locationUpdateLock)
            {
                if (_disposed || _locationPush is not null || Environment.TickCount64 < _nextLocationPush
                    || (!_locationPushRequested && _lastSentInstanceId == instance))
                    return;
            }

            PushLocation();
        }

        internal void UpdateLocationList(LocationSharingMessage msg)
        {
            lock (_locationUpdateLock)
            {
                if (_disposed)
                    return;

                bool revoked = msg.LocationInfo.ServerId is 0;
                if (!revoked && msg.ExpireAt <= DateTimeOffset.UtcNow)
                    return;

                string uid = msg.User.UID;
                _snapshotUpdates?.Locations.Add(uid);
                if (revoked)
                {
                    if (!_locations.TryGetValue(uid, out _))
                        return;
                    _locations.Remove(uid);
                }
                else
                {
                    AddLocationInfo(uid, msg.LocationInfo, msg.ExpireAt, _resetToken.Token);
                }
            }

            NotifyStateChanged();
        }

        internal async Task RequestAllLocationAsync(Func<Task<(List<LocationWithTimeDto>, List<SharingStatusDto>)>> getLocations)
        {
            CancellationToken resetToken;
            SnapshotUpdates updates;
            lock (_locationUpdateLock)
            {
                if (_disposed || _snapshotUpdates is not null)
                    return;

                resetToken = _resetToken.Token;
                _snapshotUpdates = updates = new();
            }

            try
            {
                var (data, status) = await getLocations().ConfigureAwait(false);
                lock (_locationUpdateLock)
                {
                    if (!IsCurrentResetToken(resetToken))
                        return;

                    foreach (var dto in data)
                    {
                        string uid = dto.LocationDto.User.UID;
                        if (!updates.Locations.Contains(uid))
                            AddLocationInfo(uid, dto.LocationDto.Location, dto.ExpireAt, resetToken);
                    }

                    foreach (var dto in status)
                    {
                        if (!updates.SharingStatus.Contains(dto.User.UID))
                            AddStatus(dto.User.UID, dto.ExpireAt, resetToken);
                    }

                    _snapshotUpdates = null;
                }

                NotifyStateChanged();
            }
            catch (Exception) when (resetToken.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Could not load shared locations");
            }
            finally
            {
                lock (_locationUpdateLock)
                {
                    if (ReferenceEquals(_snapshotUpdates, updates))
                        _snapshotUpdates = null;
                }
            }
        }

        private void AddLocationInfo(string uid, LocationInfo location, DateTimeOffset expireAt, CancellationToken resetToken)
        {
            _locations.Set(uid, new LocationCacheEntry(location, expireAt), CreateCacheOptions(expireAt, resetToken));
        }

        private void AddStatus(string uid, DateTimeOffset expireAt, CancellationToken resetToken)
        {
            _sharingStatus.Set(uid, expireAt, CreateCacheOptions(expireAt, resetToken));
        }

        private static MemoryCacheEntryOptions CreateCacheOptions(DateTimeOffset expireAt, CancellationToken resetToken)
            => new MemoryCacheEntryOptions()
                .SetAbsoluteExpiration(expireAt)
                .AddExpirationToken(new CancellationChangeToken(resetToken));

        internal LocationShareSnapshot GetSnapshot(string uid)
        {
            var hasLocation = _locations.TryGetValue<LocationCacheEntry>(uid, out var location);
            var sharingUntil = _sharingStatus.TryGetValue<DateTimeOffset>(uid, out var expiresAt)
                ? expiresAt
                : DateTimeOffset.MinValue;

            return new LocationShareSnapshot(
                hasLocation ? location.Location : null,
                hasLocation ? _dalamudUtilService.LocationToString(location.Location) : string.Empty,
                hasLocation ? location.ExpiresAt : DateTimeOffset.MinValue,
                sharingUntil);
        }

        public AddressBookEntryTuple? GetAddressBookEntryByLocation(LocationInfo location)
        {
            if (location.ServerId is 0 || location.TerritoryId is 0)
            {
                return null;
            }

            var territoryHousing = (TerritoryTypeIdHousing)location.TerritoryId;

            if (territoryHousing == TerritoryTypeIdHousing.None || !Enum.IsDefined(typeof(TerritoryTypeIdHousing), territoryHousing))
            {
                return null;
            }

            var city = GetResidentialAetheryteKind(territoryHousing);

            if (city == ResidentialAetheryteKind.None)
            {
                return null;
            }

            if (location.HouseId is not 0 and not 100)
            {
                AddressBookEntryTuple addressEntry = (
                    Name: "",
                    World: (int)location.ServerId,
                    City: (int)city,
                    Ward: (int)location.WardId,
                    PropertyType: 0,
                    Plot: (int)location.HouseId,
                    Apartment: 0,
                    ApartmentSubdivision: location.DivisionId == 2,
                    AliasEnabled: false,
                    Alias: ""
                );
                return addressEntry;
            }
            else if (location.HouseId is 100)
            {
                AddressBookEntryTuple addressEntry = (
                    Name: "",
                    World: (int)location.ServerId,
                    City: (int)city,
                    Ward: (int)location.WardId,
                    PropertyType: 1,
                    Plot: 0,
                    Apartment: (int)location.RoomId,
                    ApartmentSubdivision: location.DivisionId == 2,
                    AliasEnabled: false,
                    Alias: ""
                );
                return addressEntry;
            }

            return null;
        }

        private ResidentialAetheryteKind GetResidentialAetheryteKind(TerritoryTypeIdHousing territoryHousing)
        {
            return territoryHousing.GetResidentialDistrict() switch
            {
                TerritoryTypeIdHousing.Mist => ResidentialAetheryteKind.Limsa,
                TerritoryTypeIdHousing.Lavender => ResidentialAetheryteKind.Gridania,
                TerritoryTypeIdHousing.Goblet => ResidentialAetheryteKind.Uldah,
                TerritoryTypeIdHousing.Shirogane => ResidentialAetheryteKind.Kugane,
                TerritoryTypeIdHousing.Empyream => ResidentialAetheryteKind.Foundation,
                _ => ResidentialAetheryteKind.None,
            };
        }

        public string? GetMapAddressByLocation(LocationInfo location)
        {
            string? liString = null;
            var territoryHousing = (TerritoryTypeIdHousing)location.TerritoryId;
            if (GetResidentialAetheryteKind(territoryHousing) == ResidentialAetheryteKind.None)
            {
                liString = _dalamudUtilService.LocationToLifestream(location);
            }
            return liString;
        }

        public void UpdateSharingStatus(List<string> users, DateTimeOffset expireAt)
        {
            lock (_locationUpdateLock)
            {
                if (_disposed)
                    return;

                foreach (var user in users)
                {
                    _snapshotUpdates?.SharingStatus.Add(user);
                    AddStatus(user, expireAt, _resetToken.Token);
                }
            }

            NotifyStateChanged();
        }

        private void NotifyStateChanged()
            => Mediator.Publish(new LocationShareStateChangedMessage());

        protected override void Dispose(bool disposing)
        {
            CancellationTokenSource resetToken;
            lock (_locationUpdateLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                resetToken = _resetToken;
            }
            resetToken.Cancel();
            resetToken.Dispose();
            _locations.Dispose();
            _sharingStatus.Dispose();
            base.Dispose(disposing);
        }
        
    }

    internal readonly record struct LocationShareSnapshot(
        LocationInfo? ReceivedLocation,
        string ReceivedLocationText,
        DateTimeOffset ReceivedUntil,
        DateTimeOffset SharedUntil);
}
