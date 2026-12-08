using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LightlessSync.FileCache;

/// <summary> Captures one physical file for size accounting and eviction. </summary>
internal readonly record struct CacheInventoryCandidate(string FullPath, long Size, DateTime LastAccessTimeUtc);

/// <summary> Owns allocated sizes and logical use history for the current cache root. </summary>
internal sealed class CacheInventory
{
    /// <summary> Stores exact use ticks and whether a recorded use needs persistence. </summary>
    private readonly record struct UseState(ulong Value)
    {
        // DateTime ticks fit in 62 bits, the remaining bits track recorded and pending use.
        private const ulong RecordedMask = 1UL << 63;
        private const ulong PendingMask = 1UL << 62;
        private const ulong TicksMask = PendingMask - 1;

        internal UseState(long ticks) : this((ulong)ticks) { }
        internal long Ticks => (long)(Value & TicksMask);
        internal bool Recorded => (Value & RecordedMask) != 0;
        internal bool Pending => (Value & PendingMask) != 0;

        internal UseState Record(long ticks)
            => new((ulong)Math.Max(Ticks, ticks) | RecordedMask | PendingMask);

        internal UseState Observe(long ticks)
            => new((ulong)Math.Max(Ticks, ticks) | (Value & ~TicksMask)
                | (Recorded && ticks > Ticks ? PendingMask : 0));

        internal UseState Restore(long ticks)
            => ticks >= Ticks
                ? new((ulong)ticks | RecordedMask)
                : new(Value | RecordedMask | (Recorded ? 0 : PendingMask));

        internal UseState Acknowledge(long ticks)
            => ticks >= Ticks ? new(Value & ~PendingMask) : this;
    }

    private record struct Entry(long Size, UseState Use, long Lifetime, long SizeVersion)
    {
        internal readonly bool IsKnown => Size >= 0 || Use.Recorded;
    }
    private readonly record struct AuditHistory(UseState Use, long Lifetime);
    internal readonly record struct State(string Root, long Size, long BytesChanged, bool Initialized,
        bool Dirty, DateTime LastAuditUtc, bool HasFullAudit, bool UsageRestored);
    internal readonly record struct Audit(string Root, long Revision, long DirtyRevision);
    internal readonly record struct Observation(long Epoch, long AuditVersion, long Lifetime, long SizeVersion);
    internal readonly record struct Restore(string Root, long Epoch, long Lifetime, long AuditVersion, long RewriteVersion, bool Ready);
    internal readonly record struct Use(string Path, long Ticks, long Lifetime);
    internal sealed record UsageBatch(string Root, long Epoch, long Version, long RewriteVersion, bool Full, Use[] Uses);

    private readonly Lock _sync = new();
    private readonly Dictionary<string, Entry> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Entry>.AlternateLookup<ReadOnlySpan<char>> _historyFiles;
    private string _root = string.Empty;
    private long _epoch;
    private long _lifetime;
    private long _revision;
    private long _dirtyRevision;
    private long _auditVersion;
    private long _size;
    private long _bytesChanged;
    private bool _initialized;
    private bool _dirty = true;
    private bool _hasFullAudit;
    private DateTime _lastAuditUtc;
    private bool _restored;
    private bool _usageDirty;
    private bool _rewrite = true;
    private long _usageVersion;
    private long _rewriteVersion;

