using System.Runtime.InteropServices;

namespace LightlessSync.FileCache;

/// <summary>
/// Keeps leased files from being automatically evicted. Explicit storage clear and
/// invalid-file removal may ignore leases. If eviction has already started for a hash,
/// acquiring a lease waits for it to finish.
/// </summary>
public sealed class CacheLeaseRegistry
{
    internal sealed class CacheLease : IDisposable, IAsyncDisposable
    {
        private CacheLeaseRegistry? _owner;
        private readonly string[] _hashes;

        internal CacheLease(CacheLeaseRegistry owner, string[] hashes)
        {
            _owner = owner;
            _hashes = hashes;
        }

        internal ReadOnlySpan<string> Hashes => _hashes;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(_hashes);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class CacheEvictionReservation : IDisposable
    {
        private CacheLeaseRegistry? _owner;
        private readonly string _hash;

        internal CacheEvictionReservation(CacheLeaseRegistry owner, string hash)
        {
            _owner = owner;
            _hash = hash;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.CompleteEviction(_hash);
        }
    }

    /// <summary>
    /// Tracks which files can be deleted during one cache cleanup.
    /// Decide once per hash: a file skipped because it was in use stays skipped
    /// for the rest of this cleanup.
    /// </summary>
    internal sealed class CacheEvictionBatch : IDisposable
    {
        private readonly CacheLeaseRegistry _owner;
        private readonly bool _ignoreLeases;
        private readonly Dictionary<string, CacheEvictionReservation?> _reservations = new(StringComparer.Ordinal);
        private bool _disposed;

        internal CacheEvictionBatch(CacheLeaseRegistry owner, bool ignoreLeases)
        {
            _owner = owner;
            _ignoreLeases = ignoreLeases;
        }

        internal int SkippedHashCount { get; private set; }
        internal IEnumerable<string> SkippedHashes
            => _reservations.Where(static entry => entry.Value is null).Select(static entry => entry.Key);

        internal bool TryReserve(string? hash)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!FileCacheKey.TryNormalizeHash(hash, out var normalizedHash))
            {
                // Files without a hash cannot have a cache lease.
                return true;
            }

            if (_reservations.TryGetValue(normalizedHash, out var existing))
            {
                return existing is not null;
            }

            var reservation = _owner.TryBeginNormalizedEviction(normalizedHash, _ignoreLeases);
            _reservations.Add(normalizedHash, reservation);
            if (reservation is not null)
                return true;

            SkippedHashCount++;
            return false;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var reservation in _reservations.Values)
            {
                reservation?.Dispose();
            }

            _reservations.Clear();
        }
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, int> _leaseCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _evictions = new(StringComparer.Ordinal);

    internal Task<CacheLease> AcquireAsync(
        IEnumerable<string> hashes,
        CancellationToken cancellationToken = default)
        => AcquireAsync(hashes, cancellationToken, skipInvalid: false);

    internal Task<CacheLease> AcquireValidHashesAsync(IEnumerable<string?> candidates, CancellationToken cancellationToken)
        => AcquireAsync(candidates, cancellationToken, skipInvalid: true);

    private async Task<CacheLease> AcquireAsync(IEnumerable<string?> hashes, CancellationToken cancellationToken, bool skipInvalid)
    {
        var normalizedHashes = NormalizeHashes(hashes, skipInvalid);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<Task>? blockers = null;
            lock (_sync)
            {
                if (_evictions.Count != 0)
                {
                    foreach (var hash in normalizedHashes)
                        if (_evictions.TryGetValue(hash, out var completion))
                            (blockers ??= []).Add(completion.Task);
                }

                if (blockers is null)
                    return LeaseHashes(normalizedHashes);
            }

            await (blockers.Count == 1 ? blockers[0] : Task.WhenAll(blockers))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Leases all requested hashes together. If any is being evicted, returns
    /// <see langword="null"/> without changing any lease counts.
    /// </summary>
    internal CacheLease? TryAcquire(IEnumerable<string> hashes)
    {
        var normalizedHashes = NormalizeHashes(hashes);

        lock (_sync)
        {
            if (_evictions.Count != 0)
            {
                foreach (var hash in normalizedHashes)
                    if (_evictions.ContainsKey(hash))
                        return null;
            }

            return LeaseHashes(normalizedHashes);
        }
    }

    private CacheLease LeaseHashes(string[] hashes)
    {
        foreach (var hash in hashes)
            CollectionsMarshal.GetValueRefOrAddDefault(_leaseCounts, hash, out _)++;
        return new CacheLease(this, hashes);
    }

    internal CacheEvictionReservation? TryBeginEviction(string hash, bool ignoreLeases = false)
    {
        if (!FileCacheKey.TryNormalizeHash(hash, out var normalizedHash))
        {
            return null;
        }

        return TryBeginNormalizedEviction(normalizedHash, ignoreLeases);
    }

    private CacheEvictionReservation? TryBeginNormalizedEviction(string hash, bool ignoreLeases)
    {
        lock (_sync)
        {
            if ((!ignoreLeases && _leaseCounts.ContainsKey(hash)) || _evictions.ContainsKey(hash))
                return null;

            _evictions.Add(hash, new(TaskCreationOptions.RunContinuationsAsynchronously));
            return new CacheEvictionReservation(this, hash);
        }
    }

    internal CacheEvictionBatch BeginEvictionBatch(bool ignoreLeases = false)
        => new(this, ignoreLeases);

    internal IReadOnlySet<string> GetLeasedHashesSnapshot()
    {
        lock (_sync)
            return _leaseCounts.Keys.ToHashSet(StringComparer.Ordinal);
    }

    private static string[] NormalizeHashes(IEnumerable<string?> hashes, bool skipInvalid = false)
    {
        HashSet<string> normalized = new(StringComparer.Ordinal);
        foreach (var hash in hashes)
        {
            if (!FileCacheKey.TryNormalizeHash(hash, out var normalizedHash))
            {
                if (skipInvalid)
                    continue;

                throw new ArgumentException("Cache leases require 40- or 64-character hexadecimal hashes.", nameof(hashes));
            }

            normalized.Add(normalizedHash);
        }

        return [.. normalized];
    }

    private void Release(string[] hashes)
    {
        lock (_sync)
        {
            foreach (var hash in hashes)
                if (--CollectionsMarshal.GetValueRefOrNullRef(_leaseCounts, hash) == 0)
                    _leaseCounts.Remove(hash);
        }
    }

    private void CompleteEviction(string hash)
    {
        TaskCompletionSource? completion;
        lock (_sync)
            _evictions.Remove(hash, out completion);

        completion!.SetResult();
    }
}
