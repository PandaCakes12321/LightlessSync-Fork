using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Integrations;

internal sealed class LocalCaptureUnavailableException(string message) : InvalidOperationException(message);

internal interface ILocalMessageSubscriptionSink
{
    void Subscribe<TMessage>(Action<TMessage> handler) where TMessage : MessageBase;
}

internal readonly record struct PendingLocalCapture(DateTimeOffset DueAt, ObjectKindSet RetryKinds)
{
    public bool IsRetry => !RetryKinds.IsEmpty;

    public bool BlocksFullCapture(CharacterFieldIntegration source, ObjectKindSet requestedKinds)
        => !IsRetry || source.IsRequiredForFullCapture && RetryKinds.Overlaps(requestedKinds);
}

/// <summary>
/// A capture slot owned by an integration. Incoming events write to the pending buffer.
/// The capture actor consumes the active buffer. So, changes arriving during capture
/// are not lost, just placed on the pending buffer.
/// </summary>
internal abstract class LocalCaptureSlot(int debounceMilliseconds)
{
    protected static readonly ObjectKindSet AllTracked = ObjectKindSet.From(PairTrackedObjectKinds.All);

    private Action<LocalCaptureSlot>? _notifyPending;
    private PendingLocalCapture _pending;
    private bool _activeCoveredByFull;
    private bool _active;

    private int DebounceMilliseconds { get; } = debounceMilliseconds;

    internal bool HasPending => PendingCapture.HasValue;

    internal PendingLocalCapture? PendingCapture
    {
        get
        {
            lock (Gate)
            {
                return HasPendingUnderLock ? _pending : null;
            }
        }
    }

    internal bool IsActive
    {
        get
        {
            lock (Gate)
            {
                return _active;
            }
        }
    }

    protected Lock Gate { get; } = new();

    protected bool HasPendingUnderLock { get; private set; }

    protected ObjectKindSet RetryKinds { get; private set; }

    internal void Attach(Action<LocalCaptureSlot> notifyPending)
    {
        lock (Gate)
        {
            _notifyPending = notifyPending;
        }
    }

    internal bool TryBegin(DateTimeOffset now, bool ignoreDebounce = false)
    {
        lock (Gate)
        {
            if (_active || !HasPendingUnderLock || (!ignoreDebounce && _pending.DueAt > now))
            {
                return false;
            }

            MovePendingToActiveUnderLock();
            HasPendingUnderLock = false;
            _active = true;
            _activeCoveredByFull = false;
            return true;
        }
    }

    internal ValueTask<LocalCaptureResult> CaptureActiveAsync(LocalCaptureContext context,
        CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            if (!_active)
            {
                throw new InvalidOperationException("The capture slot has no active buffer.");
            }
        }

        return CaptureActiveCoreAsync(context, cancellationToken);
    }

    internal void RetryActive(ObjectKindSet? kinds = null)
    {
        lock (Gate)
        {
            if (_active)
            {
                RetryKinds = RetryKinds.Union(kinds ?? AllTracked);
            }
        }
    }

    internal void MarkActiveCoveredByFull()
    {
        lock (Gate)
        {
            if (_active)
            {
                _activeCoveredByFull = true;
            }
        }
    }

    internal void CompleteActive(DateTimeOffset now, bool forceRetry = false)
    {
        lock (Gate)
        {
            if (!_active)
            {
                return;
            }

            if (forceRetry)
                RetryKinds = AllTracked;
            if (!RetryKinds.IsEmpty)
            {
                RequeueActiveUnderLock(now.AddMilliseconds(DebounceMilliseconds));
            }

            FinishActiveUnderLock();
        }
    }

    internal void CompleteBaseline(DateTimeOffset now, bool succeeded)
    {
        lock (Gate)
        {
            if (!_active)
            {
                return;
            }

            if (!succeeded || !_activeCoveredByFull)
            {
                RequeueActiveUnderLock(succeeded ? null : now.AddMilliseconds(DebounceMilliseconds));
            }

            FinishActiveUnderLock();
        }
    }

    private void RequeueActiveUnderLock(DateTimeOffset? retryAt)
    {
        MergeActiveIntoPendingUnderLock();
        var dueAt = retryAt is { } retry && retry > _pending.DueAt ? retry : _pending.DueAt;
        _pending = new PendingLocalCapture(dueAt, HasPendingUnderLock ? _pending.RetryKinds : RetryKinds);
        HasPendingUnderLock = true;
    }

    private void FinishActiveUnderLock()
    {
        ClearActiveUnderLock();
        _active = false;
        _activeCoveredByFull = false;
        RetryKinds = default;
    }

    protected void MarkPendingUnderLock(DateTimeOffset now)
    {
        HasPendingUnderLock = true;
        _pending = new PendingLocalCapture(now.AddMilliseconds(DebounceMilliseconds), default);
    }

    protected void NotifyPending()
    {
        _notifyPending?.Invoke(this);
    }

    protected abstract void MovePendingToActiveUnderLock();

    protected abstract void MergeActiveIntoPendingUnderLock();

    protected abstract void ClearActiveUnderLock();

    protected abstract ValueTask<LocalCaptureResult> CaptureActiveCoreAsync(LocalCaptureContext context,
        CancellationToken cancellationToken);

    public abstract ValueTask<LocalCaptureResult> CaptureFullAsync(ObjectKindSet capturableObjectKinds,
        LocalCaptureContext context, CancellationToken cancellationToken);
}

