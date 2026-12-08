using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.Utils;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>Mod file mappings and a cache lease for the files on disk.</summary>
internal sealed class PenumbraModState(
    IReadOnlyDictionary<string, string> paths,
    CacheLeaseRegistry.CacheLease? cacheLease = null) : IDisposable
{
    public static PenumbraModState Empty { get; } = new(ImmutableDictionary<string, string>.Empty);

    private CacheLeaseRegistry.CacheLease? _cacheLease = cacheLease;
    private Lazy<Task<long>>? _fileSize;
    private int _disposed;

    public IReadOnlyDictionary<string, string> Paths { get; } = paths switch
    {
        ImmutableDictionary<string, string> immutable => immutable.WithComparers(StringComparer.Ordinal),
        { Count: 0 } => ImmutableDictionary<string, string>.Empty,
        _ => new Dictionary<string, string>(paths, StringComparer.Ordinal).AsReadOnly(),
    };

    public ImmutableDictionary<string, string?> ModelHashes { get; init; } =
        ImmutableDictionary<string, string?>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    public ValueTask<long> GetFileBytesAsync()
    {
        if (Paths.Count == 0 || Volatile.Read(ref _disposed) != 0)
            return ValueTask.FromResult(-1L);

        var fileSize = Volatile.Read(ref _fileSize) ?? LazyInitializer.EnsureInitialized(ref _fileSize,
            () => new Lazy<Task<long>>(() => Task.Run(MeasureFileBytes)));
        return new ValueTask<long>(fileSize.Value);
    }

    public bool Matches(IReadOnlyDictionary<string, string> paths, ImmutableDictionary<string, string?>? modelHashes)
        => MappingsMatch(Paths, paths, StringComparer.Ordinal)
            && (modelHashes is null || MappingsMatch(ModelHashes, modelHashes, StringComparer.OrdinalIgnoreCase));

    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        Interlocked.Exchange(ref _cacheLease, null)?.Dispose();
    }

    private static bool MappingsMatch<T>(IReadOnlyDictionary<string, T> current,
        IReadOnlyDictionary<string, T> desired, IEqualityComparer<T> comparer)
    {
        if (ReferenceEquals(current, desired))
            return true;
        if (current.Count != desired.Count)
            return false;

        foreach (var (key, value) in desired)
        {
            if (!current.TryGetValue(key, out var existing) || !comparer.Equals(existing, value))
                return false;
        }

        return true;
    }

    private long MeasureFileBytes()
    {
        long total = -1;
        var seen = new HashSet<string>(CachePathUtils.LocalPathComparer);
        foreach (var path in Paths.Values)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return -1;
            if (!Path.IsPathFullyQualified(path) || !seen.Add(path))
                continue;

            try
            {
                var file = new FileInfo(path);
                if (file.Exists)
                    total = Math.Max(0, total) + file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // An unavailable file has no size to report.
            }
        }

        return Volatile.Read(ref _disposed) == 0 ? total : -1;
    }
}

/// <summary>Recorded state of the Penumbra collection used by one pair handler.</summary>
internal sealed record PairPenumbraSessionSnapshot(
    PenumbraTemporaryCollectionHandle Handle,
    PairTarget? Assignment,
    PenumbraModState ModState,
    string Manipulation,
    Guid? CleanupId)
{
    public static PairPenumbraSessionSnapshot Empty(PenumbraTemporaryCollectionHandle handle)
        => new(handle, null, PenumbraModState.Empty, string.Empty, null);

    public Guid CollectionId => Handle.CollectionId;

    public IReadOnlyDictionary<string, string> ModPaths => ModState.Paths;

    public bool IsQuiesced => CleanupId is not null;

    public ImmutableArray<PenumbraModState> RetainedSources { get; init; } = [];

    public void DisposeSources(PairPenumbraSessionSnapshot? retainedBy = null)
    {
        if (retainedBy?.OwnsSource(ModState) != true)
            ModState.Dispose();
        DisposeRetainedSources(retainedBy);
    }

    public void DisposeRetainedSources(PairPenumbraSessionSnapshot? retainedBy = null)
    {
        foreach (PenumbraModState source in RetainedSources)
        {
            if (!ReferenceEquals(ModState, source) && retainedBy?.OwnsSource(source) != true)
                source.Dispose();
        }
    }

    private bool OwnsSource(PenumbraModState source)
        => ReferenceEquals(ModState, source) || RetainedSources.Contains(source);

    public bool Matches(IReadOnlyDictionary<string, string> paths, string manipulation,
        ImmutableDictionary<string, string?>? modelHashes = null)
        => string.Equals(Manipulation, manipulation, StringComparison.Ordinal) && ModState.Matches(paths, modelHashes);

    public bool IsAssignedTo(PairTarget target)
    {
        return Assignment is { } assigned &&
               assigned.Lease == target.Lease &&
               assigned.ObjectIndex == target.ObjectIndex;
    }
}

/// <summary>Stores and updates the Penumbra collection used by one pair handler.</summary>
internal sealed class PairPenumbraSession : IDisposable
{
    private readonly Lock _gate = new();
    private PairPenumbraSessionSnapshot? _current;
    private bool _disposed;

    public PairPenumbraSessionSnapshot? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public bool TryAdoptJanitorOwnedCollection(PenumbraTemporaryCollectionHandle handle)
    {
        var adopted = false;
        var admitted = handle.TryRun(() =>
        {
            lock (_gate)
            {
                if (_disposed || _current is not null)
                {
                    return;
                }

                _current = PairPenumbraSessionSnapshot.Empty(handle);
                adopted = true;
            }
        });
        return admitted && adopted;
    }

