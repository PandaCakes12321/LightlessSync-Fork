using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Threading.Channels;

namespace LightlessSync.PlayerData.Pairs;

internal readonly record struct PairOutboundRecipientState(UserData User, bool SupportsDeltaUpdates);

internal interface IPairOutboundRecipientSource
{
    void CollectVisibleOutboundRecipients(Dictionary<string, PairOutboundRecipientState> destination);
}

/// <summary>
/// Coordinates sending the desired character snapshot to all visible pairs. We track the set
/// of eligible recipients and which snapshots have been successfully sent to each recipient.
/// (Or at least, where the SignalR API call succeeded - we don't actually know if they receive
/// any snapshot successfully, ultimately.)
///
/// This class also is where preparation of outbound data is initiated, like file uploads.
/// </summary>
internal sealed class PairOutboundDistributionCoordinator : IDisposable
{
    private abstract record Command;

    private sealed record ObserveDesired : Command
    {
        public PairOutboundDesiredObservation? Observation { get; set; }
    }

    private sealed record ConnectionChanged(ApiConnectionSession? Session) : Command;

    private sealed record RefreshRecipients : Command;

    private sealed record ReassertRecipient(string Uid, string Reason) : Command;

    private static readonly RefreshRecipients RefreshRecipientsCommand = new();

    // Values in Source have already been prepared. A missing field needs preparation.
    // Projection records which values are sendable - for example a file that's too big
    // to upload would be missing from Projection. Recapture invalidates Source.
    private sealed record PreparedState(
        CharacterSyncPatch Source,
        CharacterSyncPatch Projection);

    private sealed record SendPlan(
        CharacterSyncSnapshot Projection,
        PairOutboundRoute Route,
        ImmutableArray<CharacterFieldKey> Fields,
        List<UserData> Recipients,
        bool HasManipulationChanges);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly ILogger<PairOutboundDistributionCoordinator> _logger;
    private readonly IPairOutboundTransport _transport;
    private readonly LocalCharacterDataSnapshotStore _observations;
    private readonly CharacterSyncAlgebra _syncAlgebra;
    private readonly LightlessMediator _mediator;
    private readonly PairOutboundDispatchRules _dispatchRules;
    private readonly IPairOutboundRecipientSource _recipientSource;
    private readonly IApiConnectionSessionSource _sessionSource;

    private readonly Channel<Command> _commands = Channel.CreateUnbounded<Command>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly Lock _commandLock = new();
    private ObserveDesired? _pendingObservation;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _shutdownLock = new();
    private readonly Task _runTask;

    // These variables are owned by the reader loop exclusively
    // _recipientScratch is here only to avoid allocating a new dict on every CaptureEligibleRecipients invocation
    private Dictionary<string, PairOutboundRecipientState> _eligible = new(StringComparer.Ordinal);
    private Dictionary<string, PairOutboundRecipientState> _recipientScratch = new(StringComparer.Ordinal);
    // _asserted contains which snapshots have successfully been sent to each paired UID
    // (or at least, the SignalR API method succeeded - whether the other end truly received it is unknown)
    private readonly Dictionary<string, CharacterSyncSnapshot> _asserted = new(StringComparer.Ordinal);
    private ApiConnectionSession? _session;
    private CharacterSyncSnapshot? _desired; // current desired snapshot that should be sent to visible pairs
    private PreparedState? _prepared; // patches recording fields successfully prepared (e.g. uploaded files)
    private string? _preparationServiceUri;
    private DateTimeOffset? _retryAt;
    private bool _stateRefreshRequested;

    private Task? _shutdownTask;

    private int _recipientRefreshQueued;
    private int _disposed;