internal sealed class PlayerStringCaptureSlot(
    PlayerStringCharacterFieldDefinition field,
    Func<CancellationToken, ValueTask<string>> query) : LocalCaptureSlot(field.DebounceMilliseconds)
{
    private string? _activeCandidate;
    private bool _activeQueries;
    private string? _pendingCandidate;
    private bool _pendingQueries;

    public void Invalidate(string? candidate = null)
    {
        Invalidate(candidate, DateTimeOffset.UtcNow);
    }

    private void Invalidate(string? candidate, DateTimeOffset now)
    {
        lock (Gate)
        {
            _pendingCandidate = candidate;
            _pendingQueries = candidate is null;
            MarkPendingUnderLock(now);
        }

        NotifyPending();
    }

    protected override void MovePendingToActiveUnderLock()
    {
        _activeCandidate = _pendingCandidate;
        _activeQueries = _pendingQueries;
        _pendingCandidate = null;
        _pendingQueries = false;
    }

    protected override void MergeActiveIntoPendingUnderLock()
    {
        if (HasPendingUnderLock)
        {
            return;
        }

        _pendingCandidate = _activeCandidate;
        _pendingQueries = _activeQueries;
    }

    protected override void ClearActiveUnderLock()
    {
        _activeCandidate = null;
        _activeQueries = false;
    }

    protected override async ValueTask<LocalCaptureResult> CaptureActiveCoreAsync(LocalCaptureContext context,
        CancellationToken cancellationToken)
    {
        var value = _activeQueries ? await query(cancellationToken).ConfigureAwait(false) : _activeCandidate;
        return new LocalCaptureResult(field.CreatePatch(value));
    }

    public override async ValueTask<LocalCaptureResult> CaptureFullAsync(ObjectKindSet capturableObjectKinds,
        LocalCaptureContext context, CancellationToken cancellationToken)
    {
        return new LocalCaptureResult(field.CreatePatch(await query(cancellationToken).ConfigureAwait(false)));
    }
}

