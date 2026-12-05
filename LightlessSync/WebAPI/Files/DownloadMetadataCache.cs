using LightlessSync.API.Dto.Files;
using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files
{
    internal sealed class DownloadMetadataCache
    {
        private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);
        private readonly Lock _lock = new();
        private readonly TimeProvider _time;
        private readonly Dictionary<string, RegionCache> _regions = new(StringComparer.Ordinal);

        internal readonly struct Key(string hash, Guid connectionId = default, string? derivedProfile = null) : IEquatable<Key>
        {
            private readonly string _hash = hash;
            private readonly Guid _connectionId = connectionId;
            private readonly string? _derivedProfile = derivedProfile;
            private readonly int _hashCode = HashCode.Combine(connectionId, StringComparer.OrdinalIgnoreCase.GetHashCode(hash),
                derivedProfile is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(derivedProfile));

            public bool Equals(Key other)
                => _connectionId == other._connectionId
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
                    return _regions.Values.Sum(static region => region.Cached.Count);
            }
        }

        public LookupResult GetOrCreate(Key cacheKey, string? preferredRegion = null)
        {
            string regionKey = preferredRegion ?? string.Empty;
            lock (_lock)
            {
                long now = _time.GetTimestamp();
                if (_time.GetElapsedTime(_lastCleanup, now) >= Lifetime)
                {
                    foreach (KeyValuePair<string, RegionCache> region in _regions)
                    {
                        foreach (KeyValuePair<Key, CachedMetadata> entry in region.Value.Cached)
                        {
                            if (_time.GetElapsedTime(entry.Value.Timestamp, now) >= Lifetime)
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
                    if (_time.GetElapsedTime(cached.Timestamp, now) < Lifetime)
                        return new(cached.Metadata, null, null);

                    regionCache.Cached.Remove(cacheKey);
                }

                if (regionCache.Pending.TryGetValue(cacheKey, out Request? existing))
                    return new(null, null, existing.Completion);

                Request request = new(this, regionCache, cacheKey);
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

        private DownloadMetadata? Complete(Request request, DownloadFileDto? dto, DownloadRoutingContext? routing = null)
        {
            DownloadMetadata? metadata = dto is null ? null : new(dto, routing);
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

        internal sealed class Request(DownloadMetadataCache cache, RegionCache region, Key cacheKey) : IDisposable
        {
            internal Key CacheKey { get; } = cacheKey;
            internal RegionCache RegionCache { get; } = region;
            internal string? PreferredRegion => RegionCache.Region;
            internal TaskCompletionSource<DownloadMetadata?> Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task<DownloadMetadata?> Completion => Source.Task;

            public DownloadMetadata? Complete(DownloadFileDto? dto, DownloadRoutingContext? routing = null)
            {
                return cache.Complete(this, dto, routing);
            }

            public void Dispose()
            {
                cache.Complete(this, null);
            }
        }
    }

    internal sealed class DownloadMetadata
    {
        private readonly DownloadFileDto _dto;
        private readonly DownloadRoutingContext? _routing;

        public DownloadMetadata(DownloadFileDto dto, DownloadRoutingContext? routing = null)
        {
            _dto = DownloadFileTransfer.CloneDto(dto);
            _routing = routing;
        }

        public string Hash => _dto.Hash;
        public bool IsForbidden => _dto.IsForbidden;
        public string ForbiddenBy => _dto.ForbiddenBy;
        public bool FileExists => _dto.FileExists;
        public long Size => _dto.Size;

        public DownloadFileTransfer CreateTransfer()
        {
            return new(_dto, _routing);
        }
    }
}
