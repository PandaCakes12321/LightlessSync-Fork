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
    private IReadOnlyList<string>? _candidateClaims;
    private IReadOnlyList<string> _sentClaims = [];
    private NearbySyncLocation? _candidateLocation;
    private NearbySyncLocation? _sentLocation;
    private DateTimeOffset _candidateSince;
    private DateTimeOffset? _nearbyChangeDueAt;
    private DateTimeOffset _lastSentAt;
    private DateTimeOffset _nextNearbyUpdateAt;
    private DateTimeOffset? _retryAt;
    private DateTimeOffset? _updateRateLimitUntil;
    private DateTimeOffset? _clearRateLimitUntil;
    private long _revision;
    private bool _currentKnown;

    public TemporarySyncSource Source { get; } = source;

    public void SetObservation(TemporarySyncObservation observation)
    {
        _observation = observation;
        UpdateCandidate();
    }

    public void ResetForSession(TemporarySyncSourceCapabilitiesDto? capability)
    {
        _capability = capability;
        _candidateClaims = null;
        _sentClaims = [];
        _candidateLocation = null;
        _sentLocation = null;
        _candidateSince = default;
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
    /// Gets a claim that's due to be sent to the server (for any reason),
    /// OR returns a time at which the coordinator should come back and
    /// ask again.
    ///
    /// Both can also be null, if there's no pending claim nor any reason
    /// to check back in later.
    /// </summary>
    public DateTimeOffset? GetDueClaimOrNextWakeup(
        DateTimeOffset now,
        out TemporarySyncClaimDto? dueClaim)
    {
        dueClaim = null;
        if (_capability is null
            || _observation.Status == TemporarySyncObservationStatus.Unavailable
            || _candidateClaims is null)
            return null;

        if (_retryAt is { } retryAt && retryAt > now)
            return retryAt;

        bool clearPreviousLocation = _sentLocation is not null && _candidateLocation != _sentLocation;
        bool sendsPeers = !clearPreviousLocation && _candidateClaims.Count > 0;
        var rateLimitUntil = sendsPeers ? _updateRateLimitUntil : _clearRateLimitUntil;
        if (rateLimitUntil > now)
            return rateLimitUntil;

        if (clearPreviousLocation)
        {
            dueClaim = new TemporarySyncClaimDto(Source, ++_revision, []);
            return null;
        }

        bool nearby = Source == TemporarySyncSource.Nearby;
        if (nearby && sendsPeers && _nextNearbyUpdateAt > now)
            return _nextNearbyUpdateAt;

        var refreshAt = _lastSentAt + RefreshInterval(_capability);
        var sendAt = refreshAt;
        if (!_currentKnown || _candidateLocation != _sentLocation
            || !TemporarySyncObservation.HaveSamePeers(_candidateClaims, _sentClaims))
        {
            sendAt = _candidateSince + ObservationStabilityDelay;
            if (_nearbyChangeDueAt is { } changeDueAt && changeDueAt < sendAt)
                sendAt = changeDueAt;
            if (nearby && _sentClaims.Count > 0 && refreshAt < sendAt)
                sendAt = refreshAt;
        }
        else if (!sendsPeers)
        {
            return null;
        }

        if (sendAt > now)
            return sendAt;

        if (nearby && sendsPeers)
            _nextNearbyUpdateAt = now + MinNearbyUpdateInterval;
        dueClaim = new TemporarySyncClaimDto(Source, ++_revision, new List<string>(_candidateClaims)) { Location = _candidateLocation };
        return null;
    }

    public void RecordSuccess(TemporarySyncClaimDto claim, DateTimeOffset now)
    {
        _sentClaims = claim.ObservedHashedCids;
        _sentLocation = claim.Location;
        _lastSentAt = now;
        _nearbyChangeDueAt = null;
        _retryAt = null;
        _clearRateLimitUntil = null;
        if (claim.ObservedHashedCids.Count != 0)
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

    public void MarkUnsupportedForSession()
    {
        _capability = null;
        _candidateClaims = null;
        _retryAt = null;
        _updateRateLimitUntil = null;
        _clearRateLimitUntil = null;
        _currentKnown = true;
    }

    private void UpdateCandidate()
    {
        if (_capability is null)
        {
            _candidateClaims = null;
            return;
        }

        if (_observation.Status == TemporarySyncObservationStatus.Unavailable)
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

        var location = desired.Count == 0 ? null : _observation.Location;
        if (_candidateClaims is not null && location == _candidateLocation
            && TemporarySyncObservation.HaveSamePeers(desired, _candidateClaims))
        {
            if (stableImmediately)
                _candidateSince = DateTimeOffset.MinValue;
            return;
        }

        _candidateClaims = desired;
        _candidateLocation = location;
        _candidateSince = stableImmediately
            ? DateTimeOffset.MinValue
            : timeProvider.GetUtcNow();
        if (Source == TemporarySyncSource.Nearby)
        {
            _nearbyChangeDueAt = location == _sentLocation && TemporarySyncObservation.HaveSamePeers(desired, _sentClaims)
                ? null
                : _nearbyChangeDueAt ?? _candidateSince + MaxNearbyObservationDelay;
        }
        _retryAt = null;
    }

    private static TimeSpan RefreshInterval(TemporarySyncSourceCapabilitiesDto capability)
        => TimeSpan.FromSeconds(capability.ClaimTtlSeconds / 2d);
}