internal sealed class ObjectStringCaptureSlot(
    ObjectStringCharacterFieldDefinition field,
    Func<nint, CancellationToken, ValueTask<string>> query,
    bool validateTrackedModState) : LocalCaptureSlot(field.DebounceMilliseconds)
{
    private HashSet<nint> _activeAddresses = new(8);
    private HashSet<nint> _pendingAddresses = new(8);
    private bool _activeClearsAll;
    private bool _pendingClearsAll;

    public void InvalidateAddress(nint address)
    {
        InvalidateAddress(address, DateTimeOffset.UtcNow);
    }

    private void InvalidateAddress(nint address, DateTimeOffset now)
    {
        lock (Gate)
        {
            _pendingClearsAll = false;
            _pendingAddresses.Add(address);
            MarkPendingUnderLock(now);
        }

        NotifyPending();
    }

    public void InvalidateClearAll()
    {
        lock (Gate)
        {
            _pendingClearsAll = true;
            _pendingAddresses.Clear();
            MarkPendingUnderLock(DateTimeOffset.UtcNow);
        }

        NotifyPending();
    }

    protected override void MovePendingToActiveUnderLock()
    {
        (_activeAddresses, _pendingAddresses) = (_pendingAddresses, _activeAddresses);
        _pendingAddresses.Clear();
        _activeClearsAll = _pendingClearsAll;
        _pendingClearsAll = false;
    }

    protected override void MergeActiveIntoPendingUnderLock()
    {
        if (_pendingClearsAll)
        {
            return;
        }

        if (_activeClearsAll)
        {
            if (!HasPendingUnderLock)
            {
                _pendingClearsAll = true;
                _pendingAddresses.Clear();
            }

            return;
        }

        _pendingAddresses.UnionWith(_activeAddresses);
    }

    protected override void ClearActiveUnderLock()
    {
        _activeAddresses.Clear();
        _activeClearsAll = false;
    }

    protected override ValueTask<LocalCaptureResult> CaptureActiveCoreAsync(LocalCaptureContext context,
        CancellationToken cancellationToken)
    {
        if (_activeClearsAll)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ClearAll());
        }

        return CaptureAsync(_activeAddresses, ObjectKindSet.Empty, context, cancellationToken);
    }

    public override ValueTask<LocalCaptureResult> CaptureFullAsync(ObjectKindSet capturableObjectKinds,
        LocalCaptureContext context, CancellationToken cancellationToken)
    {
        return CaptureAsync(null, capturableObjectKinds, context, cancellationToken);
    }

    private LocalCaptureResult ClearAll()
    {
        var values = field.ObjectKinds.ToDictionary(objectKind => new CharacterFieldKey(field.Type, objectKind),
            static _ => CharacterFieldValue.From(string.Empty));
        return new LocalCaptureResult(new CharacterSyncPatch(values));
    }

    private async ValueTask<LocalCaptureResult> CaptureAsync(IReadOnlySet<nint>? addresses, ObjectKindSet fullCaptureKinds,
        LocalCaptureContext context, CancellationToken cancellationToken)
    {
        var selectedKinds = fullCaptureKinds;
        if (addresses is not null)
        {
            foreach (var address in addresses)
            {
                if (context.TryResolveAddress(address, out var objectKind))
                {
                    if (field.ObjectKinds.Contains(objectKind))
                    {
                        selectedKinds = selectedKinds.Add(objectKind);
                    }
                }
                else
                {
                    selectedKinds = field.ObjectKinds.Where(context.TargetKinds.Contains)
                        .Aggregate(selectedKinds, (current, candidateKind) => current.Add(candidateKind));
                }
            }
        }

        Dictionary<CharacterFieldKey, CharacterFieldValue>? values = null;
        var fullCaptureRequiredKinds = ObjectKindSet.Empty;
        foreach (var objectKind in selectedKinds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (validateTrackedModState &&
                !fullCaptureKinds.Contains(objectKind) &&
                !context.MatchesTrackedPhysicalState(objectKind))
            {
                fullCaptureRequiredKinds = fullCaptureRequiredKinds.Add(objectKind);
                continue;
            }

            if (!context.TryGetTargetAddress(objectKind, out var address))
            {
                continue;
            }

            var value = address != nint.Zero ? await query(address, cancellationToken).ConfigureAwait(false) : string.Empty;
            (values ??= [])[new CharacterFieldKey(field.Type, objectKind)] = CharacterFieldValue.From(value);
        }

        return new LocalCaptureResult(values is null ? CharacterSyncPatch.Empty : new CharacterSyncPatch(values),
            fullCaptureRequiredKinds: fullCaptureRequiredKinds);
    }
}

internal sealed class LocalChangeSubscriptionContext(
    ILocalMessageSubscriptionSink subscriptions,
    Action<LocalCaptureSlot> markDirty)
{
    public LocalChangeSubscriptionContext(IMediatorSubscriber host, Action<LocalCaptureSlot> markDirty) : this(
        new MediatorSubscriptionSink(host), markDirty)
    {
    }

    public void On<TMessage>(Action<TMessage> handler) where TMessage : MessageBase
    {
        subscriptions.Subscribe(handler);
    }

    public void OnIntegrationReady(PairChangeType type, Action handler)
    {
        On<CharacterIntegrationReadyMessage>(message =>
        {
            if (message.Type == type)
            {
                handler();
            }
        });
    }

    public void OnIntegrationDisabled(PairChangeType type, Action handler)
    {
        On<CharacterIntegrationDisabledMessage>(message =>
        {
            if (message.Type == type)
            {
                handler();
            }
        });
    }

    internal void Attach(LocalCaptureSlot slot)
    {
        slot.Attach(markDirty);
    }

    private sealed class MediatorSubscriptionSink(IMediatorSubscriber host) : ILocalMessageSubscriptionSink
    {
        public void Subscribe<TMessage>(Action<TMessage> handler) where TMessage : MessageBase
        {
            host.Mediator.Subscribe(host, handler);
        }
    }
}

