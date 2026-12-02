namespace LightlessSync.WebAPI.Files;

public sealed record ShardHealthSnapshot(string Host, double SmoothedBytesPerSecond, int FailureCount,
    DateTime LastFailureUtc, string? LastFailureReason, bool IsBlacklisted, double Score)
{
    public TimeSpan RetryAfter { get; init; }
}

internal enum DownloadRouteKind { Cached, PullThrough, Derived, Queued }

internal sealed record DownloadRouteCandidate(Uri RequestUri)
{
    public DownloadRouteCandidate(string directUrl) : this(new Uri(directUrl)) { }

    public string DirectUrl => RequestUri.AbsoluteUri;
    public string Origin { get; } = RequestUri.GetLeftPart(UriPartial.Authority);
    internal Xubc7DownloadRange? Xubc7Range { get; init; }
}

internal readonly record struct DownloadRouteSelection(long Bytes, DownloadRouteKind Kind,
    DownloadRoutingContext? Context, string? PreferredRegion)
{
    internal HashSet<Uri>? Attempted { get; init; }
}

public sealed class ShardHealthTracker
{
    public static readonly TimeSpan HostBlacklistDuration = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SampleLifetime = TimeSpan.FromSeconds(30);
    private readonly Lock _sync = new();
    private readonly Dictionary<string, HostHealth> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;

    private sealed class Sample
    {
        public double HeaderSeconds;
        public double BytesPerSecond;
        public DateTime HeaderAt;
        public DateTime BandwidthAt;
    }

    private sealed class HostHealth
    {
        public readonly Sample[] Samples = [new(), new(), new(), new()];
        public readonly AdaptiveThrottle Throttle = new();
        public int ActiveRequests;
        public int Bodies;
        public long Updated;
        public double BodyArea;
        public int FailureCount;
        public DateTime LastFailureUtc;
        public string? LastFailureReason;
        public long RetryStarted;
        public TimeSpan RetryDelay;
    }

    public ShardHealthTracker() : this(TimeProvider.System) { }
    internal ShardHealthTracker(TimeProvider time) => _time = time;

    private HostHealth GetHost(string origin)
    {
        if (!_hosts.TryGetValue(origin, out HostHealth? host))
        {
            host = new();
            _hosts.Add(origin, host);
        }
        return host;
    }

    private bool IsRecent(DateTime sample, DateTime now)
        => sample != default && now >= sample && now - sample < SampleLifetime;

    private static bool IsFailureUnavailable(HostHealth host, DateTime now)
        => host.LastFailureUtc != default && now >= host.LastFailureUtc && now - host.LastFailureUtc < HostBlacklistDuration;

