using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>Mod file mappings and a cache lease for the files on disk.</summary>
internal sealed class PenumbraModState(
    ImmutableDictionary<string, string> paths,
    CacheLeaseRegistry.CacheLease? cacheLease = null) : IDisposable
{
    public static PenumbraModState Empty { get; } = new(
        ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal));

    private CacheLeaseRegistry.CacheLease? _cacheLease = cacheLease;

    public ImmutableDictionary<string, string> Paths { get; } = paths;

    public ImmutableDictionary<string, string?> ModelHashes { get; init; } =
        ImmutableDictionary<string, string?>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    public void Dispose() => Interlocked.Exchange(ref _cacheLease, null)?.Dispose();
}

/// <summary>Recorded state of the Penumbra collection used by one pair handler.</summary>
internal sealed record PairPenumbraSessionSnapshot(
    PenumbraTemporaryCollectionHandle Handle,
    PairTarget? Assignment,
    PenumbraModState ModState,
    string Manipulation,
    long DiagnosticBytes,
    Guid? CleanupId)
{
    public static PairPenumbraSessionSnapshot Empty(PenumbraTemporaryCollectionHandle handle)
        => new(handle, null, PenumbraModState.Empty, string.Empty, -1, null);

    public Guid CollectionId => Handle.CollectionId;

    public ImmutableDictionary<string, string> ModPaths => ModState.Paths;

    public bool IsQuiesced => CleanupId is not null;

    public ImmutableArray<PenumbraModState> RetainedSources { get; init; } = [];

    public void DisposeSources(PairPenumbraSessionSnapshot? retainedBy = null)
    {
        if (retainedBy is null || !retainedBy.OwnsSource(ModState))
        {
            ModState.Dispose();
        }
        foreach (PenumbraModState source in RetainedSources)
        {
            if (retainedBy is null || !retainedBy.OwnsSource(source))
            {
                source.Dispose();
            }
        }
    }

    private bool OwnsSource(PenumbraModState source)
        => ReferenceEquals(ModState, source) || RetainedSources.Contains(source);

    public bool Matches(IReadOnlyDictionary<string, string> paths, string manipulation)
    {
        return string.Equals(Manipulation, manipulation, StringComparison.Ordinal) &&
               ModPaths.Count == paths.Count &&
               paths.All(entry =>
                   ModPaths.TryGetValue(entry.Key, out var value) &&
                   string.Equals(value, entry.Value, StringComparison.Ordinal));
    }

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

                _current = null;
                existing.DisposeSources();
                invalidated = existing.CollectionId;
            }
        });
        invalidatedCollection = invalidated;
        return admitted && activated;
    }

    public bool TryAcknowledgeState(PairPenumbraSessionSnapshot expectedCollection,
        IReadOnlyDictionary<string, string> paths, string manipulation, long diagnosticBytes,
        PairTarget? assignment = null)
    {
        return TryAcknowledgeState(expectedCollection, paths.ToImmutableDictionary(StringComparer.Ordinal), manipulation,
            diagnosticBytes, assignment);
    }

    public bool TryAcknowledgeState(PairPenumbraSessionSnapshot expectedCollection,
        ImmutableDictionary<string, string> paths, string manipulation, long diagnosticBytes,
        PairTarget? assignment = null)
        => TryAcknowledgeState(expectedCollection, new PenumbraModState(paths), manipulation, diagnosticBytes, assignment);

    /// <summary>Takes ownership of the modState on success.</summary>
    public bool TryAcknowledgeState(PairPenumbraSessionSnapshot expectedCollection,
        PenumbraModState modState, string manipulation, long diagnosticBytes, PairTarget? assignment = null)
    {
        return TryUpdate(expectedCollection,
            current => current with
            {
                Assignment = assignment ?? current.Assignment,
                ModState = modState,
                Manipulation = manipulation,
                DiagnosticBytes = diagnosticBytes,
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
                DiagnosticBytes = -1,
                CleanupId = cleanupId,
                RetainedSources = RetainCurrentSource(expected)
            };
            return _current;
        }
    }

    public bool TryCompleteQuiescence(PairPenumbraSessionSnapshot expected, Guid cleanupId)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected) || expected.CleanupId != cleanupId)
            {
                return false;
            }

            ReleaseRetainedSources(expected);
            return true;
        }
    }

    public bool TryCompleteApplyRedraw(PairPenumbraSessionSnapshot expected, PairTarget target)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected) || expected.IsQuiesced || !expected.IsAssignedTo(target))
            {
                return false;
            }

            ReleaseRetainedSources(expected);
            return true;
        }
    }

    private void ReleaseRetainedSources(PairPenumbraSessionSnapshot expected)
    {
        if (expected.RetainedSources.IsEmpty)
        {
            return;
        }

        _current = expected with { RetainedSources = [] };
        expected.DisposeSources(_current);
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

            _current = null;
            expected.DisposeSources();
            return expected.CollectionId;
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

            _current = null;
            current.DisposeSources();
            return current.CollectionId;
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

            _current = null;
            current.DisposeSources();
            return current.CollectionId;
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
                current.DisposeSources(_current);
                updated = true;
            }
        });
        return admitted && updated;
    }
}