/// <summary>
/// Supplies a context with a particular target needed for local capture.
/// </summary>
internal interface ILocalCaptureEnvironment
{
    LocalCaptureContext CreateContext(CharacterSyncSnapshot snapshot,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars);
}

/// <summary>
/// Extends the basic local-capture environment with per-object readiness.
/// Required by full capture.
/// </summary>
internal interface ILocalFullCaptureEnvironment : ILocalCaptureEnvironment
{
    ValueTask<bool> EnsureReadyAsync(ObjectKind objectKind, CancellationToken cancellationToken);
}

internal enum LocalCapturePurpose
{
    PairSync,
    CharacterData
}

internal readonly struct LocalCaptureContext
{
    private static readonly IReadOnlyDictionary<ObjectKind, GameObjectHandler> EmptyTrackedObjects =
        ImmutableDictionary<ObjectKind, GameObjectHandler>.Empty;

    private readonly Func<ObjectKind, LocalModCaptureSidecar?>? _captureTrackedModState;
    private readonly IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> _currentModSidecars;
    private readonly nint _playerAddress;
    private readonly nint _minionOrMountAddress;
    private readonly nint _companionAddress;
    private readonly nint _petAddress;
    private readonly nint _fashionAccessoryAddress;

    public LocalCaptureContext(CharacterSyncSnapshot currentSnapshot,
        IReadOnlyDictionary<ObjectKind, GameObjectHandler> trackedObjects,
        Func<ObjectKind, LocalModCaptureSidecar?>? captureTrackedModState = null,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar>? currentModSidecars = null,
        LocalCapturePurpose purpose = LocalCapturePurpose.PairSync)
    {
        Purpose = purpose;
        CurrentSnapshot = currentSnapshot;
        TrackedObjects = trackedObjects;
        TargetKinds = CaptureTargetKinds(trackedObjects);
        _playerAddress = GetAddress(trackedObjects, ObjectKind.Player);
        _minionOrMountAddress = GetAddress(trackedObjects, ObjectKind.MinionOrMount);
        _companionAddress = GetAddress(trackedObjects, ObjectKind.Companion);
        _petAddress = GetAddress(trackedObjects, ObjectKind.Pet);
        _fashionAccessoryAddress = GetAddress(trackedObjects, ObjectKind.FashionAccessory);
        _captureTrackedModState = captureTrackedModState;
        _currentModSidecars = currentModSidecars ?? ImmutableDictionary<ObjectKind, LocalModCaptureSidecar>.Empty;
    }

    internal LocalCaptureContext(CharacterSyncSnapshot currentSnapshot,
        IReadOnlyDictionary<ObjectKind, nint> targetAddresses,
        Func<ObjectKind, LocalModCaptureSidecar?>? captureTrackedModState = null,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar>? currentModSidecars = null,
        LocalCapturePurpose purpose = LocalCapturePurpose.PairSync)
    {
        Purpose = purpose;
        CurrentSnapshot = currentSnapshot;
        TrackedObjects = null;
        TargetKinds = CaptureTargetKinds(targetAddresses);
        _playerAddress = targetAddresses.GetValueOrDefault(ObjectKind.Player);
        _minionOrMountAddress = targetAddresses.GetValueOrDefault(ObjectKind.MinionOrMount);
        _companionAddress = targetAddresses.GetValueOrDefault(ObjectKind.Companion);
        _petAddress = targetAddresses.GetValueOrDefault(ObjectKind.Pet);
        _fashionAccessoryAddress = targetAddresses.GetValueOrDefault(ObjectKind.FashionAccessory);
        _captureTrackedModState = captureTrackedModState;
        _currentModSidecars = currentModSidecars ?? ImmutableDictionary<ObjectKind, LocalModCaptureSidecar>.Empty;
    }

    private CharacterSyncSnapshot CurrentSnapshot { get; }

    public LocalCapturePurpose Purpose { get; }

    public IReadOnlyDictionary<ObjectKind, GameObjectHandler> TrackedObjects => field ?? EmptyTrackedObjects;

    public ObjectKindSet TargetKinds { get; }

    public bool TryGetTargetAddress(ObjectKind objectKind, out nint address)
    {
        if (TargetKinds.Contains(objectKind))
        {
            address = objectKind switch
            {
                ObjectKind.Player => _playerAddress,
                ObjectKind.MinionOrMount => _minionOrMountAddress,
                ObjectKind.Companion => _companionAddress,
                ObjectKind.Pet => _petAddress,
                ObjectKind.FashionAccessory => _fashionAccessoryAddress,
                _ => nint.Zero
            };
            return true;
        }

        address = nint.Zero;
        return false;
    }

    public bool TryResolveAddress(nint address, out ObjectKind objectKind)
    {
        objectKind = default;
        if (address == nint.Zero)
        {
            return false;
        }

        var found = false;
        foreach (var candidateKind in TargetKinds)
        {
            if (!TryGetTargetAddress(candidateKind, out var candidateAddress) || candidateAddress != address)
            {
                continue;
            }

            if (found)
            {
                objectKind = default;
                return false;
            }

            objectKind = candidateKind;
            found = true;
        }

        return found;
    }

    private static nint GetAddress(IReadOnlyDictionary<ObjectKind, GameObjectHandler> trackedObjects, ObjectKind objectKind)
    {
        return trackedObjects.TryGetValue(objectKind, out var handler) ? handler.Address : nint.Zero;
    }

    private static ObjectKindSet CaptureTargetKinds<T>(IReadOnlyDictionary<ObjectKind, T> targets)
    {
        var result = ObjectKindSet.Empty;
        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            if (targets.ContainsKey(objectKind))
            {
                result = result.Add(objectKind);
            }
        }

        return result;
    }

    public bool MatchesTrackedPhysicalState(ObjectKind objectKind)
    {
        if (_captureTrackedModState?.Invoke(objectKind) is not { } tracked)
        {
            return false;
        }

        return _currentModSidecars.TryGetValue(objectKind, out var current)
            ? current.PhysicalStateEquals(tracked)
            : tracked.PhysicalReplacements.IsDefaultOrEmpty &&
              CurrentSnapshot.GetFiles(PairChangeType.ModdedPaths, objectKind).IsDefaultOrEmpty;
    }
}

