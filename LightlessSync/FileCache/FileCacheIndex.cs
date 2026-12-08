using System.Diagnostics.CodeAnalysis;

namespace LightlessSync.FileCache;

internal sealed class FileCacheIndex : IDisposable
{
    public sealed class LoadSession : IDisposable
    {
        private readonly Dictionary<string, List<FileCacheEntity>> _sharedHashes = new(StringComparer.Ordinal);
        private FileCacheIndex? _owner;
        private bool _committed;

        internal LoadSession(FileCacheIndex owner)
            => _owner = owner;

        public bool TryAdd(FileCacheEntity entry)
        {
            ObjectDisposedException.ThrowIf(_owner is null, this);
            if (_committed)
            {
                throw new InvalidOperationException("The file cache load session is already committed.");
            }

            return _owner.TryAddLoadedEntry(entry, _sharedHashes);
        }

        public void Commit()
        {
            ObjectDisposedException.ThrowIf(_owner is null, this);
            if (_committed)
            {
                throw new InvalidOperationException("The file cache load session is already committed.");
            }

            foreach (var (hash, entries) in _sharedHashes)
                _owner._entriesByHash[hash] = FileCacheEntries.FromMultiple(entries.ToArray());
            _committed = true;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null)
            {
                return;
            }

            try
            {
                if (!_committed)
                {
                    owner.Reset(0);
                }
            }
            finally
            {
                _sharedHashes.Clear();
                owner._lock.ExitWriteLock();
            }
        }
    }

    private Dictionary<string, FileCacheEntries> _entriesByHash = new(StringComparer.Ordinal);
    private Dictionary<string, HashSet<int>> _idsByPenumbraScope = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _idByPath = new(StringComparer.OrdinalIgnoreCase);
    private FileCacheEntity?[] _entries = [];
    private Stack<int>? _freeIds;
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private int _count;
    private int _cacheCount;
    private int _nextId;

    public int Count
    {
        get
        {
            _lock.EnterReadLock();
            try
            {
                return _count;
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }
    }

    public bool IsEmpty => Count == 0;

    public bool ContainsHash(string hash)
    {
        _lock.EnterReadLock();
        try
        {
            return _entriesByHash.ContainsKey(hash);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool ContainsPath(string path)
    {
        _lock.EnterReadLock();
        try
        {
            return _idByPath.ContainsKey(path);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool TryGetByHash(string hash, out FileCacheEntries entries)
    {
        _lock.EnterReadLock();
        try
        {
            return _entriesByHash.TryGetValue(hash, out entries);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool TryGetByPath(string path, [NotNullWhen(true)] out FileCacheEntity? entry)
    {
        _lock.EnterReadLock();
        try
        {
            if (_idByPath.TryGetValue(path, out var id) && _entries[id] is { } found)
            {
                entry = found;
                return true;
            }

            entry = null;
            return false;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool TryGetSizes(string hash, out long original, out long compressed)
    {
        _lock.EnterReadLock();
        try
        {
            original = 0;
            compressed = 0;
            if (!_entriesByHash.TryGetValue(hash, out var entries))
            {
                return false;
            }

            foreach (var entry in entries)
            {
                if (original <= 0 && entry.Size > 0)
                {
                    original = entry.Size.Value;
                }

                if (compressed <= 0 && entry.CompressedSize > 0)
                {
                    compressed = entry.CompressedSize.Value;
                }

                if (original > 0 && compressed > 0)
                {
                    break;
                }
            }

            return original > 0 || compressed > 0;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public FileCacheEntity[] GetEntriesSnapshot()
    {
        _lock.EnterReadLock();
        try
        {
            var snapshot = new FileCacheEntity[_count];
            var index = 0;
            foreach (var id in _idByPath.Values)
            {
                snapshot[index++] = _entries[id]!;
            }

            return snapshot;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public FileCacheEntity[] GetPenumbraScopeSnapshot(string scope)
    {
        _lock.EnterReadLock();
        try
        {
            if (!_idsByPenumbraScope.TryGetValue(scope, out var ids))
            {
                return [];
            }

            var snapshot = new FileCacheEntity[ids.Count];
            var index = 0;
            foreach (var id in ids)
            {
                snapshot[index++] = _entries[id]!;
            }

            return snapshot;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public FileCacheEntity[] GetCacheSnapshot()
    {
        _lock.EnterReadLock();
        try
        {
            if (_cacheCount == 0)
            {
                return [];
            }

            FileCacheEntity[] snapshot = new FileCacheEntity[_cacheCount];
            int index = 0;
            foreach (var (path, id) in _idByPath)
            {
                if (path.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    snapshot[index++] = _entries[id]!;
                }
            }

            return snapshot;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public string[] GetPenumbraScopesSnapshot()
    {
        _lock.EnterReadLock();
        try
        {
            return [.. _idsByPenumbraScope.Keys];
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public FileCacheSnapshotEntry[] GetPersistenceSnapshot()
    {
        _lock.EnterReadLock();
        try
        {
            var snapshot = new FileCacheSnapshotEntry[_count];
            var index = 0;
            foreach (var id in _idByPath.Values)
            {
                snapshot[index++] = FileCacheSnapshotEntry.From(_entries[id]!);
            }

            return snapshot;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public HashSet<string> GetHashesSnapshot()
    {
        _lock.EnterReadLock();
        try
        {
            return new HashSet<string>(_entriesByHash.Keys, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public void PrepareForLoad(int expectedEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedEntries);

        _lock.EnterWriteLock();
        try
        {
            Reset(expectedEntries);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public LoadSession BeginLoad(int expectedEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedEntries);

        _lock.EnterWriteLock();
        try
        {
            Reset(expectedEntries);
            return new LoadSession(this);
        }
        catch
        {
            _lock.ExitWriteLock();
            throw;
        }
    }

    public void Upsert(FileCacheEntity entry)
    {
        _lock.EnterWriteLock();
        try
        {
            var hash = entry.Hash;
            var path = entry.PrefixedFilePath;
            if (_idByPath.TryGetValue(path, out var existingId))
            {
                var existing = _entries[existingId]!;
                if (!string.Equals(existing.Hash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("A file cache path must be removed from its previous hash before replacement.");
                }

                ShareHash(entry, existing.Hash);
                _entries[existingId] = entry;
                _entriesByHash[existing.Hash] = _entriesByHash[existing.Hash].Replace(existing, entry);
                return;
            }

            var id = _freeIds is { Count: > 0 } ? _freeIds.Pop() : _nextId++;
            EnsureEntryCapacity(id + 1);
            _entries[id] = entry;
            _idByPath.Add(path, id);
            AddPenumbraScope(path, id);
            if (_entriesByHash.TryGetValue(hash, out var entries))
            {
                ShareHash(entry, entries[0].Hash);
                _entriesByHash[entry.Hash] = entries.Append(entry);
            }
            else
            {
                _entriesByHash.Add(hash, FileCacheEntries.FromSingle(entry));
            }

            _count++;
            if (path.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase))
            {
                _cacheCount++;
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public bool Remove(string path, out FileCacheEntity? entry, out bool hashRemoved)
    {
        _lock.EnterWriteLock();
        try
        {
            entry = null;
            hashRemoved = false;
            if (!_idByPath.TryGetValue(path, out var id)
                || _entries[id] is not { } found
                || !_entriesByHash.TryGetValue(found.Hash, out var entries))
            {
                return false;
            }

            var index = entries.IndexOf(found);
            if (index < 0)
            {
                return false;
            }

            entry = found;
            var remaining = entries.RemoveAt(index);
            if (remaining.IsEmpty)
            {
                hashRemoved = _entriesByHash.Remove(found.Hash);
            }
            else
            {
                _entriesByHash[found.Hash] = remaining;
            }

            _idByPath.Remove(path);
            RemovePenumbraScope(path, id);
            _entries[id] = null;
            (_freeIds ??= new Stack<int>()).Push(id);
            _count--;
            if (path.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase))
            {
                _cacheCount--;
            }
            return true;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public bool ReplacePath(string oldPath, FileCacheEntity replacement)
    {
        _lock.EnterWriteLock();
        try
        {
            if (!_idByPath.TryGetValue(oldPath, out var id)
                || _entries[id] is not { } existing
                || !string.Equals(existing.Hash, replacement.Hash, StringComparison.OrdinalIgnoreCase)
                || (_idByPath.TryGetValue(replacement.PrefixedFilePath, out var replacementId)
                    && replacementId != id))
            {
                return false;
            }

            ShareHash(replacement, existing.Hash);
            if (oldPath.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase))
            {
                _cacheCount--;
            }
            if (replacement.PrefixedFilePath.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase))
            {
                _cacheCount++;
            }
            _idByPath.Remove(oldPath);
            RemovePenumbraScope(oldPath, id);
            _idByPath.Add(replacement.PrefixedFilePath, id);
            AddPenumbraScope(replacement.PrefixedFilePath, id);
            _entries[id] = replacement;
            _entriesByHash[existing.Hash] = _entriesByHash[existing.Hash].Replace(existing, replacement);
            return true;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void Clear()
        => PrepareForLoad(0);

    public void Dispose()
        => _lock.Dispose();

    private static void ShareHash(FileCacheEntity entry, string canonicalHash)
    {
        if (ReferenceEquals(entry.Hash, canonicalHash))
        {
            return;
        }

        var contentMatchesSource = string.Equals(entry.EffectiveContentHash, entry.Hash, StringComparison.Ordinal);
        entry.Hash = canonicalHash;
        if (contentMatchesSource)
        {
            entry.ContentHash = canonicalHash;
        }
    }

    private void EnsureEntryCapacity(int capacity)
    {
        if (_entries.Length >= capacity)
        {
            return;
        }

        var newCapacity = Math.Max(capacity, _entries.Length == 0 ? 16 : _entries.Length * 2);
        Array.Resize(ref _entries, newCapacity);
    }

    private bool TryAddLoadedEntry(FileCacheEntity entry, Dictionary<string, List<FileCacheEntity>> sharedHashes)
    {
        var path = entry.PrefixedFilePath;
        if (_idByPath.ContainsKey(path))
        {
            return false;
        }

        var id = _nextId++;
        EnsureEntryCapacity(id + 1);
        _entries[id] = entry;
        _idByPath.Add(path, id);
        AddPenumbraScope(path, id);

        if (_entriesByHash.TryGetValue(entry.Hash, out var entries))
        {
            var first = entries[0];
            ShareHash(entry, first.Hash);
            if (!sharedHashes.TryGetValue(first.Hash, out var shared))
                sharedHashes.Add(first.Hash, [first, entry]);
            else
                shared.Add(entry);
        }
        else
        {
            _entriesByHash.Add(entry.Hash, FileCacheEntries.FromSingle(entry));
        }

        _count++;
        if (path.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase))
        {
            _cacheCount++;
        }
        return true;
    }

    private void Reset(int expectedEntries)
    {
        _entriesByHash = new Dictionary<string, FileCacheEntries>(expectedEntries, StringComparer.Ordinal);
        _idsByPenumbraScope = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        _idByPath = new Dictionary<string, int>(expectedEntries, StringComparer.OrdinalIgnoreCase);
        _entries = expectedEntries == 0 ? [] : new FileCacheEntity[expectedEntries];
        _freeIds = null;
        _count = 0;
        _cacheCount = 0;
        _nextId = 0;
    }

    private void AddPenumbraScope(string path, int id)
    {
        if (!FileCacheKey.TryGetPenumbraScope(path, out var scope))
        {
            return;
        }

        if (_idsByPenumbraScope.TryGetValue(scope, out var ids))
        {
            ids.Add(id);
        }
        else
        {
            _idsByPenumbraScope.Add(scope, [id]);
        }
    }

    private void RemovePenumbraScope(string path, int id)
    {
        if (!FileCacheKey.TryGetPenumbraScope(path, out var scope)
            || !_idsByPenumbraScope.TryGetValue(scope, out var ids))
        {
            return;
        }

        if (!ids.Remove(id))
        {
            return;
        }

        if (ids.Count == 0)
        {
            _idsByPenumbraScope.Remove(scope);
        }
    }
}
