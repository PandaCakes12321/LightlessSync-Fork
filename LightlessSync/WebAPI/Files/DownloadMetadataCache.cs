using LightlessSync.API.Dto.Files;
using LightlessSync.API.Routes;
using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files
{
    internal sealed class DownloadMetadataCache
    {
        private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);
        private readonly Lock _lock = new();
        private readonly TimeProvider _time;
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
            internal bool RequestedPreservedTexture => string.Equals(_derivedProfile, LightlessFiles.DerivedXubc7PreservedProfile, StringComparison.OrdinalIgnoreCase);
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
        }

        private long _lastCleanup;

        public DownloadMetadataCache(TimeProvider time)
        {
            _time = time;
            _lastCleanup = time.GetTimestamp();
        }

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
                viewer?.ThrowIfCancellationRequested();
                long now = _time.GetTimestamp();
                if (_time.GetElapsedTime(_lastCleanup, now) >= Lifetime)
                {
                    foreach (KeyValuePair<string, RegionCache> region in _regions)
                    {
                        foreach (KeyValuePair<Key, CachedMetadata> entry in region.Value.Cached)
                        {
                            if (!entry.Value.Metadata.CanReuse || _time.GetElapsedTime(entry.Value.Timestamp, now) >= Lifetime)
                                region.Value.Cached.Remove(entry.Key);
                        }
                        if (region.Value.Cached.Count == 0 && region.Value.Pending.Count == 0
                            && !string.Equals(region.Key, regionKey, StringComparison.Ordinal))
                            _regions.Remove(region.Key);
                    }
                    _lastCleanup = now;
                }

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

        public void Reset()
        {
            lock (_lock)
            {
                // Keep dictionary capacity for the next connection.
                foreach (RegionCache region in _regions.Values)
                {
                    region.Cached.Clear();
                    foreach (Request request in region.Pending.Values)
                        request.Source.TrySetResult(null);
                    region.Pending.Clear();
                }
                _lastCleanup = _time.GetTimestamp();
            }
        }

        private DownloadMetadata? Complete(Request request, DownloadMetadata? metadata)
        {
            lock (_lock)
            {
                RegionCache region = request.RegionCache;
                if (!region.Pending.TryGetValue(request.CacheKey, out Request? current) || !ReferenceEquals(current, request))
                    return null;

                if (metadata is { IsForbidden: true } or { FileExists: true, Size: > 0 })
                    region.Cached[request.CacheKey] = new(metadata, _time.GetTimestamp());
                region.Pending.Remove(request.CacheKey);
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

            public DownloadMetadata? Complete(DownloadFileDto? dto, DownloadRoutingContext? routing = null,
                Task<DownloadDerivedRoute?>? pendingRoute = null)
                => CompleteOwned(dto is null ? null : DownloadFileTransfer.CloneDto(dto), routing, pendingRoute);

            internal DownloadMetadata? CompleteOwned(DownloadFileDto? dto, DownloadRoutingContext? routing,
                Task<DownloadDerivedRoute?>? pendingRoute)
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