internal readonly struct LocalCaptureResult(
    CharacterSyncPatch patch,
    IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar>? modSidecars = null,
    ObjectKindSet fullCaptureRequiredKinds = default)
{
    public static LocalCaptureResult Empty => new(CharacterSyncPatch.Empty);
    public CharacterSyncPatch Patch { get; } = patch;

    public IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> ModSidecars { get; } =
        modSidecars ?? ImmutableDictionary<ObjectKind, LocalModCaptureSidecar>.Empty;

    public ObjectKindSet FullCaptureRequiredKinds { get; } = fullCaptureRequiredKinds;

    public CharacterSyncSnapshot ApplyTo(CharacterSyncSnapshot baseline,
        IDictionary<ObjectKind, LocalModCaptureSidecar> sidecars, CharacterSyncAlgebra syncAlgebra)
    {
        var merged = syncAlgebra.ApplyPatch(baseline, Patch).Snapshot;
        foreach (var field in Patch.Fields)
        {
            if (field.Type != PairChangeType.ModdedPaths)
            {
                continue;
            }

            if (ModSidecars.TryGetValue(field.ObjectKind, out var sidecar))
            {
                sidecars[field.ObjectKind] = sidecar;
            }
            else
            {
                sidecars.Remove(field.ObjectKind);
            }
        }

        return merged;
    }
}

internal readonly struct LocalFullCaptureResult(
    CharacterSyncSnapshot snapshot,
    IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> modSidecars,
    IEnumerable<CharacterFieldIntegration>? successfulSources = null)
{
    public CharacterSyncSnapshot Snapshot { get; } = snapshot;
    public IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> ModSidecars { get; } = modSidecars;

    /// <summary>
    /// Sources that were successfully captured. Failed or deferred sources retain their pending work.
    /// </summary>
    public ImmutableArray<CharacterFieldIntegration> SuccessfulSources { get; } =
        successfulSources?.ToImmutableArray() ?? [];
}