    internal CacheInventory()
    {
        _historyFiles = _files.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    internal State Snapshot
    {
        get
        {
            lock (_sync)
                return new(_root, _size, _bytesChanged, _initialized, _dirty, _lastAuditUtc, _hasFullAudit, _restored);
        }
    }

    /// <summary> Identifies the root under which a caller validates a physical path. </summary>
    internal long RootEpoch
    {
        get
        {
            lock (_sync)
                return _epoch;
        }
    }

    internal void SetRoot(string root)
    {
        lock (_sync)
        {
            if (string.Equals(root, _root, StringComparison.OrdinalIgnoreCase)) return;
            root = string.IsNullOrWhiteSpace(root) ? string.Empty : Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (string.Equals(root, _root, StringComparison.OrdinalIgnoreCase)) return;
            _root = root;
            ++_epoch;
            ++_revision;
            ++_dirtyRevision;
            ++_auditVersion;
            _files.Clear();
            _size = _bytesChanged = 0;
            _initialized = _hasFullAudit = _restored = _usageDirty = false;
            _dirty = _rewrite = true;
        }
    }

    internal void ResetAudit()
    {
        lock (_sync)
            ResetAuditCore(false);
    }

    /// <summary> Records an absent root as empty without completing its required physical audit. </summary>
    internal void MarkRootUnavailable(long rootEpoch)
    {
        lock (_sync)
        {
            if (rootEpoch == _epoch)
                ResetAuditCore(true);
        }
    }

    private void ResetAuditCore(bool initialized)
    {
        ++_revision;
        ++_dirtyRevision;
        ++_auditVersion;
        _initialized = initialized;
        _hasFullAudit = false;
        _dirty = true;
        _size = _bytesChanged = 0;
        foreach ((string path, Entry entry) in _files)
            _files[path] = entry with { Size = -1 };
    }

    internal void MarkDirty()
    {
        lock (_sync)
        {
            _dirty = true;
            ++_dirtyRevision;
        }
    }

    /// <summary> Begins measuring a validated cache path, reserving an unknown size when necessary. </summary>
    internal Observation? BeginObservation(string path, long rootEpoch)
    {
        lock (_sync)
        {
            if (rootEpoch != _epoch) return null;
            if (!_files.TryGetValue(path, out Entry entry))
            {
                entry = new(-1, new UseState(0L), ++_lifetime, ++_revision);
                _files.Add(path, entry);
            }
            return new(_epoch, _auditVersion, entry.Lifetime, entry.SizeVersion);
        }
    }

    /// <summary> Publishes measured metadata only if the root, audit and physical entry are still current. </summary>
    internal bool TryRegister(Observation observation, CacheInventoryCandidate candidate)
    {
        lock (_sync)
        {
            if (observation.Epoch != _epoch || observation.AuditVersion != _auditVersion
                || !_files.TryGetValue(candidate.FullPath, out Entry entry)
                || observation.Lifetime != entry.Lifetime || observation.SizeVersion != entry.SizeVersion)
                return false;
            if (entry.Use.Recorded && candidate.LastAccessTimeUtc.Ticks > entry.Use.Ticks)
            {
                _usageDirty = true;
                ++_usageVersion;
            }
            _size -= Math.Max(0, entry.Size);
            _bytesChanged += Math.Abs(candidate.Size - Math.Max(0, entry.Size));
            _files[candidate.FullPath] = entry with
            {
                Size = candidate.Size,
                Use = entry.Use.Observe(candidate.LastAccessTimeUtc.Ticks),
                SizeVersion = ++_revision,
            };
            _size += candidate.Size;
            _initialized = true;
            return true;
        }
    }

    /// <summary> Removes a failed reservation without discarding a concurrent use or registration. </summary>
    internal void AbandonObservation(string path, Observation observation)
    {
        lock (_sync)
        {
            if (observation.Epoch != _epoch || observation.AuditVersion != _auditVersion
                || !_files.TryGetValue(path, out Entry entry) || entry.IsKnown
                || observation.Lifetime != entry.Lifetime || observation.SizeVersion != entry.SizeVersion)
                return;
            _files.Remove(path);
            ++_revision;
        }
    }

    internal bool ChangeSize(string path, long size)
    {
        lock (_sync)
        {
            ++_revision;
            if (!_files.TryGetValue(path, out Entry entry))
            {
                _dirty = true;
                ++_dirtyRevision;
                return false;
            }
            _size += size - Math.Max(0, entry.Size);
            _bytesChanged += Math.Abs(size - Math.Max(0, entry.Size));
            _files[path] = entry with { Size = size, SizeVersion = _revision };
            return true;
        }
    }

    internal void RecordUse(string path, DateTime usedAtUtc)
    {
        lock (_sync)
        {
            ref Entry entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_files, path, out bool exists);
            if (!exists)
            {
                ++_revision;
                entry = new(-1, new UseState(usedAtUtc.Ticks), ++_lifetime, _revision);
                _dirty = true;
            }
            UpdateUse(ref entry, usedAtUtc.Ticks);
        }
    }

    internal bool TryRecordKnownUse(string path, DateTime usedAtUtc)
    {
        lock (_sync)
            return TryRecordKnownUseLocked(path, usedAtUtc.Ticks);
    }

