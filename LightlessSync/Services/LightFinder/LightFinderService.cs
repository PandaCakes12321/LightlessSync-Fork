using Dalamud.Interface;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.UI;
using LightlessSync.UI.Models;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Threading.Channels;

namespace LightlessSync.Services.LightFinder;

public sealed record LightFinderBroadcastTarget
{
    private LightFinderBroadcastTarget(bool enabled, string? gid)
    {
        Enabled = enabled;
        Gid = enabled && !string.IsNullOrWhiteSpace(gid) ? gid.Trim() : null;
    }

    public bool Enabled { get; }
    public string? Gid { get; }

    public static LightFinderBroadcastTarget Create(bool enabled, string? gid = null) => new(enabled, gid);
    public static LightFinderBroadcastTarget Disabled { get; } = new(enabled: false, gid: null);
}

public sealed record LightFinderBroadcastSnapshot(
    bool Known,
    bool Enabled,
    string? ActiveGid,
    DateTimeOffset? ExpiresAt)
{
    public static LightFinderBroadcastSnapshot Unknown { get; } = new(
        Known: false,
        Enabled: false,
        ActiveGid: null,
        ExpiresAt: null);
}

/// <summary>
/// One snapshot of Lightfinder state. Current is the state observed from the server.
/// Manual is whatever the user's manual config is. Automatic comes from the estate
/// registration and auto-broadcast system. LocationResultsReady is set to true
/// whenever the location resolver finally figures out where we are. (Until that
/// happens, we don't know whether we should be broadcasting an auto-registered
/// shell or not.)
/// </summary>
public sealed record LightFinderBroadcastState(
    LightFinderBroadcastSnapshot Current,
    LightFinderBroadcastTarget Manual,
    LightFinderBroadcastTarget? Automatic,
    bool LocationResultsReady,
    bool Connected,
    string? LastError)
{
    public static LightFinderBroadcastState Initial { get; } = new(
        LightFinderBroadcastSnapshot.Unknown,
        Manual: LightFinderBroadcastTarget.Disabled,
        Automatic: null,
        LocationResultsReady: false,
        Connected: false,
        LastError: null);

    public LightFinderBroadcastTarget Desired => Automatic ?? Manual;

    public bool IsSettled => LocationResultsReady
        && Current.Known
        && Desired.Enabled == Current.Enabled
        && (!Desired.Enabled || string.Equals(Desired.Gid, Current.ActiveGid, StringComparison.Ordinal));
}

/// <summary>
/// Owns the Lightfinder broadcast state. Operates on a desired/current model.
/// Methods update the desired state, and the service worker here drives
/// the server to the desired state. Survives API disconnect/reconnect and such.
///
/// The actor loop works on a scheduled-wakeup system, where scheduling a wakeup
/// can pull in the deadline for the next wakeup (but not exceed it). Various methods
/// decide to wake up the actor later. Consequently, every method can also be woken up
/// before it actually asked, so they all need to handle that as well (it's not hard).
/// The alternative was much more complicated.
/// </summary>
public sealed class LightFinderService : IHostedService, IMediatorSubscriber
{
    private static readonly TimeSpan DisableCooldown = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AutoRefreshGracePeriod = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PeriodicReconcileInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger<LightFinderService> _logger;
    private readonly ApiController _apiController;
    private readonly LightlessConfigService _config;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly Channel<ServiceCommand> _commands = Channel.CreateUnbounded<ServiceCommand>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

    private CancellationTokenSource? _hostCts;
    private Task? _workerTask;
    private LightFinderBroadcastState _state;
    private long _lastForcedDisableUtcTicks;

    // RunAsync is the only thing that writes to all these fields.
    private LightFinderBroadcastTarget _manual;
    private LocationClassification? _locationClassification;
    private bool _autoRefresh;
    private ApiConnectionSession? _session;
    private LightFinderBroadcastSnapshot _current = LightFinderBroadcastSnapshot.Unknown;
    private string? _lastError;
    private DateTimeOffset? _nextWakeupAt;
    private bool _reconcileFailureReported;
    private LightFinderBroadcastTarget? _pendingToggleNotice;
    private bool _pendingAutoEnableNotice;
    private LightFinderBroadcastTarget? _rejectedTarget;

