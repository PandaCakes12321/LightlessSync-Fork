using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.LightFinder;

/// <summary>
/// Subscribes to framework updates via the mediator. Resolves the player's current
/// estate location (if any), does debouncing, and publishes the result to LightFinderService.
/// </summary>
public sealed class EstateBroadcastCoordinator(
    ILogger<EstateBroadcastCoordinator> logger,
    LightlessMediator mediator,
    EstateLocationResolver locationResolver,
    LightFinderService lightFinderService,
    LightlessConfigService configService,
    ServerConfigurationManager serverManager,
    DalamudUtilService dalamudUtil,
    ApiController apiController,
    PairManager pairManager)
    : MediatorSubscriberBase(logger, mediator), IHostedService
{
    private static readonly TimeSpan InteriorEntryDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan YardEntryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ExitDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaximumUnknownDuration = TimeSpan.FromSeconds(10);

    // here's the flow:
    //
    // on framework tick:
    //    raw resolved location (from EstateLocationResolver)
    // -> _pendingObservation for debounce
    // -> _acceptedObservation after debounce
    // -> the _acceptedObservation.Target goes into _lastConfirmedTarget
    //    once LightFinderService confirms it's published to the server
    //
    // notes:
    // 1. debounce can be skipped in some situations
    // 2. unknown locations are 'held' for a time before eventually
    //    clearing the target
    private EstateObservation? _acceptedObservation;
    private EstateObservation? _pendingObservation;
    private DateTimeOffset _pendingSince;
    private DateTimeOffset? _unknownSince;
    private EstateTarget? _lastConfirmedTarget;
    private bool _suppressStartNotification;

    private EstateLocationResolution _latestLocation =
        EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataUnavailable);

    // To keep all observation logic in one place, login and server change messages just
    // set this to 1, and then the next framework tick will see it and do the reset.
    private int _observationResetRequested = 1;

    public Task StartAsync(CancellationToken _)
    {
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => OnFrameworkTick());

        Mediator.Subscribe<DalamudLoginMessage>(this, _ =>
            Interlocked.Exchange(ref _observationResetRequested, 1));
        Mediator.Subscribe<ActiveServerChangedMessage>(this, _ =>
            Interlocked.Exchange(ref _observationResetRequested, 1));
        apiController.SubscribeConnectionSession(OnConnectionSessionChanged);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken _)
    {
        apiController.UnsubscribeConnectionSession(OnConnectionSessionChanged);
        UnsubscribeAll();
        return Task.CompletedTask;
    }

    public EstateBroadcastUiSnapshot GetUiSnapshot()
    {
        dalamudUtil.EnsureIsOnFramework();
        var config = configService.Current;
        var location = _latestLocation;
        var currentUid = apiController.UID;
        EstateBroadcastRegistration[] registrations =
        [
            .. config.EstateBroadcastRegistrations.Where(item =>
                string.Equals(item.UserUid, currentUid, StringComparison.Ordinal)),
        ];
        var currentEstateRegistered = location.Location is { } current
            && registrations.Any(item => item.IsFor(serverManager.CurrentApiUrl, currentUid, current.Address)
                && (current.Area != EstateLocationArea.Yard || item.IncludeYard));
        var statusText = BuildStatusText(
            config.EnableAutomaticEstateBroadcasting,
            location,
            currentEstateRegistered,
            _acceptedObservation,
            lightFinderService.State,
            _lastConfirmedTarget);
        return new EstateBroadcastUiSnapshot(
            config.EnableAutomaticEstateBroadcasting,
            config.NotifyOnAutomaticEstateBroadcastStart,
            config.NotifyOnAutomaticEstateBroadcastStop,
            location,
            registrations,
            statusText);
    }

    public void SetEnabled(bool enabled)
    {
        dalamudUtil.EnsureIsOnFramework();
        if (configService.Current.EnableAutomaticEstateBroadcasting == enabled)
            return;

        configService.Current.EnableAutomaticEstateBroadcasting = enabled;
        configService.Save();
        Observe(bypassDebounce: true);
    }

    public void SetNotifyOnStart(bool enabled)
    {
        if (configService.Current.NotifyOnAutomaticEstateBroadcastStart == enabled) return;
        configService.Current.NotifyOnAutomaticEstateBroadcastStart = enabled;
        configService.Save();
    }

    public void SetNotifyOnStop(bool enabled)
    {
        if (configService.Current.NotifyOnAutomaticEstateBroadcastStop == enabled) return;
        configService.Current.NotifyOnAutomaticEstateBroadcastStop = enabled;
        configService.Save();
    }

    public EstateRegistrationResult RegisterCurrentEstate(string gid, string shellName, bool includeYard)
    {
        dalamudUtil.EnsureIsOnFramework();
        if (string.IsNullOrWhiteSpace(gid))
            return EstateRegistrationResult.Error("Choose a Syncshell first.");

        var resolution = locationResolver.ResolveOnFrameworkThread();
        var serviceUri = serverManager.CurrentApiUrl;
        var userUid = apiController.UID;
        _latestLocation = resolution;
        if (string.IsNullOrWhiteSpace(userUid))
            return EstateRegistrationResult.Error("Connect to Lightless before registering an estate.");
        if (resolution.Location is not { } location)
            return EstateRegistrationResult.Error(RegistrationFailureText(resolution));
        if (!CanBroadcast(gid, userUid))
            return EstateRegistrationResult.Error("This UID cannot broadcast the selected Syncshell.");

        var registration = new EstateBroadcastRegistration
        {
            ServiceUri = serviceUri,
            UserUid = userUid,
            Estate = location.Address,
            SyncshellGid = gid.Trim(),
            LastKnownSyncshellName = ShellName(shellName, gid),
            IncludeYard = location.Address.Kind == EstateKind.House && includeYard,
        };
        var config = configService.Current;
        var registrations = new List<EstateBroadcastRegistration>(config.EstateBroadcastRegistrations);
        var index = registrations.FindIndex(item => item.IsFor(serviceUri, userUid, location.Address));
        var updated = index >= 0;
        if (updated)
            registrations[index] = registration;
        else
            registrations.Add(registration);

        config.EstateBroadcastRegistrations = registrations;
        configService.Save();
        Observe(bypassDebounce: true);
        return EstateRegistrationResult.Ok(
            $"{(updated ? "Updated" : "Registered")} {location.Address.ToDisplayString()}.");
    }

    public void UpdateRegistration(
        string serviceUri,
        string userUid,
        EstateAddress estate,
        string gid,
        string shellName,
        bool includeYard)
    {
        dalamudUtil.EnsureIsOnFramework();
        if (!estate.IsValid
            || string.IsNullOrWhiteSpace(serviceUri)
            || string.IsNullOrWhiteSpace(userUid)
            || string.IsNullOrWhiteSpace(gid))
            return;

        var config = configService.Current;
        var registrations = new List<EstateBroadcastRegistration>(config.EstateBroadcastRegistrations);
        var index = registrations.FindIndex(item => item.IsFor(serviceUri, userUid, estate));
        if (index < 0)
            return;

        registrations[index] = new EstateBroadcastRegistration
        {
            ServiceUri = serviceUri,
            UserUid = userUid,
            Estate = estate,
            SyncshellGid = gid.Trim(),
            LastKnownSyncshellName = ShellName(shellName, gid),
            IncludeYard = estate.Kind == EstateKind.House && includeYard,
        };
        config.EstateBroadcastRegistrations = registrations;
        configService.Save();
        Observe(bypassDebounce: true);
    }

    public void RemoveRegistration(string serviceUri, string userUid, EstateAddress estate)
    {
        dalamudUtil.EnsureIsOnFramework();
        var config = configService.Current;
        var registrations = new List<EstateBroadcastRegistration>(config.EstateBroadcastRegistrations);
        if (registrations.RemoveAll(item => item.IsFor(serviceUri, userUid, estate)) == 0)
            return;

        config.EstateBroadcastRegistrations = registrations;
        configService.Save();
        Observe(bypassDebounce: true);
    }

    private void OnFrameworkTick()
    {
        if (Interlocked.Exchange(ref _observationResetRequested, 0) != 0)
            ResetObservationCache();

        Observe();
        UpdateNotifications();
    }

    private void Observe(bool bypassDebounce = false)
    {
        if (!configService.Current.EnableAutomaticEstateBroadcasting)
        {
            _pendingObservation = null;
            _unknownSince = null;
            AcceptImmediately(EstateObservation.None);
        }
        else
        {
            var serviceUri = EstateBroadcastRegistration.NormalizeServiceUri(serverManager.CurrentApiUrl);
            var now = DateTimeOffset.UtcNow;
            var resolution = locationResolver.ResolveOnFrameworkThread();
            _latestLocation = resolution;
            if (resolution.Status == EstateLocationResolutionStatus.Unknown)
            {
                ObserveUnknown(now);
            }
            else
            {
                _unknownSince = null;
                ObserveKnown(FindRegisteredObservation(serviceUri, resolution), now, bypassDebounce);
            }
        }
    }

    private void ObserveUnknown(DateTimeOffset now)
    {
        _pendingObservation = null;
        _unknownSince ??= now;

        if (now - _unknownSince >= MaximumUnknownDuration)
            AcceptImmediately(EstateObservation.None);
    }

    private void ObserveKnown(EstateObservation observed, DateTimeOffset now, bool bypassDebounce)
    {
        if (SameObservationIdentity(observed, _acceptedObservation))
        {
            _pendingObservation = null;
            RefreshAcceptedMetadata(observed);
        }
        else
        {
            if (!Equals(observed, _pendingObservation))
            {
                _pendingObservation = observed;
                _pendingSince = now;
            }

            if (bypassDebounce || now - _pendingSince >= StabilityDelay(observed))
            {
                _pendingObservation = null;
                AcceptChangedObservation(observed);
            }
        }
    }

    private static TimeSpan StabilityDelay(EstateObservation observation)
        => observation.Target is null
            ? ExitDelay
            : observation.Area == EstateLocationArea.Yard ? YardEntryDelay : InteriorEntryDelay;

    private EstateObservation FindRegisteredObservation(string serviceUri, EstateLocationResolution resolution)
    {
        if (resolution.Location is not { } location)
            return EstateObservation.None;

        var userUid = apiController.UID;
        var registration = configService.Current.EstateBroadcastRegistrations
            .FirstOrDefault(item => item.IsValid
                && item.IsFor(serviceUri, userUid, location.Address)
                && (location.Area != EstateLocationArea.Yard || item.IncludeYard));
        var target = registration is null || !CanBroadcast(registration.SyncshellGid, userUid)
            ? null
            : new EstateTarget(
                registration.Estate,
                registration.SyncshellGid.Trim(),
                ShellName(registration.LastKnownSyncshellName, registration.SyncshellGid));
        return new EstateObservation(target, location.Area);
    }

    private bool CanBroadcast(string gid, string userUid)
        => apiController.ConnectionSession is not null
            && !string.IsNullOrWhiteSpace(userUid)
            && pairManager.CanManageGroup(gid, userUid);

    private void OnConnectionSessionChanged(ApiConnectionSession? _)
        => Interlocked.Exchange(ref _observationResetRequested, 1);

    private void AcceptImmediately(EstateObservation observation)
    {
        _pendingObservation = null;
        if (SameObservationIdentity(observation, _acceptedObservation))
            RefreshAcceptedMetadata(observation);
        else
            AcceptChangedObservation(observation);
    }

    private void RefreshAcceptedMetadata(EstateObservation observation)
    {
        _acceptedObservation = observation;
        if (SameTargetIdentity(_lastConfirmedTarget, observation.Target))
            _lastConfirmedTarget = observation.Target;
    }

    private void AcceptChangedObservation(EstateObservation observation)
    {
        var state = lightFinderService.State;
        _suppressStartNotification = observation.Target is { } target
            && state.Connected
            && BroadcastMatches(target.Gid, state.Current);
        _acceptedObservation = observation;
        lightFinderService.SetAutomaticSelection(observation.Target?.Gid);
    }

    private void UpdateNotifications()
    {
        var accepted = _acceptedObservation;
        if (accepted is null)
            return;

        var state = lightFinderService.State;
        var target = accepted.Target;

        // `target is not null` means this estate has a shell registered for it.
        // Yet, `state.Automatic is null` means the user intentionally overrode the automatic broadcast.
        if (target is not null && state.Automatic is null)
        {
            // So in that case, we forget about previously confirmed target and stop here.
            // No notifications at all.
            _lastConfirmedTarget = null;
            return;
        }

        if (!state.Connected || !state.Current.Known)
            return;

        if (target is not null) // this estate has a shell registered for it, and we're in it
        {
            if (!AutomaticMatches(accepted, state.Automatic)
                || !state.IsSettled)
            {
                return;
            }

            ConfirmActive(target);
            return;
        }

        if (state.Automatic is null && state.IsSettled)
            ConfirmReleased(state);
    }

    private void ConfirmActive(EstateTarget target)
    {
        var previous = _lastConfirmedTarget;
        _lastConfirmedTarget = target;

        if (previous is not null && !string.Equals(previous.Gid, target.Gid, StringComparison.Ordinal))
            NotifySwitched(previous, target);
        else if (previous is null && !_suppressStartNotification)
            NotifyStarted(target);
    }

    private void ConfirmReleased(LightFinderBroadcastState state)
    {
        var previous = _lastConfirmedTarget;
        _lastConfirmedTarget = null;
        if (previous is not null && !BroadcastMatches(previous.Gid, state.Current))
            NotifyStopped(previous);
    }

    private static bool BroadcastMatches(string gid, LightFinderBroadcastSnapshot snapshot)
        => snapshot is { Known: true, Enabled: true }
           && string.Equals(snapshot.ActiveGid, gid, StringComparison.Ordinal);


    private void ResetObservationCache()
    {
        _acceptedObservation = null;
        _pendingObservation = null;
        _unknownSince = null;
        _lastConfirmedTarget = null;
        _suppressStartNotification = false;
        _latestLocation = EstateLocationResolution.Unknown(
            EstateLocationResolutionReason.HousingDataUnavailable);
    }

    private void NotifyStarted(EstateTarget target)
    {
        if (configService.Current.NotifyOnAutomaticEstateBroadcastStart)
        {
            Mediator.Publish(new NotificationMessage(
                "Estate Syncshell Broadcast Started",
                $"Now broadcasting '{target.ShellName}' through Lightfinder.",
                NotificationType.Info,
                TimeSpan.FromSeconds(5)));
        }
    }

    private void NotifyStopped(EstateTarget target)
    {
        if (configService.Current.NotifyOnAutomaticEstateBroadcastStop)
        {
            Mediator.Publish(new NotificationMessage(
                "Estate Syncshell Broadcast Stopped",
                $"Stopped broadcasting '{target.ShellName}' through Lightfinder.",
                NotificationType.Info,
                TimeSpan.FromSeconds(5)));
        }
    }

    private void NotifySwitched(EstateTarget previous, EstateTarget current)
    {
        var config = configService.Current;
        if (config.NotifyOnAutomaticEstateBroadcastStart || config.NotifyOnAutomaticEstateBroadcastStop)
        {
            Mediator.Publish(new NotificationMessage(
                "Estate Syncshell Broadcast Switched",
                $"Lightfinder broadcast switched from '{previous.ShellName}' to '{current.ShellName}'.",
                NotificationType.Info,
                TimeSpan.FromSeconds(5)));
        }
    }

    private static string BuildStatusText(
        bool enabled,
        EstateLocationResolution location,
        bool currentEstateRegistered,
        EstateObservation? accepted,
        LightFinderBroadcastState state,
        EstateTarget? lastConfirmedTarget)
    {
        if (!enabled)
            return "Automatic estate broadcasting is off.";

        var target = accepted?.Target;
        var selected = accepted is not null && AutomaticMatches(accepted, state.Automatic);
        var releasing = accepted is not null && target is null && state.Automatic is null;
        if (state.Connected
            && (selected || releasing && lastConfirmedTarget is not null)
            && !string.IsNullOrWhiteSpace(state.LastError))
        {
            return BuildErrorText(state.LastError.Trim());
        }

        if (selected && state.IsSettled)
            return $"Broadcasting Syncshell '{target!.ShellName}' at {target.Estate.ToDisplayString()}.";

        if (accepted is null)
            return "Waiting for an estate observation on the selected service.";

        var locationStatus = location.Status switch
        {
            EstateLocationResolutionStatus.Unknown => "Waiting for stable housing data.",
            EstateLocationResolutionStatus.Resolved when !currentEstateRegistered
                => "This estate is not registered for automatic broadcasting.",
            _ => null,
        };
        if (locationStatus is not null)
            return locationStatus;

        if (!state.Connected)
            return "Waiting for a Lightless connection.";
        if (!state.Current.Known)
            return "Automatic estate broadcasting is waiting for Lightfinder to become available.";

        if (target is null && currentEstateRegistered)
            return "The registered Syncshell is unavailable to the connected UID.";

        if (target is null)
        {
            return state.Automatic is not null || (lastConfirmedTarget is not null && !state.IsSettled)
                ? "Stopping the automatic estate broadcast..."
                : "No automatic estate broadcast is active.";
        }

        if (selected)
            return $"Applying Syncshell “{target.ShellName}” for {target.Estate.ToDisplayString()}…";

        if (state.Automatic is null)
            return "Automatic estate broadcasting overriden by manual Lightfinder change. Leave and re-enter estate to resume it.";

        return $"Applying Syncshell “{target.ShellName}” for {target.Estate.ToDisplayString()}…";
    }

    private static string BuildErrorText(string error)
        => $"Lightfinder could not reach the desired broadcast state and will retry. {error}";

    private static string RegistrationFailureText(EstateLocationResolution resolution)
        => resolution.Status switch
        {
            EstateLocationResolutionStatus.Unknown => "Housing data is still loading. Try again in a moment.",
            EstateLocationResolutionStatus.NotAtEstate when resolution.Reason == EstateLocationResolutionReason.UnsupportedHousing
                => "FC private chambers, workshops, and apartment lobbies are not estate broadcast locations.",
            _ => "Stand inside a house, apartment room, or house yard before registering it.",
        };

    private static string ShellName(string? name, string gid)
        => string.IsNullOrWhiteSpace(name) ? gid.Trim() : name.Trim();

    private static bool SameObservationIdentity(EstateObservation? left, EstateObservation? right)
        => ReferenceEquals(left, right)
            || left is not null
                && right is not null
                && SameTargetIdentity(left.Target, right.Target);

    private static bool AutomaticMatches(
        EstateObservation observation,
        LightFinderBroadcastTarget? automatic)
        => observation.Target is { } target
            && automatic is { Enabled: true }
            && string.Equals(target.Gid, automatic.Gid, StringComparison.Ordinal);

    private static bool SameTargetIdentity(EstateTarget? left, EstateTarget? right)
        => ReferenceEquals(left, right)
            || left is not null
                && right is not null
                && left.Estate == right.Estate
                && string.Equals(left.Gid, right.Gid, StringComparison.Ordinal);

    private sealed record EstateTarget(
        EstateAddress Estate,
        string Gid,
        string ShellName);

    private sealed record EstateObservation(
        EstateTarget? Target,
        EstateLocationArea? Area)
    {
        public static EstateObservation None { get; } = new(Target: null, Area: null);
    }
}