    internal string? RecordKnownUses(ref HashSet<string>.Enumerator paths)
    {
        lock (_sync)
        {
            while (paths.MoveNext())
            {
                string path = paths.Current;
                if (!string.IsNullOrWhiteSpace(path) && !TryRecordKnownUseLocked(path, DateTime.UtcNow.Ticks))
                    return path;
            }
        }
        return null;
    }

    private bool TryRecordKnownUseLocked(string path, long ticks)
    {
        ref Entry entry = ref CollectionsMarshal.GetValueRefOrNullRef(_files, path);
        if (Unsafe.IsNullRef(ref entry) || !entry.IsKnown) return false;
        UpdateUse(ref entry, ticks);
        return true;
    }

    private void UpdateUse(ref Entry entry, long ticks)
    {
        if (entry.Use.Recorded && ticks <= entry.Use.Ticks) return;
        entry.Use = entry.Use.Record(ticks);
        _usageDirty = true;
        ++_usageVersion;
    }

    internal void Remove(string path)
    {
        lock (_sync)
        {
            ++_revision;
            if (!_files.Remove(path, out Entry entry)) return;
            _size -= Math.Max(0, entry.Size);
            _bytesChanged += Math.Max(0, entry.Size);
            if (entry.Use.Recorded) RequireRewrite();
        }
    }

    internal bool TryGet(string path, out CacheInventoryCandidate candidate)
    {
        lock (_sync)
        {
            if (_files.TryGetValue(path, out Entry entry))
            {
                candidate = new(path, entry.Size, new DateTime(entry.Use.Ticks, DateTimeKind.Utc));
                return true;
            }
            candidate = default;
            return false;
        }
    }

    internal Audit BeginAudit()
    {
        lock (_sync)
            return new(_root, _revision, _dirtyRevision);
    }

    /// <summary> Publishes measured sizes if no structural mutation occurred, retaining newer logical uses. </summary>
    internal bool CompleteAudit(Audit audit, List<CacheInventoryCandidate> files)
    {
        lock (_sync)
        {
            if (audit.Revision != _revision || !string.Equals(audit.Root, _root, StringComparison.OrdinalIgnoreCase))
            {
                _dirty = true;
                return false;
            }
            bool hasEntries = _files.Count != 0;
            AuditHistory[] history = hasEntries ? new AuditHistory[files.Count] : [];
            if (hasEntries)
            {
                int previousUses = 0;
                foreach (Entry entry in _files.Values) if (entry.Use.Recorded) ++previousUses;
                int retainedUses = 0;
                for (int i = 0; i < files.Count; ++i)
                {
                    CacheInventoryCandidate candidate = files[i];
                    if (_files.TryGetValue(candidate.FullPath, out Entry entry))
                    {
                        if (entry.Use.Recorded && candidate.LastAccessTimeUtc.Ticks > entry.Use.Ticks)
                        {
                            _usageDirty = true;
                            ++_usageVersion;
                        }
                        candidate = candidate with { LastAccessTimeUtc = new(Math.Max(entry.Use.Ticks, candidate.LastAccessTimeUtc.Ticks), DateTimeKind.Utc) };
                        history[i] = new(entry.Use.Observe(candidate.LastAccessTimeUtc.Ticks), entry.Lifetime);
                        if (entry.Use.Recorded) ++retainedUses;
                    }
                    else history[i] = new(new UseState(candidate.LastAccessTimeUtc.Ticks), ++_lifetime);
                    files[i] = candidate;
                }
                if (retainedUses != previousUses) RequireRewrite();
            }
            _files.Clear();
            _size = 0;
            for (int i = 0; i < files.Count; ++i)
            {
                CacheInventoryCandidate candidate = files[i];
                _files.Add(candidate.FullPath, new(candidate.Size, hasEntries ? history[i].Use : new UseState(candidate.LastAccessTimeUtc.Ticks),
                    hasEntries ? history[i].Lifetime : ++_lifetime, _revision));
                _size += candidate.Size;
            }
            _bytesChanged = 0;
            _initialized = _hasFullAudit = true;
            _dirty = _dirtyRevision != audit.DirtyRevision;
            _lastAuditUtc = DateTime.UtcNow;
            ++_auditVersion;
            return true;
        }
    }

