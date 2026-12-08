using LightlessSync.API.Dto.Files;
using LightlessSync.Services.TextureCompression;
using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files
{
    internal sealed class DownloadMetadataCache(TimeProvider time) : IDisposable
    {
        private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan MinimumSweepInterval = TimeSpan.FromSeconds(5);
        private readonly Lock _lock = new();
        private readonly TimeProvider _time = time;
        private readonly Dictionary<string, RegionCache> _regions = new(StringComparer.Ordinal);

        internal readonly struct Key(string hash, Guid connectionId = default, string? derivedProfile = null,
            bool requestMipRanges = false) : IEquatable<Key>
        {
            private readonly string _hash = hash;
            private readonly Guid _connectionId = connectionId;
            private readonly string? _derivedProfile = derivedProfile;
            private readonly bool _requestMipRanges = requestMipRanges;
            private readonly int _hashCode = HashCode.Combine(connectionId, StringComparer.OrdinalIgnoreCase.GetHashCode(hash),
                derivedProfile is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(derivedProfile), requestMipRanges);

            internal string Hash => _hash;
            internal bool RequestedPreservedTexture => Xubc7TextureOutputPolicy.IsPreservedProfile(_derivedProfile);
            internal bool RequestedMipRanges => _requestMipRanges;

            public bool Equals(Key other)
                => _connectionId == other._connectionId
                    && _requestMipRanges == other._requestMipRanges
                    && string.Equals(_hash, other._hash, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(_derivedProfile, other._derivedProfile, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object? obj) => obj is Key other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        internal sealed class RegionCache(string? region)
        {
            internal string? Region { get; } = region;
            internal Dictionary<Key, CachedMetadata> Cached { get; } = new();
            internal Dictionary<Key, Request> Pending { get; } = new();
            internal bool IsEmpty => Cached.Count == 0 && Pending.Count == 0;
        }

        private long _lastCleanup;
        private ITimer? _expiryTimer;
        private bool _disposed;

        public int Count
        {
            get
            {
                lock (_lock)
                    return _regions.Values.Sum(static region => region.Cached.Values.Count(static entry => entry.Metadata.IsFinal));
            }
        }

        public LookupResult GetOrCreate(Key cacheKey, string? preferredRegion = null, CancellationToken? viewer = null)
        {
            string regionKey = preferredRegion ?? string.Empty;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                viewer?.ThrowIfCancellationRequested();
                long now = _time.GetTimestamp();
                if (_expiryTimer is not null && _time.GetElapsedTime(_lastCleanup, now) >= Lifetime)
                    PruneExpired(now);

                if (!_regions.TryGetValue(regionKey, out RegionCache? regionCache))
                {
                    regionCache = new(preferredRegion);
                    _regions.Add(regionKey, regionCache);
                }

                if (regionCache.Cached.TryGetValue(cacheKey, out CachedMetadata cached))
                {
                    if (_time.GetElapsedTime(cached.Timestamp, now) < Lifetime
                        && cached.Metadata.Observe(viewer))
                        return new(cached.Metadata, null, null);

                    regionCache.Cached.Remove(cacheKey);
                }

                if (regionCache.Pending.TryGetValue(cacheKey, out Request? existing))
                {
                    if (existing.Observe(viewer)) return new(null, null, existing.Completion);
                    regionCache.Pending.Remove(cacheKey);
                    existing.Source.TrySetResult(null);
                }

                Request request = new(this, regionCache, cacheKey, viewer);
                regionCache.Pending.Add(cacheKey, request);
                return new(null, request, null);
            }
        }

        private void OnExpiry()
        {
            lock (_lock)
            {
                if (_expiryTimer is not null)
                    PruneExpired(_time.GetTimestamp());
            }
        }

        private void PruneExpired(long now)
        {
            TimeSpan next = TimeSpan.MaxValue;
            foreach (var (regionKey, region) in _regions)
            {
                foreach (var (key, entry) in region.Cached)
                {
                    TimeSpan remaining = Lifetime - _time.GetElapsedTime(entry.Timestamp, now);
                    if (remaining <= TimeSpan.Zero || !entry.Metadata.CanReuse)
                        region.Cached.Remove(key);
                    else if (remaining < next)
                        next = remaining;
                }

                if (region.IsEmpty)
                    _regions.Remove(regionKey);
            }
            _lastCleanup = now;

            if (next == TimeSpan.MaxValue)
                StopExpiry();
            else
                // group nearby expiries so a burst does not trigger a scan per file
                _expiryTimer?.Change(next < MinimumSweepInterval ? MinimumSweepInterval : next, Timeout.InfiniteTimeSpan);
        }

        private void StopExpiry()
        {
            _expiryTimer?.Dispose();
            _expiryTimer = null;
        }

        public void Reset()
        {
            lock (_lock)
                Clear();
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                Clear();
            }
        }

        private void Clear()
        {
            StopExpiry();
            foreach (RegionCache region in _regions.Values)
            {
                region.Cached.Clear();
                foreach (Request request in region.Pending.Values)
                    request.Source.TrySetResult(null);
                region.Pending.Clear();
            }
            _regions.Clear();
        }

        private DownloadMetadata? Complete(Request request, DownloadMetadata? metadata)
        {
            lock (_lock)
            {
                RegionCache region = request.RegionCache;
                if (!region.Pending.TryGetValue(request.CacheKey, out Request? current) || !ReferenceEquals(current, request))
                    return null;

                if (metadata is { IsForbidden: true } or { FileExists: true, Size: > 0 })
                {
                    long now = _time.GetTimestamp();
                    region.Cached[request.CacheKey] = new(metadata, now);
                    if (_expiryTimer is null)
                    {
                        _lastCleanup = now;
                        using AsyncFlowControl flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                        _expiryTimer = _time.CreateTimer(static state => ((DownloadMetadataCache)state!).OnExpiry(), this,
                            Lifetime, Timeout.InfiniteTimeSpan);
                    }
                }
                region.Pending.Remove(request.CacheKey);
                if (region.IsEmpty)
                    _regions.Remove(region.Region ?? string.Empty);
                request.Source.TrySetResult(metadata);
                return metadata;
            }
        }

        internal readonly record struct LookupResult(
            DownloadMetadata? Metadata, Request? OwnedRequest, Task<DownloadMetadata?>? SharedCompletion);

        internal readonly record struct CachedMetadata(DownloadMetadata Metadata, long Timestamp);

        internal sealed class Request : IDisposable
        {
            private readonly DownloadMetadataCache _cache;
            internal Key CacheKey { get; }
            internal string Hash => CacheKey.Hash;
            internal RegionCache RegionCache { get; }
            internal string? PreferredRegion => RegionCache.Region;
            internal TaskCompletionSource<DownloadMetadata?> Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task<DownloadMetadata?> Completion => Source.Task;
            internal DownloadFileInterest? Interest { get; }

            internal Request(DownloadMetadataCache cache, RegionCache region, Key key, CancellationToken? viewer)
            {
                _cache = cache;
                RegionCache = region;
                CacheKey = key;
                if (viewer is not { } token) return;
                Interest = new();
                Interest.TryObserve(token);
            }

            internal bool Observe(CancellationToken? viewer)
                => Interest?.TryObserve(viewer ?? CancellationToken.None) != false;

            internal DownloadMetadata? Complete(DownloadFileDto? dto, DownloadRoutingContext? routing = null,
                Task<DownloadDerivedRoute?>? pendingRoute = null)
                => _cache.Complete(this, dto is null ? null : new(this, dto, routing, pendingRoute));

            public void Dispose()
            {
                if (!Source.Task.IsCompleted)
                    _cache.Complete(this, null);
                Interest?.Finish(unboundOnly: true);
            }
        }
    }

    internal sealed class DownloadMetadata
    {
        private readonly DownloadFileDto _dto;
        private readonly DownloadRoutingContext? _routing;
        private readonly Task<DownloadDerivedRoute?>? _pendingRoute;
        private readonly DownloadFileInterest? _interest;
        private readonly bool _requestedPreservedTexture;
        private readonly bool _requestedMipRanges;

        internal DownloadMetadata(DownloadMetadataCache.Request request, DownloadFileDto dto, DownloadRoutingContext? routing,
            Task<DownloadDerivedRoute?>? pendingRoute)
        {
            _dto = dto;
            _routing = routing;
            _pendingRoute = dto is { FileExists: true, IsForbidden: false, Size: > 0 } ? pendingRoute : null;
            _interest = _pendingRoute is null ? null : request.Interest;
            _requestedPreservedTexture = request.CacheKey.RequestedPreservedTexture;
            _requestedMipRanges = request.CacheKey.RequestedMipRanges;
        }

        public string Hash => _dto.Hash;
        public bool IsForbidden => _dto.IsForbidden;
        public string ForbiddenBy => _dto.ForbiddenBy;
        public bool FileExists => _dto.FileExists;
        public long Size => _dto.Size;
        internal bool CanReuse => HasReusableRoute && _interest?.CanReuse != false;
        internal bool Observe(CancellationToken? viewer)
            => HasReusableRoute && _interest?.TryObserve(viewer ?? CancellationToken.None) != false;
        private bool HasReusableRoute => _pendingRoute is not { IsCompleted: true } || IsFinal;
        internal bool IsFinal => _pendingRoute is null || _pendingRoute.IsCompletedSuccessfully && _pendingRoute.Result is not null;

        public DownloadFileTransfer CreateTransfer()
        {
            var pending = _pendingRoute is { IsCompleted: false } ? _pendingRoute : null;
            var ready = pending is null && _pendingRoute is { IsCompletedSuccessfully: true } route ? route.Result : null;
            return new(_dto, _routing, pending, ready)
            {
                RequestedPreservedTexture = _requestedPreservedTexture,
                RequestedMipRanges = _requestedMipRanges,
            };
        }
    }
}