    public bool TryActivateRuntimeSession(PenumbraRuntimeSession runtimeSession, out Guid? invalidatedCollection)
    {
        Guid? invalidated = null;
        var activated = false;
        var admitted = runtimeSession.TryRun(() =>
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                activated = true;
                if (_current is not { } existing)
                {
                    return;
                }

                if (existing.Handle.BelongsTo(runtimeSession))
                {
                    return;
                }

                invalidated = ReleaseCollection(existing);
            }
        });
        invalidatedCollection = invalidated;
        return admitted && activated;
    }

    public bool TryAcknowledgeState(PairPenumbraSessionSnapshot expectedCollection,
        IReadOnlyDictionary<string, string> paths, string manipulation,
        PairTarget? assignment = null)
        => TryAcknowledgeState(expectedCollection, new PenumbraModState(paths), manipulation, assignment);

    /// <summary>Takes ownership of the modState on success.</summary>
    public bool TryAcknowledgeState(PairPenumbraSessionSnapshot expectedCollection,
        PenumbraModState modState, string manipulation, PairTarget? assignment = null)
    {
        return TryUpdate(expectedCollection,
            current => current with
            {
                Assignment = assignment ?? current.Assignment,
                ModState = modState,
                Manipulation = manipulation,
                CleanupId = null,
                RetainedSources = ReferenceEquals(current.ModState, modState)
                    ? current.RetainedSources
                    : RetainCurrentSource(current)
            });
    }

    public bool TryConfirmAssignment(PairPenumbraSessionSnapshot expectedCollection, PairTarget target)
    {
        return TryUpdate(expectedCollection, current => current with { Assignment = target, CleanupId = null });
    }

    public PairPenumbraSessionSnapshot? CommitQuiesced(PairPenumbraSessionSnapshot expected, Guid cleanupId)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected))
            {
                return null;
            }

            _current = expected with
            {
                ModState = PenumbraModState.Empty,
                Manipulation = string.Empty,
                CleanupId = cleanupId,
                RetainedSources = RetainCurrentSource(expected)
            };
            return _current;
        }
    }

    public bool TryCompleteQuiescence(PairPenumbraSessionSnapshot expected, Guid cleanupId)
        => expected.CleanupId == cleanupId && TryReleaseRetainedSources(expected);

    public bool TryCompleteApplyRedraw(PairPenumbraSessionSnapshot expected, PairTarget target)
        => !expected.IsQuiesced && expected.IsAssignedTo(target) && TryReleaseRetainedSources(expected);

    private bool TryReleaseRetainedSources(PairPenumbraSessionSnapshot expected)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected))
                return false;

            if (!expected.RetainedSources.IsEmpty)
            {
                _current = expected with { RetainedSources = [] };
                expected.DisposeRetainedSources();
            }
            return true;
        }
    }

    private static ImmutableArray<PenumbraModState> RetainCurrentSource(PairPenumbraSessionSnapshot snapshot)
        => ReferenceEquals(snapshot.ModState, PenumbraModState.Empty) ||
           snapshot.RetainedSources.Contains(snapshot.ModState)
            ? snapshot.RetainedSources
            : snapshot.RetainedSources.Add(snapshot.ModState);

    /// <summary> Claims detached state for collection deletion. </summary>
    public PairPenumbraSessionSnapshot? CommitDetachedForRelease(PairPenumbraSessionSnapshot expected, Guid cleanupId)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected))
            {
                return null;
            }

            return _current = expected with { CleanupId = cleanupId };
        }
    }

    public Guid? CommitReleased(PairPenumbraSessionSnapshot expected, Guid cleanupId)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected) || expected.CleanupId != cleanupId)
            {
                return null;
            }

            return ReleaseCollection(expected);
        }
    }

    public Guid? InvalidateRuntimeSession(PenumbraRuntimeSession runtimeSession)
    {
        lock (_gate)
        {
            if (_current is not { } current || !current.Handle.BelongsTo(runtimeSession))
            {
                return null;
            }

            return ReleaseCollection(current);
        }
    }

    public Guid? InvalidateCollection(PenumbraTemporaryCollectionHandle handle)
    {
        lock (_gate)
        {
            if (_current is not { } current || !ReferenceEquals(current.Handle, handle))
            {
                return null;
            }

            return ReleaseCollection(current);
        }
    }

    /// <summary>
    /// Transfers the remaining collection and its mod state to the caller for cleanup.
    /// Later calls return null.
    /// </summary>
    public PairPenumbraSessionSnapshot? CloseAndTakeCollectionForCleanup()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            var collection = _current;
            _current = null;
            return collection;
        }
    }

    public void Dispose()
    {
        CloseAndTakeCollectionForCleanup()?.DisposeSources();
    }

    private Guid ReleaseCollection(PairPenumbraSessionSnapshot current)
    {
        _current = null;
        current.DisposeSources();
        return current.CollectionId;
    }

    private bool TryUpdate(PairPenumbraSessionSnapshot expected,
        Func<PairPenumbraSessionSnapshot, PairPenumbraSessionSnapshot> update)
    {
        var updated = false;
        var admitted = expected.Handle.TryRun(() =>
        {
            lock (_gate)
            {
                if (_current is not { } current || !ReferenceEquals(current.Handle, expected.Handle))
                    return;

                _current = update(current);
                updated = true;
            }
        });
        return admitted && updated;
    }
}