    internal List<CacheInventoryCandidate> GetEvictionCandidates()
    {
        lock (_sync)
        {
            List<CacheInventoryCandidate> result = new(_files.Count);
            foreach ((string path, Entry entry) in _files)
                if (entry.Size >= 0) result.Add(new(path, entry.Size, new(entry.Use.Ticks, DateTimeKind.Utc)));
            return result;
        }
    }

    internal Restore BeginRestore()
    {
        lock (_sync)
            return new(_root, _epoch, _lifetime, _auditVersion, _rewriteVersion, _hasFullAudit && !_restored);
    }

    /// <summary> Merges history into an existing validated entry and returns false for an obsolete record. </summary>
    internal bool RestoreUse(ReadOnlySpan<char> path, long ticks, in Restore restore)
    {
        lock (_sync)
        {
            ref Entry entry = ref CollectionsMarshal.GetValueRefOrNullRef(_historyFiles, path);
            if (_epoch != restore.Epoch || Unsafe.IsNullRef(ref entry)
                || !entry.IsKnown || entry.Lifetime > restore.Lifetime) return false;
            entry.Use = entry.Use.Restore(ticks);
            if (entry.Use.Pending)
            {
                _usageDirty = true;
                ++_usageVersion;
            }
            return true;
        }
    }

    /// <summary> Reuses validated history only if no newer audit or rewrite request superseded the restore. </summary>
    internal void CompleteRestore(Restore restore, bool rewrite)
    {
        lock (_sync)
        {
            if (!restore.Ready || _epoch != restore.Epoch || _auditVersion != restore.AuditVersion || !_hasFullAudit) return;
            _restored = true;
            if (rewrite) RequireRewrite();
            else if (_rewriteVersion == restore.RewriteVersion) _rewrite = false;
        }
    }

    /// <summary> Whether new uses or a snapshot rewrite need a checkpoint. </summary>
    internal bool HasUsageChanges
    {
        get
        {
            lock (_sync)
                return _usageDirty || _rewrite;
        }
    }

    internal UsageBatch? CaptureUsage()
    {
        lock (_sync)
            return _restored && _hasFullAudit ? CaptureUsageCore(_rewrite) : null;
    }

    internal UsageBatch? CaptureShutdownUsage()
    {
        lock (_sync)
            return CaptureUsageCore(_rewrite && _restored && _hasFullAudit);
    }

    /// <summary> Captures all known history when the destination no longer contains its saved records. </summary>
    internal UsageBatch? CaptureUsageSnapshot()
    {
        lock (_sync)
            return CaptureUsageCore(true);
    }

    private UsageBatch? CaptureUsageCore(bool full)
    {
        if ((!_usageDirty && !full) || _root.Length == 0) return null;
        int count = 0;
        foreach (Entry entry in _files.Values)
            if (entry.Use.Recorded && (full || entry.Use.Pending)) ++count;
        if (count == 0 && !_usageDirty) return null;
        Use[] uses = new Use[count];
        int i = 0;
        foreach ((string path, Entry entry) in _files)
            if (entry.Use.Recorded && (full || entry.Use.Pending)) uses[i++] = new(path, entry.Use.Ticks, entry.Lifetime);
        return new(_root, _epoch, _usageVersion, _rewriteVersion, full, uses);
    }

    /// <summary> Acknowledges persisted uses without clearing later updates or acknowledging a replacement entry. </summary>
    internal void Acknowledge(UsageBatch batch)
    {
        lock (_sync)
        {
            if (_epoch != batch.Epoch) return;
            foreach (Use use in batch.Uses)
                if (_files.TryGetValue(use.Path, out Entry entry) && entry.Lifetime == use.Lifetime)
                    _files[use.Path] = entry with { Use = entry.Use.Acknowledge(use.Ticks) };
            if (batch.Full && batch.RewriteVersion == _rewriteVersion) _rewrite = false;
            if (batch.Version == _usageVersion) _usageDirty = false;
        }
    }

    internal void InvalidateUsage()
    {
        lock (_sync)
            RequireRewrite();
    }

    private void RequireRewrite()
    {
        _rewrite = _usageDirty = true;
        ++_rewriteVersion;
        ++_usageVersion;
    }
}