    public PairOutboundDistributionCoordinator(ILogger<PairOutboundDistributionCoordinator> logger,
        IPairOutboundTransport outboundTransport, LocalCharacterDataSnapshotStore observations,
        CharacterSyncAlgebra syncAlgebra, LightlessMediator mediator, PairOutboundDispatchRules dispatchRules,
        IPairOutboundRecipientSource recipientSource, IApiConnectionSessionSource sessionSource,
        ShutdownParticipants shutdownParticipants)
    {
        _logger = logger;
        _transport = outboundTransport;
        _observations = observations;
        _syncAlgebra = syncAlgebra;
        _mediator = mediator;
        _dispatchRules = dispatchRules;
        _recipientSource = recipientSource;
        _sessionSource = sessionSource;

        _runTask = Task.Run(() => RunAsync(_lifetime.Token));
        _observations.ObservationChanged += QueueObservation;
        _sessionSource.Subscribe(QueueConnectionSession);

        // Keep the initial read ordered with live observations.
        lock (_commandLock)
        {
            QueueObservation(_observations.CaptureObservation());
        }
        RecipientsChanged();
        shutdownParticipants.Register(ShutdownAsync);
    }

    internal void RecipientsChanged()
    {
        if (Interlocked.CompareExchange(ref _recipientRefreshQueued, 1, 0) != 0)
        {
            return;
        }

        if (!Queue(RefreshRecipientsCommand))
        {
            Volatile.Write(ref _recipientRefreshQueued, 0);
        }
    }

    internal void Reassert(string uid, string reason)
    {
        Queue(new ReassertRecipient(uid, reason));
    }