    public LightlessMediator Mediator { get; }

    public LightFinderBroadcastState State => Volatile.Read(ref _state);
    public bool IsLightFinderAvailable => State.Current.Known;
    public bool IsBroadcasting => State.Current is { Known: true, Enabled: true };

    public TimeSpan? RemainingTtl
    {
        get
        {
            var current = State.Current;
            return current is { Known: true, Enabled: true, ExpiresAt: { } expiry }
                ? expiry - DateTimeOffset.UtcNow
                : null;
        }
    }

    public TimeSpan? RemainingCooldown
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastForcedDisableUtcTicks);
            if (ticks == 0)
                return null;

            var remaining = DisableCooldown - (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc));
            return remaining > TimeSpan.Zero ? remaining : null;
        }
    }

    public LightFinderService(
        ILogger<LightFinderService> logger,
        LightlessMediator mediator,
        LightlessConfigService config,
        DalamudUtilService dalamudUtil,
        ApiController apiController)
    {
        _logger = logger;
        Mediator = mediator;
        _config = config;
        _dalamudUtil = dalamudUtil;
        _apiController = apiController;
        _manual = GetConfiguredBroadcastTarget(_config.Current.BroadcastEnabled);
        _autoRefresh = _config.Current.LightfinderAutoRefresh;
        _state = LightFinderBroadcastState.Initial with { Manual = _manual };
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var hostCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _hostCts = hostCts;
        _workerTask = Task.Run(() => RunAsync(hostCts.Token), CancellationToken.None);

        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => Enqueue(new SessionEndedCommand()));
        Mediator.Subscribe<ActiveServerChangedMessage>(this, _ =>
            Enqueue(new ServiceChangedCommand()));
        _config.ConfigSave += QueueConfigurationChanged;
        _config.ConfigReload += QueueConfigurationChanged;
        _apiController.SubscribeConnectionSession(QueueConnectionSession);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _apiController.UnsubscribeConnectionSession(QueueConnectionSession);
        _config.ConfigSave -= QueueConfigurationChanged;
        _config.ConfigReload -= QueueConfigurationChanged;
        Mediator.UnsubscribeAll(this);
        _commands.Writer.TryComplete();

        var hostCts = _hostCts;
        _hostCts = null;
        var workerTask = _workerTask;
        _workerTask = null;
        try
        {
            await ShutdownSequence.CancelAndDrainAsync(hostCts, workerTask).ConfigureAwait(false);
        }
        finally
        {
            hostCts?.Dispose();
        }
    }

    /// <summary>Set a new manual layer config.</summary>
    public void SetManualBroadcastDesired(LightFinderBroadcastTarget target)
        => Enqueue(new ManualDesiredCommand(target));

    /// <summary>Clears the automatic layer so the manual layer resumes control.</summary>
    public void TakeManualControl()
        => Enqueue(new TakeManualControlCommand());

    /// <summary>Replaces the automatic layer with a new target.</summary>
    public void SetAutomaticSelection(string? gid)
        => Enqueue(new AutomaticSelectionCommand(
            string.IsNullOrWhiteSpace(gid)
                ? null
                : LightFinderBroadcastTarget.Create(enabled: true, gid)));

    public void ToggleBroadcast()
        => Enqueue(new ToggleCommand());

    internal async Task<IReadOnlyDictionary<string, BroadcastStatusInfoDto>?> AreUsersBroadcastingAsync(
        List<string> hashedCids, CancellationToken cancellationToken)
    {
        var session = _apiController.ConnectionSession;
        if (session is null)
            return null;

        try
        {
            var batch = await new LightFinderApiClient(session)
                .AreUsersBroadcastingAsync(hashedCids, cancellationToken)
                .ConfigureAwait(false);
            if (session.Lifetime.IsCancellationRequested)
                return null;

            return batch?.Results;
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
            return null;
        }
    }

    private abstract record ServiceCommand;
    private abstract record SessionCommand : ServiceCommand;
    private sealed record ManualDesiredCommand(LightFinderBroadcastTarget Target) : SessionCommand;
    private sealed record AutomaticSelectionCommand(LightFinderBroadcastTarget? Automatic) : SessionCommand;
    private sealed record TakeManualControlCommand : SessionCommand;
    private sealed record ToggleCommand : SessionCommand;
    private sealed record SessionEndedCommand : ServiceCommand;
    private sealed record ConfigurationChangedCommand : ServiceCommand;
    private sealed record ConnectionSessionCommand(ApiConnectionSession? Session) : ServiceCommand;
    private sealed record ServiceChangedCommand : ServiceCommand;
    private sealed record LocationClassification(LightFinderBroadcastTarget? Automatic);

    private void Enqueue(ServiceCommand command)
    {
        if (!_commands.Writer.TryWrite(command))
            _logger.LogDebug("Ignored Lightfinder input after the service stopped: {Command}", command.GetType().Name);
    }

    private void QueueConfigurationChanged(object? sender, EventArgs args)
        => Enqueue(new ConfigurationChangedCommand());

    private void QueueConnectionSession(ApiConnectionSession? session)
        => Enqueue(new ConnectionSessionCommand(session));

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await WaitForWorkAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_commands.Reader.TryRead(out var command))
                {
                    try
                    {
                        Apply(command);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to apply Lightfinder input {Command}", command.GetType().Name);
                    }
                }

                PublishState();
                if (WakeupDue())
                {
                    _nextWakeupAt = null;
                    await ReconcileAsync(_session!, cancellationToken).ConfigureAwait(false);
                    PublishState();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lightfinder reconciliation stopped unexpectedly");
        }
        finally
        {
            _session = null;
            CommitCurrent(LightFinderBroadcastSnapshot.Unknown);
            PublishState();
            _commands.Writer.TryComplete();
        }
    }

    private async ValueTask<bool> WaitForWorkAsync(CancellationToken cancellationToken)
    {
        var nextDeadline = _session is not null && _dalamudUtil.IsLoggedIn
            ? _nextWakeupAt
            : null;
        if (nextDeadline is null)
            return await _commands.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);

        var delay = nextDeadline.Value - DateTimeOffset.UtcNow;
        if (delay <= TimeSpan.Zero)
            return true;

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(delay);
        try
        {
            return await _commands.Reader.WaitToReadAsync(deadlineCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    private bool WakeupDue()
    {
        if (_session is null || !_dalamudUtil.IsLoggedIn)
            return false;

        return _nextWakeupAt is { } deadline && deadline <= DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Requests the actor to be awoken at a later date. Note, if there's an earlier deadline
    /// already scheduled, this is a no-op. Any caller needs to be aware they could be awoken
    /// sooner than the requested deadline.
    /// </summary>
    private void ScheduleWakeup(DateTimeOffset requested)
    {
        if (_session is not null && (_nextWakeupAt is null || requested < _nextWakeupAt))
            _nextWakeupAt = requested;
    }

    private void ClearWakeup()
        => _nextWakeupAt = null;

    private void Apply(ServiceCommand command)
    {
        if (command is SessionCommand && !_dalamudUtil.IsLoggedIn)
            return;

        switch (command)
        {
            case ManualDesiredCommand manual:
                ApplyManualDesired(manual.Target);
                break;
            case AutomaticSelectionCommand automatic:
                ApplyAutomaticSelection(automatic.Automatic);
                break;
            case TakeManualControlCommand:
                ApplyTakeManualControl();
                break;
            case ToggleCommand:
                ApplyToggle();
                break;
            case SessionEndedCommand:
                ApplySessionEnded();
                break;
            case ConfigurationChangedCommand:
                ApplyConfigurationChanged();
                break;
            case ConnectionSessionCommand connection:
                ApplyConnectionSession(connection.Session);
                break;
            case ServiceChangedCommand:
                ApplyServiceChanged();
                break;
        }
    }

    private void ApplyManualDesired(LightFinderBroadcastTarget target)
    {
        if (Equals(_manual, target))
            return;

        _manual = target;
        PersistManualEnabled(target.Enabled);
        _pendingToggleNotice = null;
        _pendingAutoEnableNotice = false;
        ReconcileNow();
    }

    private void ApplyAutomaticSelection(LightFinderBroadcastTarget? automatic)
    {
        if (automatic is not null && (!automatic.Enabled || string.IsNullOrWhiteSpace(automatic.Gid)))
            return;

        var classification = new LocationClassification(automatic);
        if (Equals(classification, _locationClassification))
            return;

        _pendingToggleNotice = null;
        if (automatic is not null)
            _pendingAutoEnableNotice = false;
        _locationClassification = classification;
        ReconcileNow();
    }

    private void ApplyTakeManualControl()
    {
        if (_locationClassification is not { Automatic: not null })
            return;

        _locationClassification = new LocationClassification(Automatic: null);
        _pendingToggleNotice = null;
        _pendingAutoEnableNotice = false;
        ReconcileNow();
    }

    private void ApplyToggle()
    {
        if (!_current.Known)
        {
            Mediator.Publish(new NotificationMessage(
                "Broadcast Unavailable",
                "Lightfinder is not available on this server.",
                NotificationType.Error));
            return;
        }

        var target = (_locationClassification?.Automatic ?? _manual).Enabled
            ? LightFinderBroadcastTarget.Disabled
            : GetConfiguredBroadcastTarget(enabled: true);
        if (target.Enabled && RemainingCooldown is { } cooldown)
        {
            Mediator.Publish(new NotificationMessage(
                "Broadcast Cooldown",
                $"Please wait {cooldown.TotalSeconds:F0} seconds before re-enabling broadcast.",
                NotificationType.Warning));
            return;
        }

        if (!target.Enabled)
            Interlocked.Exchange(ref _lastForcedDisableUtcTicks, DateTime.UtcNow.Ticks);

        _manual = target;
        PersistManualEnabled(target.Enabled);
        ClearAutomaticForManualControl();
        _pendingToggleNotice = target;
        _pendingAutoEnableNotice = false;
        ReconcileNow();
    }

    private void ApplySessionEnded()
    {
        _session = null;
        _manual = LightFinderBroadcastTarget.Disabled;
        _locationClassification = null;
        PersistManualEnabled(enabled: false);
        _pendingToggleNotice = null;
        _pendingAutoEnableNotice = false;
        ResetObservedState();
    }

    private void ApplyConfigurationChanged()
    {
        var manual = GetConfiguredBroadcastTarget(_config.Current.BroadcastEnabled);
        var autoRefresh = _config.Current.LightfinderAutoRefresh;
        if (Equals(manual, _manual) && autoRefresh == _autoRefresh)
            return;

        _manual = manual;
        _autoRefresh = autoRefresh;
        _pendingToggleNotice = null;
        _pendingAutoEnableNotice = false;
        ReconcileNow();
    }

    private void ApplyServiceChanged()
    {
        _session = null;
        _manual = LightFinderBroadcastTarget.Disabled;
        _locationClassification = null;
        PersistManualEnabled(enabled: false);
        _pendingToggleNotice = null;
        _pendingAutoEnableNotice = false;
        ResetObservedState();
    }

    private void ApplyConnectionSession(ApiConnectionSession? session)
    {
        _session = session is not null && _dalamudUtil.IsLoggedIn ? session : null;
        _locationClassification = null; // estate coordinator will publish again once new session is ready
        ResetObservedState();

        if (_session is null)
            return;

        if (_config.Current.LightfinderAutoEnableOnConnect)
        {
            _manual = GetConfiguredBroadcastTarget(enabled: true);
            PersistManualEnabled(enabled: true);
            _pendingAutoEnableNotice = true;
        }
        else
        {
            _pendingAutoEnableNotice = false;
        }

        ReconcileNow();
    }

    private void ResetObservedState()
    {
        _rejectedTarget = null;
        CommitCurrent(LightFinderBroadcastSnapshot.Unknown);
        _lastError = null;
        ClearWakeup();
        _reconcileFailureReported = false;
    }

    private void ReconcileNow()
    {
        _rejectedTarget = null;
        _lastError = null;
        ScheduleWakeup(DateTimeOffset.UtcNow);
        _reconcileFailureReported = false;
    }

    private bool TryGetDesired(
        out LightFinderBroadcastTarget desired,
        out bool refreshBeforeExpiry)
    {
        if (_locationClassification is not { } classification)
        {
            desired = LightFinderBroadcastTarget.Disabled;
            refreshBeforeExpiry = false;
            return false;
        }

        desired = classification.Automatic ?? _manual;
        refreshBeforeExpiry = classification.Automatic is not null || _autoRefresh;
        return true;
    }

    private async Task ReconcileAsync(ApiConnectionSession session, CancellationToken hostCancellationToken)
    {
        if (!_dalamudUtil.IsLoggedIn)
            return;

        var policyReady = TryGetDesired(out var desired, out var refreshBeforeExpiry);
        if (policyReady && Equals(_rejectedTarget, desired))
            return;
        var previous = _current;
        var expiryDue = policyReady
            && IsSettledExpiryDue(desired, refreshBeforeExpiry, previous, DateTimeOffset.UtcNow);

        try
        {
            var observed = await ObserveBroadcastAsync(session, cancellationToken: hostCancellationToken)
                .ConfigureAwait(false);
            CommitCurrent(observed);

            if (!policyReady)
            {
                Reconciled();
                return;
            }

            if (expiryDue && !observed.Enabled)
            {
                _manual = LightFinderBroadcastTarget.Disabled;
                PersistManualEnabled(enabled: false);
                _pendingToggleNotice = null;
                _pendingAutoEnableNotice = false;
                Reconciled();
                ShowBroadcastExpiredNotification();
                return;
            }

            var alreadyObserved = TargetMatches(desired, observed);
            var refreshDue = RefreshDue(desired, refreshBeforeExpiry, observed);
            if (alreadyObserved && !refreshDue)
            {
                ApplyReconciled(desired, desiredWasAlreadyObserved: true);
                Reconciled();
                return;
            }

            var hashedCid = GetLocalHashedCid("Lightfinder reconciliation")
                ?? throw new InvalidOperationException("The local character ID is unavailable.");
            var group = desired.Gid is null
                ? null
                : new GroupBroadcastRequestDto
                {
                    HashedCID = hashedCid,
                    GID = desired.Gid,
                    Enabled = desired.Enabled,
                };

            var api = new LightFinderApiClient(session);
            if (desired.Enabled && desired.Gid is not null)
            {
                var groups = await session.InvokeAsync<List<GroupFullInfoDto>>(
                    nameof(ApiController.GroupsGetAll), [], hostCancellationToken).ConfigureAwait(false);
                var selected = groups.FirstOrDefault(shell => string.Equals(shell.GID, desired.Gid, StringComparison.Ordinal));
                if (selected is null || !PairManager.CanManageGroup(selected, session.Connection.User.UID))
                {
                    RejectBroadcast(desired, "The current account must own or moderate the selected syncshell. Choose another syncshell or disable broadcasting.");
                    return;
                }
            }

            await api.SetBroadcastStatusAsync(desired.Enabled, group, hostCancellationToken).ConfigureAwait(false);
            var confirmed = await ObserveBroadcastAsync(session, hashedCid, hostCancellationToken).ConfigureAwait(false);
            CommitCurrent(confirmed);

            if (!TargetMatches(desired, confirmed)
                || (refreshDue && RefreshDue(desired, refreshBeforeExpiry, confirmed)))
            {
                RejectBroadcast(desired, "The server did not apply the requested broadcast state. Check the server message and change the broadcast selection before trying again.");
                return;
            }

            _logger.LogInformation(
                "Lightfinder broadcast {State} (GID: {Gid})",
                desired.Enabled ? "enabled" : "disabled",
                desired.Gid);
            ApplyReconciled(desired, alreadyObserved);
            Reconciled();
        }
        catch (HubException ex) when (HubExceptionClassifier.IsMissingMethod(ex))
        {
            _logger.LogWarning(ex, "Lightfinder unavailable on server (required method missing).");
            CommitCurrent(LightFinderBroadcastSnapshot.Unknown);
            _lastError = null;
            ClearWakeup();
            if (!_reconcileFailureReported && policyReady)
            {
                _reconcileFailureReported = true;
                _pendingToggleNotice = null;
                _pendingAutoEnableNotice = false;
                Mediator.Publish(new NotificationMessage(
                    "Broadcast Unavailable",
                    "Lightfinder is not available on this server.",
                    NotificationType.Error));
            }
        }
        catch (OperationCanceledException) when (hostCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            CommitCurrent(LightFinderBroadcastSnapshot.Unknown);
            ClearWakeup();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to reconcile Lightfinder broadcast");
            _lastError = ex.Message;
            ScheduleWakeup(DateTimeOffset.UtcNow + RetryDelay);
            ScheduleRefreshOrExpiryWakeup();
        }
    }

    private void RejectBroadcast(LightFinderBroadcastTarget target, string reason)
    {
        _rejectedTarget = target;
        _lastError = reason;
        _pendingToggleNotice = null;
        _pendingAutoEnableNotice = false;
        ClearWakeup();
        _logger.LogWarning("Lightfinder broadcast rejected for {Gid}: {Reason}", target.Gid, reason);
        Mediator.Publish(new NotificationMessage("Broadcast Unavailable", reason, NotificationType.Error));
    }

    private void Reconciled()
    {
        _lastError = null;
        _reconcileFailureReported = false;

        ScheduleWakeup(DateTimeOffset.UtcNow + PeriodicReconcileInterval);
        ScheduleRefreshOrExpiryWakeup();
    }

    private void ScheduleRefreshOrExpiryWakeup()
    {
        if (TryGetDesired(out var desired, out var refreshBeforeExpiry)
            && _current is { Known: true, Enabled: true, ExpiresAt: { } expiresAt }
            && TargetMatches(desired, _current))
        {
            ScheduleWakeup(refreshBeforeExpiry
                ? expiresAt - AutoRefreshGracePeriod
                : expiresAt);
        }
    }

    private void ApplyReconciled(
        LightFinderBroadcastTarget desired,
        bool desiredWasAlreadyObserved)
    {
        if (_pendingToggleNotice is { } toggle && Equals(toggle, desired))
        {
            Mediator.Publish(new NotificationMessage(
                desired.Enabled ? "Broadcast Enabled" : "Broadcast Disabled",
                desired.Enabled
                    ? "Your Lightfinder broadcast has been enabled."
                    : "Your Lightfinder broadcast has been disabled.",
                NotificationType.Info));
            _pendingToggleNotice = null;
        }

        if (!_pendingAutoEnableNotice)
            return;

        if (_locationClassification?.Automatic is not null || desiredWasAlreadyObserved)
        {
            _pendingAutoEnableNotice = false;
        }
        else if (desired.Enabled)
        {
            Mediator.Publish(new NotificationMessage(
                "Broadcast Auto-Enabled",
                "Your Lightfinder broadcast has been automatically enabled.",
                NotificationType.Info));
            _pendingAutoEnableNotice = false;
        }
    }

    private async Task<LightFinderBroadcastSnapshot> ObserveBroadcastAsync(
        ApiConnectionSession session,
        string? hashedCid = null,
        CancellationToken cancellationToken = default)
    {
        hashedCid ??= GetLocalHashedCid("Lightfinder state check");
        if (string.IsNullOrEmpty(hashedCid))
            throw new InvalidOperationException("The local character ID is unavailable.");

        var api = new LightFinderApiClient(session);
        var info = await api.IsUserBroadcastingAsync(hashedCid, cancellationToken).ConfigureAwait(false);
        if (info?.IsBroadcasting != true)
            return new LightFinderBroadcastSnapshot(Known: true, Enabled: false, ActiveGid: null, ExpiresAt: null);

        var ttl = info.TTL;
        if (ttl is null || ttl <= TimeSpan.Zero)
            ttl = await api.GetBroadcastTtlAsync(cancellationToken).ConfigureAwait(false);
        if (ttl is null || ttl <= TimeSpan.Zero)
            return new LightFinderBroadcastSnapshot(Known: true, Enabled: false, ActiveGid: null, ExpiresAt: null);

        return new LightFinderBroadcastSnapshot(
            Known: true,
            Enabled: true,
            info.GID,
            DateTimeOffset.UtcNow + ttl.Value);
    }

    private static bool RefreshDue(
        LightFinderBroadcastTarget desired,
        bool refreshBeforeExpiry,
        LightFinderBroadcastSnapshot current)
        => refreshBeforeExpiry
            && desired.Enabled
            && TargetMatches(desired, current)
            && current.ExpiresAt is { } expiresAt
            && expiresAt - DateTimeOffset.UtcNow <= AutoRefreshGracePeriod;

    private static bool IsSettledExpiryDue(
        LightFinderBroadcastTarget desired,
        bool refreshBeforeExpiry,
        LightFinderBroadcastSnapshot current,
        DateTimeOffset now)
        => !refreshBeforeExpiry
            && current is { Known: true, Enabled: true, ExpiresAt: { } expiresAt }
            && expiresAt <= now
            && TargetMatches(desired, current);

    private static bool TargetMatches(
        LightFinderBroadcastTarget target,
        LightFinderBroadcastSnapshot current)
        => current.Known
            && target.Enabled == current.Enabled
            && (!target.Enabled || string.Equals(target.Gid, current.ActiveGid, StringComparison.Ordinal));

    private void CommitCurrent(LightFinderBroadcastSnapshot snapshot)
    {
        if (Equals(snapshot, _current))
            return;

        _current = snapshot;
        TimeSpan? remainingTtl = snapshot is { Known: true, Enabled: true, ExpiresAt: { } expiresAt }
            ? expiresAt - DateTimeOffset.UtcNow
            : null;
        Mediator.Publish(new BroadcastStatusChangedMessage(snapshot.Enabled, remainingTtl, snapshot.ActiveGid));
    }

    private void PublishState()
    {
        var snapshot = new LightFinderBroadcastState(
            _current,
            _manual,
            _locationClassification?.Automatic,
            LocationResultsReady: _locationClassification is not null,
            Connected: _session is not null && !_session.Lifetime.IsCancellationRequested,
            _lastError);
        Interlocked.Exchange(ref _state, snapshot);
    }

    private void ClearAutomaticForManualControl()
    {
        _locationClassification = _session is null && _locationClassification is null
            ? null
            : new LocationClassification(Automatic: null);
    }

    private LightFinderBroadcastTarget GetConfiguredBroadcastTarget(bool enabled)
        => LightFinderBroadcastTarget.Create(
            enabled,
            enabled && _config.Current.SyncshellFinderEnabled
                ? _config.Current.SelectedFinderSyncshell
                : null);

    private void PersistManualEnabled(bool enabled)
    {
        if (_config.Current.BroadcastEnabled == enabled)
            return;

        _config.Current.BroadcastEnabled = enabled;
        try
        {
            _config.Save();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist the manual Lightfinder preference");
        }
    }

    private string? GetLocalHashedCid(string context)
    {
        try
        {
            if (_dalamudUtil.TryGetLocalHashedCid(out var hashedCid))
                return hashedCid;
            if (_dalamudUtil.IsOnFrameworkThread)
                return _dalamudUtil.GetCID().ToString().GetHash256();

            _logger.LogDebug("Failed to resolve CID for {Context}: cached CID unavailable", context);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve CID for {Context}", context);
        }

        return null;
    }

    private void ShowBroadcastExpiredNotification()
    {
        var notification = new LightlessNotification
        {
            Id = "broadcast_expired",
            Title = "Broadcast Expired",
            Message = "Your Lightfinder broadcast has expired after 3 hours. Would you like to re-enable it?",
            Type = NotificationType.PairRequest,
            Duration = TimeSpan.FromSeconds(180),
            Actions =
            [
                new LightlessNotificationAction
                {
                    Id = "re_enable",
                    Label = "Re-enable",
                    Icon = FontAwesomeIcon.Plus,
                    Color = UIColors.Get("PairBlue"),
                    IsPrimary = true,
                    OnClick = notification =>
                    {
                        SetManualBroadcastDesired(GetConfiguredBroadcastTarget(enabled: true));
                        notification.IsDismissed = true;
                        notification.IsAnimatingOut = true;
                    },
                },
                new LightlessNotificationAction
                {
                    Id = "close",
                    Label = "Close",
                    Icon = FontAwesomeIcon.Times,
                    Color = UIColors.Get("DimRed"),
                    OnClick = notification =>
                    {
                        notification.IsDismissed = true;
                        notification.IsAnimatingOut = true;
                    },
                },
            ],
        };

        Mediator.Publish(new LightlessNotificationMessage(notification));
    }
}

internal sealed class LightFinderApiClient(ApiConnectionSession session)
{
    public Task SetBroadcastStatusAsync(
        bool enabled,
        GroupBroadcastRequestDto? group,
        CancellationToken cancellationToken)
        => session.InvokeAsync(
            nameof(ApiController.SetBroadcastStatus),
            [enabled, group],
            cancellationToken);

    public Task<BroadcastStatusInfoDto?> IsUserBroadcastingAsync(
        string hashedCid,
        CancellationToken cancellationToken)
        => session.InvokeAsync<BroadcastStatusInfoDto?>(
            nameof(ApiController.IsUserBroadcasting),
            [hashedCid],
            cancellationToken);

    public Task<BroadcastStatusBatchDto?> AreUsersBroadcastingAsync(
        List<string> hashedCids,
        CancellationToken cancellationToken)
        => session.InvokeAsync<BroadcastStatusBatchDto?>(
            nameof(ApiController.AreUsersBroadcasting),
            [hashedCids],
            cancellationToken);

    public Task<TimeSpan?> GetBroadcastTtlAsync(CancellationToken cancellationToken)
        => session.InvokeAsync<TimeSpan?>(
            nameof(ApiController.GetBroadcastTtl),
            [],
            cancellationToken);

    public Task<GroupJoinInfoDto> GroupJoinHashedAsync(
        GroupJoinHashedDto dto,
        CancellationToken cancellationToken)
        => session.InvokeAsync<GroupJoinInfoDto>(
            nameof(ApiController.GroupJoinHashed),
            [dto],
            cancellationToken);

    public Task<bool> GroupJoinFinalizeAsync(
        GroupJoinDto dto,
        CancellationToken cancellationToken)
        => session.InvokeAsync<bool>(
            nameof(ApiController.GroupJoinFinalize),
            [dto],
            cancellationToken);

    public Task<List<GroupJoinDto>> GetBroadcastedGroupsAsync(
        List<BroadcastStatusInfoDto> broadcasts,
        CancellationToken cancellationToken)
        => session.InvokeAsync<List<GroupJoinDto>>(
            nameof(ApiController.GetBroadcastedGroups),
            [broadcasts],
            cancellationToken);
}