internal readonly struct LocalIncrementalCaptureResult(
    CharacterSyncSnapshot snapshot,
    IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> modSidecars,
    ObjectKindSet fullCaptureRequiredKinds,
    ObjectKindSet patchedModKinds,
    IEnumerable<CharacterFieldIntegration>? retrySources = null)
{
    public CharacterSyncSnapshot Snapshot { get; } = snapshot;
    public IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> ModSidecars { get; } = modSidecars;
    public ObjectKindSet FullCaptureRequiredKinds { get; } = fullCaptureRequiredKinds;
    public ObjectKindSet PatchedModKinds { get; } = patchedModKinds;

    /// <summary>
    /// Sources whose capture must be retried without replacing their previous values.
    /// </summary>
    public ImmutableArray<CharacterFieldIntegration> RetrySources { get; } = retrySources?.ToImmutableArray() ?? [];
}

internal sealed class LocalModCaptureSidecar(
    IEnumerable<FileReplacement> physicalReplacements,
    IReadOnlySet<string>? activeTransientGamePaths = null,
    TransientResourceManager.ResourceObservationStamp? resourceObservationStamp = null)
{
    public static LocalModCaptureSidecar Empty { get; } = new([]);

    public TransientResourceManager.ResourceObservationStamp? ResourceObservationStamp { get; } = resourceObservationStamp;

    public ImmutableArray<LocalFileReplacementData> PhysicalReplacements { get; } = physicalReplacements
        .Select(static replacement => new LocalFileReplacementData(replacement.Hash, replacement.ResolvedPath, [
            .. replacement.GamePaths.Where(static path => !string.IsNullOrWhiteSpace(path))
                .Select(FileReplacement.NormalizeGamePath)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
        ]))
        .OrderBy(static replacement => replacement.ResolvedPath, StringComparer.Ordinal)
        .ThenBy(static replacement => replacement.Hash, StringComparer.OrdinalIgnoreCase)
        .ThenBy(static replacement => string.Join('\0', replacement.GamePaths), StringComparer.Ordinal)
        .ToImmutableArray();

    public IReadOnlySet<string> ActiveTransientGamePaths { get; } =
        activeTransientGamePaths?.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase) ??
        ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    public HashSet<FileReplacement> ClonePhysicalReplacements()
    {
        return PhysicalReplacements.Select(ToFileReplacement).ToHashSet(FileReplacementComparer.Instance);
    }

    public List<LocalFileReplacementData> BuildLocalFileReplacements()
    {
        return PhysicalReplacements
            .Where(static replacement => !string.IsNullOrWhiteSpace(replacement.Hash) &&
                                         !string.IsNullOrWhiteSpace(replacement.ResolvedPath) &&
                                         Path.IsPathRooted(replacement.ResolvedPath) &&
                                         replacement.GamePaths.Any(path => !string.Equals(path, replacement.ResolvedPath,
                                             StringComparison.OrdinalIgnoreCase)))
            .OrderBy(static replacement => replacement.Hash, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static replacement => replacement.ResolvedPath, StringComparer.Ordinal)
            .Select(static replacement => new LocalFileReplacementData(
                replacement.Hash, replacement.ResolvedPath, [.. replacement.GamePaths]))
            .ToList();
    }

    public ImmutableArray<NormalizedFileReplacement> BuildCanonicalFileReplacements()
    {
        return NormalizedFileReplacement.Merge(PhysicalReplacements.Select(static replacement =>
        {
            var path = FileReplacement.NormalizeResolvedPath(replacement.ResolvedPath);
            var swap = FileReplacement.IsSwapPath(path, replacement.GamePaths) ? path : string.Empty;
            return NormalizedFileReplacement.Create(replacement.Hash, swap, replacement.GamePaths);
        }));
    }

    /// <summary> Compares content hashes, exact physical paths and normalized game mappings. </summary>
    public bool PhysicalStateEquals(LocalModCaptureSidecar other)
    {
        if (PhysicalReplacements.Length != other.PhysicalReplacements.Length)
        {
            return false;
        }

        for (var index = 0; index < PhysicalReplacements.Length; index++)
        {
            var left = PhysicalReplacements[index];
            var right = other.PhysicalReplacements[index];
            if (!string.Equals(left.Hash, right.Hash, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(left.ResolvedPath, right.ResolvedPath, StringComparison.Ordinal) ||
                !left.GamePaths.SequenceEqual(right.GamePaths))
            {
                return false;
            }
        }

        return true;
    }

    private static FileReplacement ToFileReplacement(LocalFileReplacementData replacement)
    {
        return new FileReplacement(replacement.GamePaths, replacement.ResolvedPath) { Hash = replacement.Hash };
    }
}