    public Task ShutdownAsync()
    {
        lock (_shutdownLock)
        {
            return _shutdownTask ??= Task.Run(RetireAsync);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ = ShutdownAsync();
    }

    private void QueueObservation(PairOutboundDesiredObservation? observation)
    {
        lock (_commandLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (observation is not null && _pendingObservation is { Observation: { } previous } pending)
            {
                pending.Observation = previous.RecapturedObjectKinds.Count == 0
                    ? observation
                    : observation with
                    {
                        RecapturedObjectKinds = previous.RecapturedObjectKinds.Union(observation.RecapturedObjectKinds)
                    };
                return;
            }

            _pendingObservation = null;
            ObserveDesired command = new() { Observation = observation };
            if (_commands.Writer.TryWrite(command) && observation is not null)
            {
                _pendingObservation = command;
            }
        }
    }

    private void QueueConnectionSession(ApiConnectionSession? session)
    {
        Queue(new ConnectionChanged(session));
    }

    private bool Queue(Command command)
    {
        lock (_commandLock)
        {
            _pendingObservation = null;
            return Volatile.Read(ref _disposed) == 0 && _commands.Writer.TryWrite(command);
        }
    }

    private async Task RetireAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _observations.ObservationChanged -= QueueObservation;
        _sessionSource.Unsubscribe(QueueConnectionSession);
        _commands.Writer.TryComplete();
        try
        {
            await ShutdownSequence.CancelAndDrainAsync(_lifetime, _runTask).ConfigureAwait(false);
        }
        finally
        {
            lock (_commandLock)
            {
                _pendingObservation = null;
                while (_commands.Reader.TryRead(out _))
                {
                }
            }

            _lifetime.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                DrainCommands();

                if (_retryAt is { } retryAt && retryAt > DateTimeOffset.UtcNow)
                {
                    await WaitForCommandOrRetryAsync(retryAt, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                _retryAt = null;
                if (await TryAdvanceConvergenceAsync(cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                if (!await _commands.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private bool TryReadCommand(out Command? command)
    {
        lock (_commandLock)
        {
            if (!_commands.Reader.TryRead(out command))
            {
                return false;
            }

            if (ReferenceEquals(command, _pendingObservation))
            {
                _pendingObservation = null;
            }

            return true;
        }
    }

    private void DrainCommands()
    {
        while (TryReadCommand(out var command))
        {
            switch (command)
            {
                case ObserveDesired desired:
                    ApplyDesired(desired.Observation);
                    break;
                case ConnectionChanged connection:
                    ApplyConnection(connection.Session);
                    break;
                case RefreshRecipients:
                    Volatile.Write(ref _recipientRefreshQueued, 0);
                    CaptureEligibleRecipients();
                    break;
                case ReassertRecipient reassert:
                    if (_asserted.Remove(reassert.Uid))
                    {
                        _logger.LogDebug("Invalidated outbound assertion for {uid} after {reason}", reassert.Uid,
                            reassert.Reason);
                    }

                    break;
            }
        }
    }

    private void ApplyDesired(PairOutboundDesiredObservation? observation)
    {
        _stateRefreshRequested = false;
        if (observation is null)
        {
            _desired = null;
            _prepared = null;
            _asserted.Clear();
            _retryAt = null;
            return;
        }

        _desired = observation.Snapshot;
        if (observation.RecapturedObjectKinds.Count == 0)
        {
            return;
        }

        if (_prepared is { } prepared)
        {
            var invalidated =
                _syncAlgebra.Fields.Where(field => observation.RecapturedObjectKinds.Contains(field.ObjectKind));
            _prepared = prepared with { Source = prepared.Source.Remove(invalidated) };
        }
    }

    private void ApplyConnection(ApiConnectionSession? session)
    {
        if (ReferenceEquals(_session, session))
        {
            return;
        }

        if (session is not null && !string.Equals(_preparationServiceUri, session.ServiceUri, StringComparison.Ordinal))
        {
            _prepared = null;
            _preparationServiceUri = session.ServiceUri;
        }

        _session = session;
        _asserted.Clear();
        _retryAt = null;
    }

    private void CaptureEligibleRecipients()
    {
        _recipientScratch.Clear();
        _recipientSource.CollectVisibleOutboundRecipients(_recipientScratch);
        foreach (var uid in _eligible.Keys)
        {
            if (!_recipientScratch.ContainsKey(uid))
            {
                _asserted.Remove(uid);
            }
        }

        (_eligible, _recipientScratch) = (_recipientScratch, _eligible);
    }

    private async Task WaitForCommandOrRetryAsync(DateTimeOffset retryAt, CancellationToken cancellationToken)
    {
        var delay = retryAt - DateTimeOffset.UtcNow;
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        using var retryCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        retryCancellation.CancelAfter(delay);
        try
        {
            await _commands.Reader.WaitToReadAsync(retryCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> TryAdvanceConvergenceAsync(CancellationToken cancellationToken)
    {
        if (_session is not { } session || session.Lifetime.IsCancellationRequested ||
            _desired is not { } desired || _eligible.Count == 0)
        {
            return false;
        }

        if (await TryPrepareNextFieldBatchAsync(session, desired, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (_prepared is not { } prepared || !_syncAlgebra.IsComplete(prepared.Projection))
        {
            return false;
        }

        if (CreateSendPlan(prepared) is not { } plan)
        {
            return false;
        }

        return await ExecuteSendAsync(session, plan, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryPrepareNextFieldBatchAsync(ApiConnectionSession session, CharacterSyncSnapshot desired,
        CancellationToken cancellationToken)
    {
        var current = _prepared ?? new PreparedState(CharacterSyncPatch.Empty, CharacterSyncPatch.Empty);
        var desiredAuthority = _syncAlgebra.CreatePatch(desired, _syncAlgebra.Fields);
        var needed = _syncAlgebra.Fields.Where(field =>
                !current.Source.TryGetValue(field, out var preparedValue) ||
                !desiredAuthority.TryGetValue(field, out var desiredValue) ||
                !preparedValue.SemanticallyEquals(desiredValue))
            .ToImmutableArray();
        if (needed.IsEmpty)
        {
            return false;
        }

        // We prepare things in particular order. Pulsar files get uploaded first, then modded paths,
        // then all remaining fields. Each invocation of this method does exactly one of those.
        // The calling loop continues to call this method until everything is prepared.
        ImmutableArray<CharacterFieldKey> fieldsToPrepare;
        if (needed.Any(static field => field.Type == PairChangeType.Pulsar))
        {
            fieldsToPrepare =
            [
                .. needed.Where(static field => field.Type == PairChangeType.Pulsar)
            ];
        }
        else if (needed.Any(static field => field.Type == PairChangeType.ModdedPaths))
        {
            fieldsToPrepare =
            [
                .. needed.Where(static field => field.Type == PairChangeType.ModdedPaths)
            ];
        }
        else
        {
            fieldsToPrepare = needed;
        }

        var desiredBatch = _syncAlgebra.CreatePatch(desired, fieldsToPrepare);
        var candidateProjection = current.Projection.Overlay(desiredBatch);
        var preparedProjection = candidateProjection;
        try
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime);
            if (fieldsToPrepare.Any(static field => field.Type == PairChangeType.Pulsar))
            {
                var result = await _transport
                    .PreparePulsarAsync(session, ReadPulsarData(candidateProjection), CurrentRecipientUsers(),
                        operation.Token)
                    .ConfigureAwait(false);
                if (result.ShouldRetry)
                {
                    if (result.Status == FileTransferStatus.Missing)
                    {
                        RequestStateRefresh("required Pulsar file is missing");
                    }

                    ScheduleRetry();
                    return true;
                }

                var patch = PulsarIntegration.FieldDefinition.CreatePatch(PulsarIntegration.Encode(result.Projection));
                preparedProjection = candidateProjection.Overlay(patch);
            }
            else if (fieldsToPrepare.Any(static field => field.Type == PairChangeType.ModdedPaths))
            {
                var preparedMods = NormalizePreparedModDelta(
                    await _transport.PrepareModsAsync(session,
                            _syncAlgebra.CreateSparseModDelta(candidateProjection, fieldsToPrepare),
                            CurrentRecipientUsers(), operation.Token)
                        .ConfigureAwait(false), fieldsToPrepare);
                preparedProjection = candidateProjection
                    .Overlay(_syncAlgebra.ImportPatch(new PairVisualDeltaDto(), preparedMods));
            }
        }
        catch (OperationCanceledException) when (IsOperationCancellation(session, cancellationToken))
        {
            return true;
        }
        catch (MissingLocalUploadFilesException exception)
        {
            _logger.LogWarning("Refreshing local capture because {count} required outbound files disappeared",
                exception.Hashes.Count);
            RequestStateRefresh("required local upload files changed during preparation");
            ScheduleRetry();
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Outbound resource preparation failed");
            ScheduleRetry();
            return true;
        }

        var handledSource = current.Source.Overlay(desiredBatch);
        var handledProjection = current.Projection.Overlay(preparedProjection.SelectFields(fieldsToPrepare));
        _prepared = new PreparedState(handledSource, handledProjection);
        return true;
    }

    private SendPlan? CreateSendPlan(PreparedState prepared)
    {
        var projection = _syncAlgebra.MaterializeComplete(prepared.Projection);
        List<UserData>? fullRecipients = null;
        SendPlan? delta = null;
        CharacterSyncSnapshot? lastBaseline = null;
        ImmutableArray<CharacterFieldKey> fields = [];
        PairOutboundDispatchPlan dispatch = default;
        foreach (var (uid, recipient) in _eligible)
        {
            if (!_asserted.TryGetValue(uid, out var asserted))
            {
                (fullRecipients ??= []).Add(recipient.User);
                continue;
            }

            if (!ReferenceEquals(asserted, lastBaseline))
            {
                lastBaseline = asserted;
                fields = _syncAlgebra.GetChangedFields(asserted, projection);
                dispatch = fields.IsEmpty ? default : _dispatchRules.ResolveDispatchPlan(fields);
            }

            if (fields.IsEmpty)
            {
                continue;
            }

            if (!recipient.SupportsDeltaUpdates || dispatch.Route == PairOutboundRoute.Full)
            {
                (fullRecipients ??= []).Add(recipient.User);
            }
            else if (fullRecipients is null)
            {
                delta ??= new SendPlan(projection, dispatch.Route, fields, [], dispatch.HasManipulationChanges);
                if (delta.Fields.AsSpan().SequenceEqual(fields.AsSpan()))
                {
                    delta.Recipients.Add(recipient.User);
                }
            }
        }

        return fullRecipients is null ? delta :
            new SendPlan(projection, PairOutboundRoute.Full, _syncAlgebra.Fields, fullRecipients, false);
    }

    private async Task<bool> ExecuteSendAsync(ApiConnectionSession session, SendPlan plan,
        CancellationToken cancellationToken)
    {
        try
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime);
            var sent = plan.Route switch
            {
                PairOutboundRoute.Full => await _transport.SendFullAsync(session,
                        _syncAlgebra.ExportFull(plan.Projection), plan.Recipients, operation.Token)
                    .ConfigureAwait(false),
                PairOutboundRoute.Visual => await _transport.SendVisualBatchAsync(session,
                        new PairOutboundDto<PairVisualDeltaDto>(plan.Recipients,
                            _syncAlgebra.CreateSparseVisualDelta(plan.Projection, plan.Fields)), operation.Token)
                    .ConfigureAwait(false),
                PairOutboundRoute.Mods => await _transport.SendModsAsync(session,
                        new UserModDataMessageDto(plan.Recipients,
                            _syncAlgebra.CreateSparseModDelta(plan.Projection, plan.Fields),
                            plan.HasManipulationChanges,
                            plan.Projection.GetString(PairChangeType.Manipulation, ObjectKind.Player)),
                        operation.Token)
                    .ConfigureAwait(false),
                _ => true
            };

            if (!sent)
            {
                if (plan.Route is PairOutboundRoute.Visual or PairOutboundRoute.Mods)
                {
                    foreach (var recipient in plan.Recipients)
                    {
                        _asserted.Remove(recipient.UID);
                    }
                }
                else
                {
                    ScheduleRetry();
                }

                return true;
            }

            foreach (var recipient in plan.Recipients)
            {
                _asserted[recipient.UID] = plan.Projection;
            }

            return true;
        }
        catch (OperationCanceledException) when (IsOperationCancellation(session, cancellationToken))
        {
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Outbound assertion failed");
            ScheduleRetry();
            return true;
        }
    }

    private List<UserData> CurrentRecipientUsers()
    {
        return _eligible.Values.Select(static recipient => recipient.User).ToList();
    }

    private static bool IsOperationCancellation(ApiConnectionSession session, CancellationToken actorCancellation)
    {
        return actorCancellation.IsCancellationRequested || session.Lifetime.IsCancellationRequested;
    }

    private void ScheduleRetry()
    {
        _retryAt = DateTimeOffset.UtcNow + RetryDelay;
    }

    private void RequestStateRefresh(string reason)
    {
        if (_stateRefreshRequested)
        {
            return;
        }

        _stateRefreshRequested = true;
        _mediator.Publish(new PairOutboundStateSeedRequestedMessage(TimeSpan.Zero, reason, true));
    }

    private static PulsarData? ReadPulsarData(CharacterSyncPatch projection)
    {
        return projection.TryGetString(PairChangeType.Pulsar, ObjectKind.Player, out var encoded) &&
               PulsarIntegration.TryDecode(encoded, out var data)
            ? data
            : null;
    }

    private static PairModDeltaDto NormalizePreparedModDelta(PairModDeltaDto prepared,
        IReadOnlyList<CharacterFieldKey> attemptedFields)
    {
        return new PairModDeltaDto
        {
            FileReplacements = attemptedFields.Where(static field => field.Type == PairChangeType.ModdedPaths)
                .Select(static field => field.ObjectKind)
                .Distinct()
                .ToDictionary(static objectKind => objectKind,
                    objectKind => prepared.FileReplacements.TryGetValue(objectKind, out var replacements)
                        ? replacements
                        : [])
        };
    }
}