    private TimeSpan GetRetryAfter(HostHealth host)
    {
        if (host.RetryDelay == TimeSpan.Zero) return TimeSpan.Zero;
        TimeSpan remaining = host.RetryDelay - _time.GetElapsedTime(host.RetryStarted);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private bool IsUnavailable(HostHealth host, DateTime now)
        => IsFailureUnavailable(host, now) || GetRetryAfter(host) > TimeSpan.Zero;

    private int GetTier(DownloadRouteCandidate candidate, HostHealth host, DownloadRouteSelection request, DateTime now)
        => IsUnavailable(host, now) ? 2
            : request.Context?.IsPreferred(candidate.Origin, request.PreferredRegion) == true ? 0 : 1;

    internal bool HasPreferredCandidates(IReadOnlyList<DownloadRouteCandidate> candidates,
        DownloadRouteSelection request)
    {
        if (request.PreferredRegion is null || request.Context is null) return false;
        lock (_sync)
        {
            DateTime now = _time.GetUtcNow().UtcDateTime;
            for (int index = 0; index < candidates.Count; ++index)
            {
                DownloadRouteCandidate candidate = candidates[index];
                if (request.Attempted?.Contains(candidate.RequestUri) != true
                    && GetTier(candidate, GetHost(candidate.Origin), request, now) == 0)
                    return true;
            }
        }
        return false;
    }

    private TimeSpan RecordBackoff(HostHealth host, TimeSpan delay)
    {
        var remaining = GetRetryAfter(host);
        if (delay <= remaining) return remaining;
        host.RetryStarted = _time.GetTimestamp();
        host.RetryDelay = delay;
        return delay;
    }

    private void UpdateArea(HostHealth host)
    {
        long now = _time.GetTimestamp();
        host.BodyArea += host.Bodies * _time.GetElapsedTime(host.Updated, now).TotalSeconds;
        host.Updated = now;
    }

    internal TransferReservation Reserve(IReadOnlyList<DownloadRouteCandidate> candidates, DownloadRouteSelection request,
        IReadOnlyList<DownloadRouteCandidate>? alternatives = null)
        => Select(candidates, request, alternatives, preferredOnly: false)
            ?? throw new ArgumentException("Selection requires an untried download candidate.", nameof(candidates));

    internal TransferReservation? TryReservePreferred(IReadOnlyList<DownloadRouteCandidate> candidates,
        DownloadRouteSelection request, IReadOnlyList<DownloadRouteCandidate>? alternatives = null)
        => Select(candidates, request, alternatives, preferredOnly: true);

    private TransferReservation? Select(IReadOnlyList<DownloadRouteCandidate> candidates, DownloadRouteSelection request,
        IReadOnlyList<DownloadRouteCandidate>? alternatives, bool preferredOnly)
    {
        if (candidates.Count == 0)
        {
            if (preferredOnly) return null;
            throw new ArgumentException("Selection requires download candidates.", nameof(candidates));
        }
        lock (_sync)
        {
            DateTime now = _time.GetUtcNow().UtcDateTime;
            int bestTier = preferredOnly ? 0 : 2;
            bool bestHasRange = false;
            int count = 0;
            (DownloadRouteCandidate Candidate, HostHealth Host)? first = null, second = null;
            for (int index = 0; index < candidates.Count; ++index)
            {
                DownloadRouteCandidate candidate = candidates[index];
                if (request.Attempted?.Contains(candidate.RequestUri) == true)
                    continue;

                HostHealth host = GetHost(candidate.Origin);
                int tier = GetTier(candidate, host, request, now);
                bool hasRange = tier < 2 && candidate.Xubc7Range is not null;
                if (tier > bestTier || tier == bestTier && bestHasRange && !hasRange)
                    continue;
                if (tier < bestTier || hasRange && !bestHasRange)
                {
                    bestTier = tier;
                    bestHasRange = hasRange;
                    count = 0;
                    second = null;
                }

                ++count;
                int slot = count <= 2 ? count - 1 : Random.Shared.Next(count);
                if (slot == 0) first = (candidate, host);
                else if (slot == 1) second = (candidate, host);
            }

            if (first is not { } selected)
                return null;
            if (second is { } alternate)
            {
                int comparison = GetCost(selected.Candidate, selected.Host, request, now)
                    .CompareTo(GetCost(alternate.Candidate, alternate.Host, request, now));
                if (comparison > 0 || comparison == 0 && Random.Shared.Next(2) != 0)
                    selected = alternate;
            }
            return new TransferReservation(this, selected.Candidate, request, alternatives ?? candidates);
        }
    }

    private double GetCost(DownloadRouteCandidate candidate, HostHealth host, DownloadRouteSelection request, DateTime now)
    {
        Sample sample = host.Samples[(int)request.Kind];
        double headers = IsRecent(sample.HeaderAt, now) ? sample.HeaderSeconds
            : request.Context?.HasContinentHint(candidate.Origin) == true ? 0.075 : 0.1;
        double rate = IsRecent(sample.BandwidthAt, now) ? sample.BytesPerSecond : 20 * 1024 * 1024;
        long bytes = candidate.Xubc7Range?.Cutoff.EncodedBytes ?? request.Bytes;
        return headers + Math.Max(0, bytes) * (double)(host.ActiveRequests + 1) / rate;
    }

    internal TransferReservation BeginTransfer(string url, DownloadRouteKind kind)
    {
        DownloadRouteCandidate candidate = new(url);
        lock (_sync)
            return new(this, candidate, new(0, kind, null, null));
    }

    internal sealed class TransferReservation : IDisposable
    {
        private readonly ShardHealthTracker _owner;
        private readonly HostHealth _host;
        private readonly DownloadRouteKind _kind;
        private readonly DownloadRoutingContext? _context;
        private readonly IReadOnlyList<DownloadRouteCandidate>? _alternatives;
        private readonly HashSet<Uri>? _attempted;
        private bool _active = true;
        private bool _body;
        private bool _disposed;
        private volatile bool _originRateLimited;
        private long _started;
        private long _bodyStarted;
        private double _bodyArea;
        public DownloadRouteCandidate Candidate { get; }
        public bool HasOriginRateLimit => _originRateLimited;
        public bool CanRetryOnAnotherOrigin => HasAlternative(independentCapacity: false);
        public bool CanRetryOnAnotherShard => HasAlternative(independentCapacity: true);

        internal TransferReservation(ShardHealthTracker owner, DownloadRouteCandidate candidate,
            DownloadRouteSelection request, IReadOnlyList<DownloadRouteCandidate>? candidates = null)
        {
            System.Diagnostics.Debug.Assert(owner._sync.IsHeldByCurrentThread);
            _owner = owner;
            Candidate = candidate;
            _kind = request.Kind;
            _context = request.Context;
            _alternatives = candidates;
            _attempted = request.Attempted;
            _host = owner.GetHost(candidate.Origin);
            owner.UpdateArea(_host);
            ++_host.ActiveRequests;
        }

        internal AdaptiveThrottle? GetThrottleFor(ShardHealthTracker owner, Uri uri)
            => ReferenceEquals(_owner, owner) && ReferenceEquals(Candidate.RequestUri, uri) ? _host.Throttle : null;

        private bool HasAlternative(bool independentCapacity)
        {
            if (_kind is not (DownloadRouteKind.Cached or DownloadRouteKind.PullThrough or DownloadRouteKind.Derived)
                || _alternatives is null) return false;
            lock (_owner._sync)
            {
                DateTime now = _owner._time.GetUtcNow().UtcDateTime;
                for (int index = 0; index < _alternatives.Count; ++index)
                {
                    DownloadRouteCandidate other = _alternatives[index];
                    if (string.Equals(Candidate.Origin, other.Origin, StringComparison.OrdinalIgnoreCase)
                        || _attempted?.Contains(other.RequestUri) == true
                        || independentCapacity && _context?.SharesShard(Candidate.Origin, other.Origin) == true
                        || _owner.IsUnavailable(_owner.GetHost(other.Origin), now)) continue;
                    return true;
                }
                return false;
            }
        }

        public TimeSpan RecordBackoff(TimeSpan delay)
        {
            lock (_owner._sync)
            {
                _originRateLimited = true;
                var remaining = _owner.RecordBackoff(_host, delay);
                if (_context is not null)
                    foreach (string alias in _context.GetAliases(Candidate.Origin))
                        _owner.RecordBackoff(_owner.GetHost(alias), delay);
                return remaining;
            }
        }

        public void Resume()
        {
            lock (_owner._sync)
            {
                if (_disposed || _active) return;
                _owner.UpdateArea(_host);
                ++_host.ActiveRequests;
                _active = true;
            }
        }

        public void Pause()
        {
            lock (_owner._sync) PauseLocked();
        }

        private void PauseLocked()
        {
            if (!_active) return;
            _owner.UpdateArea(_host);
            --_host.ActiveRequests;
            if (_body) --_host.Bodies;
            _active = false;
            _body = false;
        }

        public TimeSpan? TryStartRequest()
        {
            lock (_owner._sync)
            {
                if (_originRateLimited && _owner.GetRetryAfter(_host) is { Ticks: > 0 } remaining)
                    return remaining;

                _started = _owner._time.GetTimestamp();
                return null;
            }
        }

        public void HeadersReceived()
        {
            lock (_owner._sync)
            {
                _owner.UpdateArea(_host);
                DateTime now = _owner._time.GetUtcNow().UtcDateTime;
                Sample sample = _host.Samples[(int)_kind];
                double seconds = _owner._time.GetElapsedTime(_started).TotalSeconds;
                sample.HeaderSeconds = _owner.IsRecent(sample.HeaderAt, now) ? (sample.HeaderSeconds + seconds) * 0.5 : seconds;
                sample.HeaderAt = now;
                if (!_body) ++_host.Bodies;
                _body = true;
                _bodyStarted = _owner._time.GetTimestamp();
                _bodyArea = _host.BodyArea;
            }
        }

        public void Complete(long bytes, TimeSpan duration, bool bandwidthLimited)
        {
            lock (_owner._sync)
            {
                _owner.UpdateArea(_host);
                double elapsed = _owner._time.GetElapsedTime(_bodyStarted).TotalSeconds;
                double concurrency = _body && elapsed > 0 ? Math.Max(1, (_host.BodyArea - _bodyArea) / elapsed) : 1;
                _owner.RecordSuccess(_host, _kind, bytes, duration, bandwidthLimited, concurrency);
            }
        }

        public void Dispose()
        {
            lock (_owner._sync)
            {
                if (_disposed) return;
                PauseLocked();
                _disposed = true;
            }
        }
    }

    public void RecordSuccess(string url, long bytes, TimeSpan duration)
    {
        if (bytes <= 0 || duration <= TimeSpan.Zero || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return;
        lock (_sync) RecordSuccess(GetHost(uri.GetLeftPart(UriPartial.Authority)), DownloadRouteKind.Cached, bytes, duration, false, 1);
    }

    private void RecordSuccess(HostHealth host, DownloadRouteKind kind, long bytes, TimeSpan duration, bool limited, double concurrency)
    {
        DateTime now = _time.GetUtcNow().UtcDateTime;
        Sample sample = host.Samples[(int)kind];
        if (!limited && bytes >= 128 * 1024 && duration >= TimeSpan.FromMilliseconds(50))
        {
            double rate = bytes / duration.TotalSeconds * concurrency;
            sample.BytesPerSecond = IsRecent(sample.BandwidthAt, now) ? (sample.BytesPerSecond + rate) * 0.5 : rate;
            sample.BandwidthAt = now;
        }
        host.FailureCount = 0;
        host.LastFailureUtc = default;
        host.LastFailureReason = null;
    }

    public void RecordFailure(string url, Exception? ex = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return;
        lock (_sync)
        {
            HostHealth host = GetHost(uri.GetLeftPart(UriPartial.Authority));
            host.LastFailureUtc = _time.GetUtcNow().UtcDateTime;
            ++host.FailureCount;
            host.LastFailureReason = ex switch
            {
                TimeoutException => "Timeout",
                TaskCanceledException => "TaskCanceled",
                InvalidDataException => "InvalidData",
                HttpRequestException { StatusCode: { } status } => $"HttpRequestException ({(int)status})",
                null => null,
                _ => ex.GetType().Name,
            };
        }
    }

    internal AdaptiveThrottle GetThrottle(Uri uri, TransferReservation? reservation = null)
    {
        if (reservation?.GetThrottleFor(this, uri) is { } throttle) return throttle;
        lock (_sync) return GetHost(uri.GetLeftPart(UriPartial.Authority)).Throttle;
    }

    internal void ResetThrottling()
    {
        lock (_sync)
            foreach (HostHealth host in _hosts.Values)
                host.Throttle.Reset();
    }

    internal bool HasAvailableCandidate(IReadOnlyList<DownloadRouteCandidate> candidates)
    {
        lock (_sync)
        {
            DateTime now = _time.GetUtcNow().UtcDateTime;
            for (int index = 0; index < candidates.Count; ++index)
                if (!IsUnavailable(GetHost(candidates[index].Origin), now))
                    return true;
        }
        return false;
    }

    private double GetScore(HostHealth host, DateTime now)
        => IsUnavailable(host, now) ? 0 : Math.Max(1, host.Samples[0].BytesPerSecond) / (1 + Math.Max(0, host.FailureCount));

    public IReadOnlyList<ShardHealthSnapshot> GetSnapshot()
    {
        lock (_sync)
        {
            DateTime now = _time.GetUtcNow().UtcDateTime;
            return _hosts.Select(pair => new ShardHealthSnapshot(pair.Key, pair.Value.Samples[0].BytesPerSecond,
                pair.Value.FailureCount, pair.Value.LastFailureUtc, pair.Value.LastFailureReason,
                IsFailureUnavailable(pair.Value, now), GetScore(pair.Value, now))
                { RetryAfter = GetRetryAfter(pair.Value) }).ToList();
        }
    }

    public Dictionary<string, object?> GetDiagnosticInfo()
        => new()
        {
            ["shards"] = GetSnapshot().Select(snapshot => new Dictionary<string, object?>
            {
                ["host"] = snapshot.Host, ["smoothedBytesPerSecond"] = snapshot.SmoothedBytesPerSecond,
                ["failureCount"] = snapshot.FailureCount,
                ["lastFailureUtc"] = snapshot.LastFailureUtc == default ? null : snapshot.LastFailureUtc.ToString("O"),
                ["lastFailureReason"] = snapshot.LastFailureReason, ["isBlacklisted"] = snapshot.IsBlacklisted,
                ["score"] = snapshot.Score,
                ["retryAfterMilliseconds"] = snapshot.RetryAfter.TotalMilliseconds,
            }).ToList(),
        };
}