using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Threading.Channels;

namespace LightlessSync.Services.TemporarySync;

/// <summary>
/// Coordinates temp sync reconcilers with actual API invocations.
/// A current/desired reconciler loop, reconciling local temporary sync sources
/// with claims held by the server for the current API session.
/// </summary>
internal sealed class TemporarySyncCoordinator : MediatorSubscriberBase, IHostedService
{
    private readonly ApiController _apiController;
    private readonly SourceCapture[] _sourceCaptures;
    private readonly TemporarySyncSourceReconciler[] _sourceReconcilers;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<Command> _commands = Channel.CreateUnbounded<Command>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

    private CancellationTokenSource? _hostCts;
    private Task? _workerTask;
    private int _captureResetRequested;

    private ApiConnectionSession? _session; // owned by RunAsync
    private DateTimeOffset? _nextWakeupAt; // owned by RunAsync
    private int _nextSource;

    public TemporarySyncCoordinator(
        ILogger<TemporarySyncCoordinator> logger,
        LightlessMediator mediator,
        ApiController apiController,
        IEnumerable<ITemporarySyncSource> sources)
        : this(logger, mediator, apiController, sources, TimeProvider.System)
    {
    }

    private TemporarySyncCoordinator(
        ILogger<TemporarySyncCoordinator> logger,
        LightlessMediator mediator,
        ApiController apiController,
        IEnumerable<ITemporarySyncSource> sources,
        TimeProvider timeProvider)
        : base(logger, mediator)
    {
        _apiController = apiController;
        _timeProvider = timeProvider;
        _sourceCaptures = sources.Select(static source => new SourceCapture(source)).ToArray();
        ValidateSources(_sourceCaptures);
        _sourceReconcilers = _sourceCaptures
            .Select(capture => new TemporarySyncSourceReconciler(
                capture.Provider.Source,
                Logger,
                _timeProvider))
            .ToArray();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var hostCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _hostCts = hostCts;
        _workerTask = Task.Run(() => RunAsync(hostCts.Token), CancellationToken.None);

        _apiController.SubscribeConnectionSession(QueueConnectionSession);
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => ResetSourceInputs());
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => CaptureSources());
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _apiController.UnsubscribeConnectionSession(QueueConnectionSession);
        UnsubscribeAll();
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

    private abstract record Command;
    private sealed record ConnectionSessionCommand(ApiConnectionSession? Session) : Command;
    private sealed record SourceObservationCommand(
        TemporarySyncSource Source,
        TemporarySyncObservation Observation) : Command;
    private sealed record ResetSourceInputsCommand : Command;

    private void QueueConnectionSession(ApiConnectionSession? session)
        => Enqueue(new ConnectionSessionCommand(session));

    private void CaptureSources()
    {
        if (Interlocked.Exchange(ref _captureResetRequested, 0) != 0)
        {
            foreach (var capture in _sourceCaptures)
                capture.Reset();
        }

        foreach (var capture in _sourceCaptures)
        {
            if (capture.TryCapture(Logger, out var observation))
                Enqueue(new SourceObservationCommand(capture.Provider.Source, observation));
        }
    }

    private void ResetSourceInputs()
    {
        Interlocked.Exchange(ref _captureResetRequested, 1);
        Enqueue(new ResetSourceInputsCommand());
    }

    private void Enqueue(Command command)
    {
        if (!_commands.Writer.TryWrite(command))
            Logger.LogDebug("Ignored temporary-sync input after shutdown: {Command}", command.GetType().Name);
    }

    /// <summary>
    /// The reconcile loop. Waits for work, then drains and applies any pending commands
    /// before reconciling any sources that need it.
    /// </summary>
    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await WaitForWorkAsync(cancellationToken).ConfigureAwait(false))
            {
                _nextWakeupAt = null; // methods below will determine the next scheduled wakeup time

                while (_commands.Reader.TryRead(out var command))
                    Apply(command);

                if (_session is { } session)
                    await ReconcileAndScheduleAsync(session, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Temporary-sync reconciliation stopped unexpectedly");
        }
        finally
        {
            _session = null;
            _commands.Writer.TryComplete();
        }
    }

    private async ValueTask<bool> WaitForWorkAsync(CancellationToken cancellationToken)
    {
        var deadline = _nextWakeupAt;
        if (deadline is null)
            return await _commands.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);

        var delay = deadline.Value - _timeProvider.GetUtcNow();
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

    private async Task ReconcileAndScheduleAsync(
        ApiConnectionSession session,
        CancellationToken cancellationToken)
    {
        for (int offset = 0; offset < _sourceReconcilers.Length; offset++)
        {
            int index = (_nextSource + offset) % _sourceReconcilers.Length;
            var source = _sourceReconcilers[index];
            var nextWakeupAt = source.GetDueClaimOrNextWakeup(
                _timeProvider.GetUtcNow(),
                out var claim);
            ScheduleWakeup(nextWakeupAt);

            if (claim is null)
                continue;

            _nextSource = (index + 1) % _sourceReconcilers.Length;
            if (await ReconcileAsync(session, source, claim, cancellationToken).ConfigureAwait(false))
                ScheduleWakeup(_timeProvider.GetUtcNow());
            return;
        }
    }

    private void ScheduleWakeup(DateTimeOffset? requested)
    {
        if (requested is null) return;
        if (_nextWakeupAt is null || requested < _nextWakeupAt)
            _nextWakeupAt = requested;
    }

    private void Apply(Command command)
    {
        switch (command)
        {
            case ConnectionSessionCommand connection:
                ApplyConnectionSession(connection.Session);
                break;
            case SourceObservationCommand input:
                GetSource(input.Source).SetObservation(input.Observation);
                break;
            case ResetSourceInputsCommand:
                foreach (var source in _sourceReconcilers)
                    source.SetObservation(TemporarySyncObservation.Disabled);
                break;
        }
    }

    private void ApplyConnectionSession(ApiConnectionSession? session)
    {
        _session = session;
        foreach (var source in _sourceReconcilers)
            source.ResetForSession(session?.GetTemporarySyncCapability(source.Source));
    }

    private async Task<bool> ReconcileAsync(
        ApiConnectionSession session,
        TemporarySyncSourceReconciler source,
        TemporarySyncClaimDto claim,
        CancellationToken hostCancellationToken)
    {
        try
        {
            var sentAt = _timeProvider.GetUtcNow();
            TemporarySyncClaimUpdateResultDto result = claim.ObservedHashedCids.Count == 0
                ? await _apiController.TemporarySyncClearOrConfirmEmptyClaims(
                    session,
                    claim,
                    hostCancellationToken).ConfigureAwait(false)
                : await _apiController.TemporarySyncUpdateClaimsV2(
                    session,
                    claim,
                    hostCancellationToken).ConfigureAwait(false);

            if (result.Status == TemporarySyncClaimUpdateStatus.RateLimited)
            {
                var retryAfter = TimeSpan.FromMilliseconds(Math.Max(1, result.RetryAfterMilliseconds));
                source.RecordRateLimit(claim, _timeProvider.GetUtcNow() + retryAfter);
                _apiController.ReconcileTemporarySyncPairs(session, result.Pairs);
                Logger.LogDebug(
                    "Temporary-sync {Source} claim update deferred for {RetryAfterMilliseconds} ms",
                    claim.Source,
                    result.RetryAfterMilliseconds);
                return true;
            }

            if (result.Status != TemporarySyncClaimUpdateStatus.Accepted)
            {
                throw new InvalidOperationException(
                    $"Temporary-sync {claim.Source} returned an invalid update status: {result.Status}");
            }

            source.RecordSuccess(claim, sentAt);
            _apiController.ReconcileTemporarySyncPairs(session, result.Pairs);
            Logger.LogTrace(
                "Asserted {Count} temporary-sync {Source} claims",
                claim.ObservedHashedCids.Count,
                claim.Source);
            return true;
        }
        catch (OperationCanceledException) when (hostCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (HubException ex) when (HubExceptionClassifier.IsMissingMethod(ex))
        {
            source.MarkUnsupportedForSession();
            Logger.LogWarning(
                "Temporary sync {Source} is disabled for this session because the server does not implement the required claim API",
                claim.Source);
            return true;
        }
        catch (Exception ex)
        {
            source.RecordFailure(_timeProvider.GetUtcNow());
            Logger.LogWarning(ex, "Failed to assert temporary-sync {Source} claims", claim.Source);
            return true;
        }
    }

    private TemporarySyncSourceReconciler GetSource(TemporarySyncSource source)
    {
        foreach (var candidate in _sourceReconcilers)
        {
            if (candidate.Source == source)
                return candidate;
        }

        throw new InvalidOperationException($"Temporary-sync source {source} is not registered");
    }

    private static void ValidateSources(IReadOnlyList<SourceCapture> sources)
    {
        var identities = new HashSet<TemporarySyncSource>();
        foreach (var capture in sources)
        {
            var source = capture.Provider.Source;
            if (!identities.Add(source))
                throw new InvalidOperationException($"Temporary-sync source {source} is registered more than once");
        }
    }

    private sealed class SourceCapture(ITemporarySyncSource source)
    {
        private TemporarySyncObservation? _lastObservation;
        private bool _failureLogged;

        public ITemporarySyncSource Provider { get; } = source;

        public bool TryCapture(ILogger logger, out TemporarySyncObservation observation)
        {
            try
            {
                observation = Provider.Capture();
                _failureLogged = false;
            }
            catch (Exception ex)
            {
                observation = Provider.Source == TemporarySyncSource.Nearby
                    ? TemporarySyncObservation.Disabled : TemporarySyncObservation.Unavailable;
                if (!_failureLogged)
                {
                    _failureLogged = true;
                    logger.LogWarning(ex, "Failed to read temporary-sync source {Source}", Provider.Source);
                }
            }

            if (_lastObservation is { } previous && ObservationsEqual(previous, observation))
                return false;

            _lastObservation = observation;
            return true;
        }

        public void Reset()
        {
            _lastObservation = null;
            _failureLogged = false;
        }

        private static bool ObservationsEqual(
            TemporarySyncObservation left,
            TemporarySyncObservation right)
            => left.Status == right.Status
               && left.Location == right.Location
               && (left.Status != TemporarySyncObservationStatus.Ready
                   || TemporarySyncObservation.HaveSamePeers(left.ObservedHashedCids, right.ObservedHashedCids));
    }
}