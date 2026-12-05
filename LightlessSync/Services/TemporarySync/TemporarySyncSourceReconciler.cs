using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.User;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TemporarySync;

/// <summary>
/// Maintains desired claims, retry logic, TTL refresh logic for a single source.
/// The goal is to make a 2nd source a very thin implementation of ITemporarySyncSource,
/// and leave all the other complicated logic in TemporarySync classes.
/// </summary>
internal sealed class TemporarySyncSourceReconciler(
    TemporarySyncSource source,
    ILogger logger,
    TimeProvider timeProvider)
{
    private static readonly TimeSpan ObservationStabilityDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxNearbyObservationDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinNearbyUpdateInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(2);

    private TemporarySyncObservation _observation = TemporarySyncObservation.Disabled;
    private TemporarySyncSourceCapabilitiesDto? _capability;
    private ClaimContents? _candidate;
    private ClaimContents _sent = ClaimContents.Empty;
    private DateTimeOffset _candidateReadyAt;
    private DateTimeOffset? _nearbyChangeDueAt;
    private DateTimeOffset _lastSentAt;
    private DateTimeOffset _nextNearbyUpdateAt;
    private DateTimeOffset? _retryAt;
    private DateTimeOffset? _updateRateLimitUntil;
    private DateTimeOffset? _clearRateLimitUntil;
    private long _revision;
    private bool _currentKnown;

    public TemporarySyncSource Source { get; } = source;

    private readonly record struct ClaimContents(IReadOnlyList<string> Peers, NearbySyncLocation? Location)
    {
        public static ClaimContents Empty { get; } = new([], null);
        public bool HasPeers => Peers.Count != 0;
        public bool Matches(ClaimContents other)
            => Location == other.Location && TemporarySyncObservation.HaveSamePeers(Peers, other.Peers);
    }

    public void SetObservation(TemporarySyncObservation observation)
    {
        _observation = observation;
        UpdateCandidate();
    }

    public void ResetForSession(TemporarySyncSourceCapabilitiesDto? capability)
    {
        _capability = capability;
        _candidate = null;
        _sent = ClaimContents.Empty;
        _candidateReadyAt = default;
        _nearbyChangeDueAt = null;
        _lastSentAt = default;
        _nextNearbyUpdateAt = default;
        _retryAt = null;
        _updateRateLimitUntil = null;
        _clearRateLimitUntil = null;
        _revision = 0;
        _currentKnown = true;
        UpdateCandidate();
    }

    /// <summary>
    /// Gets a due claim or its next wakeup time. Both are null when there is no work pending.
    /// </summary>
    public DateTimeOffset? GetDueClaimOrNextWakeup(
        DateTimeOffset now,
        out TemporarySyncClaimDto? dueClaim)
    {
        dueClaim = null;
        if (_capability is null
            || _observation.Status == TemporarySyncObservationStatus.Unavailable
            || _candidate is not { } candidate)
            return null;

        if (_retryAt is { } retryAt && retryAt > now)
            return retryAt;

        bool clearPreviousLocation = _sent.Location is not null && candidate.Location != _sent.Location;
        var outgoing = clearPreviousLocation ? ClaimContents.Empty : candidate;
        bool sendsPeers = outgoing.HasPeers;
        var rateLimitUntil = sendsPeers ? _updateRateLimitUntil : _clearRateLimitUntil;
        if (rateLimitUntil > now)
            return rateLimitUntil;

        bool nearby = Source == TemporarySyncSource.Nearby;
        if (nearby && sendsPeers && _nextNearbyUpdateAt > now)
            return _nextNearbyUpdateAt;

        // clear the old location before applying debounce or pacing to its replacement.
        if (!clearPreviousLocation)
        {
            bool changed = !_currentKnown || !candidate.Matches(_sent);
            if (!changed && !sendsPeers)
                return null;

            var refreshAt = _lastSentAt + TimeSpan.FromSeconds(_capability.ClaimTtlSeconds / 2d);
            var sendAt = changed ? _candidateReadyAt : refreshAt;
            if (changed && nearby)
            {
                if (_nearbyChangeDueAt is { } changeDueAt && changeDueAt < sendAt)
                    sendAt = changeDueAt;
                if (_sent.HasPeers && refreshAt < sendAt)
                    sendAt = refreshAt;
            }
            if (sendAt > now)
                return sendAt;
        }

        if (nearby && sendsPeers)
            _nextNearbyUpdateAt = now + MinNearbyUpdateInterval;
        dueClaim = new TemporarySyncClaimDto(Source, ++_revision, [.. outgoing.Peers]) { Location = outgoing.Location };
        return null;
    }

    public void RecordSuccess(TemporarySyncClaimDto claim, DateTimeOffset now)
    {
        _sent = new ClaimContents(claim.ObservedHashedCids, claim.Location);
        _lastSentAt = now;
        _nearbyChangeDueAt = null;
        _retryAt = null;
        _clearRateLimitUntil = null;
        if (_sent.HasPeers)
            _updateRateLimitUntil = null;
        _currentKnown = true;
    }

    public void RecordFailure(DateTimeOffset now)
    {
        _currentKnown = false;
        _retryAt = now + FailureRetryDelay;
    }

    public void RecordRateLimit(TemporarySyncClaimDto claim, DateTimeOffset retryAt)
    {
        _updateRateLimitUntil = retryAt;
        if (claim.ObservedHashedCids.Count == 0)
            _clearRateLimitUntil = retryAt;
    }

    private void UpdateCandidate()
    {
        if (_capability is null || _observation.Status == TemporarySyncObservationStatus.Unavailable)
            return;

        IReadOnlyList<string> desired = _observation.ObservedHashedCids;
        var stableImmediately = _observation.Status == TemporarySyncObservationStatus.Disabled;
        if (stableImmediately)
        {
            desired = [];
        }
        else if (desired.Count > _capability.MaxObservedPeers)
        {
            logger.LogWarning(
                "Temporary-sync source {Source} observed {Count} peers, exceeding the server limit of {Limit}",
                Source,
                desired.Count,
                _capability.MaxObservedPeers);
            desired = [];
            stableImmediately = true;
        }

        var candidate = desired.Count == 0 ? ClaimContents.Empty : new ClaimContents(desired, _observation.Location);
        if (_candidate is { } current && current.Matches(candidate))
        {
            if (stableImmediately)
                _candidateReadyAt = DateTimeOffset.MinValue;
            return;
        }

        _candidate = candidate;
        var observedAt = stableImmediately ? DateTimeOffset.MinValue : timeProvider.GetUtcNow();
        _candidateReadyAt = observedAt + ObservationStabilityDelay;
        if (Source == TemporarySyncSource.Nearby)
        {
            _nearbyChangeDueAt = candidate.Matches(_sent)
                ? null
                : _nearbyChangeDueAt ?? observedAt + MaxNearbyObservationDelay;
        }
        _retryAt = null;
    }
}
