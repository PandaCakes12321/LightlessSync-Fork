using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Penumbra.Api.Enums;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Integrations;

internal sealed class PenumbraIntegration(IPenumbraCapture capture, IPenumbraRealization realization,
    CacheLeaseRegistry cacheLeases)
    : CharacterFieldIntegration([ModdedPathsDefinition, ManipulationDefinition]), IStructuralSourceCleanup
{
    private readonly PenumbraCaptureSlot _captureSlot = new(capture);

    internal static readonly FileReplacementCharacterFieldDefinition ModdedPathsDefinition = new(
        PairChangeType.ModdedPaths, 1000);

    internal static readonly PlayerStringCharacterFieldDefinition ManipulationDefinition = new(PairChangeType.Manipulation,
        250, static data => data.ManipulationData, static (data, value) => data.ManipulationData = value);

    public override string DisplayName => "Penumbra";

    public override bool IsRequiredForFullCapture => true;

    public override LocalCaptureSlot CaptureSlot => _captureSlot;

    internal Task<CacheLeaseRegistry.CacheLease> AcquireModFileLeaseAsync(CharacterSyncSnapshot snapshot,
        CancellationToken cancellationToken)
        => cacheLeases.AcquireValidHashesAsync(PairTrackedObjectKinds.All
            .SelectMany(kind => snapshot.GetFiles(PairChangeType.ModdedPaths, kind))
            .Where(static file => string.IsNullOrWhiteSpace(file.FileSwapPath))
            .Select(static file => file.Hash), cancellationToken);

    public async Task<IntegrationApplyResult> ApplyModStateAsync(PairApplyTargetContext context,
        IReadOnlyDictionary<(string GamePath, string? Hash), string> moddedPaths, IPairAnimationPolicy animationPolicy,
        string collectionName)
    {
        var mappings = PrepareModMappings(moddedPaths);

        if (mappings.AnimationPaths is { } animationPaths)
        {
            await animationPolicy.StripIncompatiblePapAsync(context.DesiredSnapshot, animationPaths, context.CancellationToken)
                .ConfigureAwait(false);

            foreach (var (key, value) in animationPaths)
            {
                mappings.Paths[key.GamePath] = value;
            }
        }

        return await ApplyCollectionStateAsync(context, collectionName, mappings).ConfigureAwait(false);
    }

    public Task<IntegrationApplyResult> ApplyManipulationAsync(PairApplyTargetContext context, string collectionName)
    {
        return ApplyCollectionStateAsync(context, collectionName);
    }

    private async Task<IntegrationApplyResult> ApplyCollectionStateAsync(PairApplyTargetContext context,
        string collectionName, PreparedModMappings? mappings = null)
    {
        if (context.PenumbraSession is not { } session)
        {
            return IntegrationApplyResult.Retry("Penumbra realization session ended before collection preparation");
        }

        var snapshot = await EnsureCollectionAsync(context, collectionName, session).ConfigureAwait(false);
        if (snapshot is null)
        {
            return IntegrationApplyResult.Retry("Penumbra collection preparation failed");
        }

        var manipulation = context.DesiredSnapshot.GetString(PairChangeType.Manipulation, ObjectKind.Player);
        var replacementPaths = mappings?.Paths;
        IReadOnlyDictionary<string, string> desiredPaths = replacementPaths is null ? snapshot.ModPaths : replacementPaths;
        bool needsWrite = snapshot.IsQuiesced || !snapshot.Matches(desiredPaths, manipulation, mappings?.ModelHashes);
        var writePaths = needsWrite
            ? replacementPaths ?? snapshot.ModPaths.ToDictionary(StringComparer.Ordinal)
            : null;
        var state = new PenumbraTemporaryCollectionState(snapshot.CollectionId, context.Target.ObjectIndex,
            snapshot.IsAssignedTo(context.Target) ? PenumbraCollectionAssignment.Verify : PenumbraCollectionAssignment.Assign,
            writePaths, manipulation);
        var runtimeResult = default(PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult>);
        var targetExecution = default(PairTargetEffectExecution);
        bool staleModPaths = false;
        PenumbraModState? preparedModState = null;
        if (writePaths is not null && mappings is { } replacement)
        {
            preparedModState = new PenumbraModState(writePaths.ToImmutableDictionary(StringComparer.Ordinal),
                await cacheLeases.AcquireValidHashesAsync(replacement.CacheHashCandidates, context.CancellationToken)
                    .ConfigureAwait(false))
            {
                ModelHashes = replacement.ModelHashes,
            };
        }

        try
        {
            await realization.RunFrameworkTransactionAsync(() =>
                {
                    targetExecution = context.ExecuteOnValidatedTarget(target =>
                    {
                        if (mappings is not null && context.CanWriteModPaths?.Invoke() == false)
                        {
                            staleModPaths = true;
                            return false;
                        }

                        runtimeResult = realization.ReconcileOnFrameworkThread(
                            snapshot.Handle, context.ApplicationId, state);
                        return runtimeResult.Completed &&
                               RecordTargetMutation(session, snapshot, target, state, ref preparedModState, runtimeResult.Value);
                    });
                })
                .ConfigureAwait(false);
        }
        finally
        {
            preparedModState?.Dispose();
        }

        if (!targetExecution.TargetAdmitted)
        {
            return IntegrationApplyResult.Retry("Penumbra target incarnation changed during apply");
        }

        if (staleModPaths)
        {
            return IntegrationApplyResult.Retry("Local file preferences changed during Penumbra apply");
        }

        if (runtimeResult.Status == PenumbraRuntimeOperationStatus.SessionEnded)
        {
            InvalidateCollection(session, snapshot.Handle);
            return IntegrationApplyResult.Retry("Penumbra runtime session ended during apply");
        }

        if (runtimeResult.Completed && runtimeResult.Value.CollectionMissing)
        {
            InvalidateCollection(session, snapshot.Handle);
            return IntegrationApplyResult.Retry("Penumbra collection no longer exists") with
            {
                InvalidatedTypes = PairChangeType.ModdedPaths | PairChangeType.Manipulation,
            };
        }

        var acknowledged = targetExecution.ActionSucceeded;
        var failure = !runtimeResult.Completed ? "Penumbra became unavailable during apply" :
            !runtimeResult.Value.StateAcknowledged ? $"Penumbra rejected the temporary collection state: {runtimeResult.Value.StateResult}" :
            !runtimeResult.Value.AssignmentAcknowledged ? $"Penumbra rejected the temporary collection assignment: {runtimeResult.Value.AssignmentResult}" :
            !acknowledged ? "Penumbra acknowledgement could not be recorded" : null;
        return failure is null ? IntegrationApplyResult.Applied() : IntegrationApplyResult.Retry(failure);
    }

    public void ActivateRuntimeSession(PairPenumbraSession session, PenumbraRuntimeSession runtimeSession)
    {
        if (!session.TryActivateRuntimeSession(runtimeSession, out var invalidatedCollection))
        {
            return;
        }

        UnregisterInvalidatedCollection(invalidatedCollection);
    }

    public bool InvalidateRuntimeSession(PairPenumbraSession session, PenumbraRuntimeSession runtimeSession)
    {
        return UnregisterInvalidatedCollection(session.InvalidateRuntimeSession(runtimeSession));
    }

    public Guid? CloseSessionAndRelinquishCollection(PairPenumbraSession session)
    {
        if (session.CloseAndTakeCollectionForCleanup() is not { } relinquished)
        {
            return null;
        }

        realization.RelinquishJanitor(relinquished);
        return relinquished.CollectionId;
    }

    public async ValueTask<PairStructuralQuiesceResult> QuiesceAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        if (context.PenumbraSession is not { Current: { } cleanup } session)
        {
            return PairStructuralQuiesceResult.NoOp();
        }

        var assignedToCleanupTarget = context.Target is { } cleanupTarget && cleanup.IsAssignedTo(cleanupTarget);
        if (!realization.IsCollectionCurrent(cleanup.Handle))
        {
            InvalidateCollection(session, cleanup.Handle);
            return PairStructuralQuiesceResult.NoOp();
        }

        if (cleanup.IsQuiesced)
        {
            var assignedToCurrentTarget = assignedToCleanupTarget &&
                                          await context.ExecuteOnValidatedTargetAsync(
                                              target => context.RedrawWork?.CaptureOwned(target), cancellationToken)
                                              .ConfigureAwait(false);
            if (session.CommitQuiesced(cleanup, context.ApplicationId) is null)
            {
                return PairStructuralQuiesceResult.Retry(
                    "Penumbra collection changed before quiesce ownership could be claimed");
            }

            return PairStructuralQuiesceResult.NoOp(true, assignedToCurrentTarget);
        }

        if (context.ReleasesStructuralSources && !assignedToCleanupTarget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return session.CommitDetachedForRelease(cleanup, context.ApplicationId) is not null
                ? PairStructuralQuiesceResult.NoOp(true)
                : PairStructuralQuiesceResult.Retry(
                    "Penumbra collection changed before detached release could be claimed");
        }

        var emptyState = new PenumbraTemporaryCollectionState(cleanup.CollectionId, cleanup.Assignment?.ObjectIndex ?? 0,
            PenumbraCollectionAssignment.None, new Dictionary<string, string>(StringComparer.Ordinal), string.Empty);

        PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult> runtimeResult = default;
        var committed = false;

        void Reconcile()
        {
            runtimeResult = realization.ReconcileOnFrameworkThread(cleanup.Handle, context.ApplicationId, emptyState);
            committed = runtimeResult is { Completed: true, Value.Succeeded: true } &&
                        session.CommitQuiesced(cleanup, context.ApplicationId) is not null;
        }

        if (assignedToCleanupTarget)
        {
            var executed = await context.ExecuteOnValidatedTargetAsync(target =>
            {
                context.RedrawWork?.CaptureOwned(target);
                Reconcile();
            }, cancellationToken)
                .ConfigureAwait(false);
            if (!executed)
            {
                return PairStructuralQuiesceResult.Retry("Penumbra cleanup target is no longer current");
            }
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            await realization.RunFrameworkTransactionAsync(Reconcile).ConfigureAwait(false);
        }

        if (runtimeResult.Status == PenumbraRuntimeOperationStatus.SessionEnded)
        {
            InvalidateCollection(session, cleanup.Handle);
            return PairStructuralQuiesceResult.NoOp();
        }

        if (runtimeResult.Completed && runtimeResult.Value.CollectionMissing)
        {
            InvalidateCollection(session, cleanup.Handle);
            return PairStructuralQuiesceResult.NoOp(requiresRedrawBarrier: assignedToCleanupTarget);
        }

        if (!runtimeResult.Completed)
        {
            return PairStructuralQuiesceResult.Retry("Penumbra became unavailable while quiescing the collection");
        }

        if (!runtimeResult.Value.Succeeded)
        {
            return PairStructuralQuiesceResult.Retry($"Penumbra rejected the empty collection state: {runtimeResult.Value.StateResult}");
        }

        return committed
            ? PairStructuralQuiesceResult.Completed(assignedToCleanupTarget)
            : PairStructuralQuiesceResult.Retry("Penumbra collection changed before quiesce could be recorded");
    }

    public async ValueTask<PairCleanupStepResult> FinalizeReleaseAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        if (context.PenumbraSession is not { Current: { } cleanup } session)
        {
            return PairCleanupStepResult.NoOp();
        }

        if (!cleanup.IsQuiesced)
        {
            return PairCleanupStepResult.Retry("Penumbra collection was not quiesced before release");
        }

        if (cleanup.CleanupId != context.ApplicationId)
        {
            return PairCleanupStepResult.Retry("Penumbra collection is owned by another cleanup lifecycle");
        }

        if (!realization.IsCollectionCurrent(cleanup.Handle))
        {
            InvalidateCollection(session, cleanup.Handle);
            return PairCleanupStepResult.NoOp();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var runtimeResult = await realization.ReleaseAsync(cleanup.Handle, context.ApplicationId).ConfigureAwait(false);
        if (runtimeResult.Status == PenumbraRuntimeOperationStatus.SessionEnded)
        {
            InvalidateCollection(session, cleanup.Handle);
            return PairCleanupStepResult.NoOp();
        }

        if (!runtimeResult.Completed)
        {
            return PairCleanupStepResult.Retry("Penumbra is unavailable while releasing the collection");
        }

        var result = runtimeResult.Value;
        if (result is not (PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing))
        {
            return PairCleanupStepResult.Retry(result.HasValue
                ? $"Penumbra rejected collection release: {result.Value}"
                : "Penumbra is unavailable while releasing the collection");
        }

        if (session.CommitReleased(cleanup, context.ApplicationId) is not { } release)
        {
            return PairCleanupStepResult.Retry("Penumbra collection changed before release could be recorded");
        }

        realization.UnregisterJanitor(release);
        return result == PenumbraApiEc.Success ? PairCleanupStepResult.Completed() : PairCleanupStepResult.NoOp();
    }

    public override void Subscribe(LocalChangeSubscriptionContext context)
    {
        context.On<PenumbraModSettingChangedMessage>(message =>
        {
            if (PenumbraModSettingRules.RequiresOutboundStateRefresh(message.Change))
            {
                _captureSlot.InvalidateAllTracked();
            }
        });
        context.On<LocalModdedPathRefreshRequestedMessage>(_ => _captureSlot.InvalidateAllTracked());
        context.On<TransientResourceChangedMessage>(message => _captureSlot.InvalidateTransient(message.ObjectKind));
        context.On<CreateCacheForObjectMessage>(message =>
            _captureSlot.RequestFullCapture(ObjectKindSet.From(message.ObjectToCreateFor.ObjectKind)));
        context.On<ClearCacheForObjectMessage>(message =>
        {
            if (message.ObjectToCreateFor.ObjectKind != ObjectKind.Pet)
            {
                _captureSlot.RequestFullCapture(ObjectKindSet.From(message.ObjectToCreateFor.ObjectKind));
            }
        });
        context.On<ClassJobChangedMessage>(message =>
        {
            if (message.GameObjectHandler.ObjectKind == ObjectKind.Player)
            {
                _captureSlot.RequestFullCapture(ObjectKindSet.From(ObjectKind.Player).Add(ObjectKind.Pet));
            }
        });
    }

    private async Task<PairPenumbraSessionSnapshot?> EnsureCollectionAsync(PairApplyTargetContext context,
        string collectionName, PairPenumbraSession session)
    {
        if (!context.IsHandlerLifetimeCurrent())
        {
            return null;
        }

        if (session.Current is { } current)
        {
            if (realization.IsCollectionCurrent(current.Handle))
            {
                return current;
            }

            InvalidateCollection(session, current.Handle);
        }

        context.CancellationToken.ThrowIfCancellationRequested();
        PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle> creation;
        try
        {
            creation = await realization.CreateTemporaryCollectionAsync(collectionName).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }

        if (!creation.Completed || creation.Value.CollectionId == Guid.Empty)
        {
            return null;
        }

        var handle = creation.Value;
        var collectionId = handle.CollectionId;
        realization.RegisterJanitor(collectionId);
        if (!session.TryAdoptJanitorOwnedCollection(handle))
        {
            await ReleaseUnadoptedCollectionAsync(handle, context.ApplicationId).ConfigureAwait(false);
            return null;
        }

        if (!realization.IsCollectionCurrent(handle))
        {
            InvalidateCollection(session, handle);
            return null;
        }

        return session.Current;
    }

    private static bool RecordTargetMutation(PairPenumbraSession session, PairPenumbraSessionSnapshot snapshot,
        PairTarget target, PenumbraTemporaryCollectionState state,
        ref PenumbraModState? preparedModState,
        PenumbraTemporaryCollectionApplyResult ipcResult)
    {
        if (ipcResult.CollectionMissing)
            return false;

        PairTarget? assignment = state.Assignment != PenumbraCollectionAssignment.None && ipcResult.AssignmentAcknowledged ? target : null;
        bool recorded;
        if (state.UpdateState && ipcResult.StateAcknowledged)
        {
            recorded = session.TryAcknowledgeState(snapshot, preparedModState ?? snapshot.ModState,
                state.ManipulationData, assignment);
            if (recorded)
            {
                // If recorded, then TryAcknowledgeState succeeded and took ownership of the modState.
                // Null the reference here, so it doesn't get cleaned up by ApplyCollectionStateAsync.
                preparedModState = null;
            }
        }
        else
        {
            recorded = assignment is null || session.TryConfirmAssignment(snapshot, target);
        }
        return recorded && ipcResult.Succeeded;
    }

    private bool UnregisterInvalidatedCollection(Guid? collectionId)
    {
        if (collectionId is not { } release)
        {
            return false;
        }

        realization.UnregisterJanitor(release);
        return true;
    }

    private bool InvalidateCollection(PairPenumbraSession session, PenumbraTemporaryCollectionHandle handle)
    {
        return UnregisterInvalidatedCollection(session.InvalidateCollection(handle));
    }

    private async Task ReleaseUnadoptedCollectionAsync(PenumbraTemporaryCollectionHandle handle, Guid applicationId)
    {
        var collectionId = handle.CollectionId;
        try
        {
            var runtimeResult = await realization.ReleaseAsync(handle, applicationId).ConfigureAwait(false);
            if (runtimeResult.Status == PenumbraRuntimeOperationStatus.SessionEnded ||
                runtimeResult is { Completed: true, Value: PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing })
            {
                realization.UnregisterJanitor(collectionId);
                return;
            }
        }
        catch { /* the janitor will take care of it */ }

        realization.RelinquishJanitor(PairPenumbraSessionSnapshot.Empty(handle));
    }

    internal static PreparedModMappings PrepareModMappings(IReadOnlyDictionary<(string GamePath, string? Hash), string> source)
    {
        Dictionary<string, string> paths = new(source.Count, StringComparer.Ordinal);
        Dictionary<(string GamePath, string? Hash), string>? animationPaths = null;
        List<string>? cacheHashes = null;
        ImmutableDictionary<string, string?>.Builder? modelHashes = null;
        foreach (var (key, value) in source)
        {
            if (key.Hash is { } hash)
                (cacheHashes ??= []).Add(hash);

            if (AssetPathClassifier.IsPapPath(key.GamePath) || AssetPathClassifier.IsSklbPath(key.GamePath))
            {
                (animationPaths ??= [])[key] = value;
                continue;
            }

            paths[key.GamePath] = value;
            if (!AssetPathClassifier.IsModelPath(key.GamePath))
                continue;

            var hashes = modelHashes ??= PenumbraModState.Empty.ModelHashes.ToBuilder();
            string path = LoadedModelTriangleReader.NormalizePath(value);
            hashes[path] = hashes.TryGetValue(path, out string? existing)
                && !string.Equals(existing, key.Hash, StringComparison.OrdinalIgnoreCase) ? string.Empty : key.Hash;
        }

        return new PreparedModMappings(paths, animationPaths, cacheHashes is null ? [] : cacheHashes,
            modelHashes?.ToImmutable() ?? PenumbraModState.Empty.ModelHashes);
    }

    internal readonly record struct PreparedModMappings(
        Dictionary<string, string> Paths,
        Dictionary<(string GamePath, string? Hash), string>? AnimationPaths,
        IReadOnlyList<string> CacheHashCandidates,
        ImmutableDictionary<string, string?> ModelHashes);

    private sealed class PenumbraCaptureSlot(IPenumbraCapture capture)
        : LocalCaptureSlot(ModdedPathsDefinition.DebounceMilliseconds)
    {
        private ObjectKindSet _activeTransientKinds;
        private ObjectKindSet _pendingTransientKinds;
        private ObjectKindSet _activeRequestedFullCaptureKinds;
        private ObjectKindSet _pendingRequestedFullCaptureKinds;
        private bool _activeCapturesAllTracked;
        private bool _pendingCapturesAllTracked;

        public void InvalidateAllTracked()
        {
            lock (Gate)
            {
                _pendingCapturesAllTracked = true;
                MarkPendingUnderLock(DateTimeOffset.UtcNow);
            }

            NotifyPending();
        }

        public void InvalidateTransient(ObjectKind objectKind)
        {
            lock (Gate)
            {
                _pendingTransientKinds = _pendingTransientKinds.Add(objectKind);
                MarkPendingUnderLock(DateTimeOffset.UtcNow);
            }

            NotifyPending();
        }

        public void RequestFullCapture(ObjectKindSet objectKinds)
        {
            lock (Gate)
            {
                _pendingRequestedFullCaptureKinds = _pendingRequestedFullCaptureKinds.Union(objectKinds);
                MarkPendingUnderLock(DateTimeOffset.UtcNow);
            }

            NotifyPending();
        }

        protected override void MovePendingToActiveUnderLock()
        {
            _activeTransientKinds = _pendingTransientKinds;
            _pendingTransientKinds = ObjectKindSet.Empty;
            _activeRequestedFullCaptureKinds = _pendingRequestedFullCaptureKinds;
            _pendingRequestedFullCaptureKinds = ObjectKindSet.Empty;
            _activeCapturesAllTracked = _pendingCapturesAllTracked;
            _pendingCapturesAllTracked = false;
        }

        protected override void MergeActiveIntoPendingUnderLock()
        {
            _pendingTransientKinds = _pendingTransientKinds.Union(_activeTransientKinds);
            _pendingRequestedFullCaptureKinds =
                _pendingRequestedFullCaptureKinds.Union(_activeRequestedFullCaptureKinds);
            _pendingCapturesAllTracked |= _activeCapturesAllTracked;
        }

        protected override void ClearActiveUnderLock()
        {
            _activeTransientKinds = ObjectKindSet.Empty;
            _activeRequestedFullCaptureKinds = ObjectKindSet.Empty;
            _activeCapturesAllTracked = false;
        }

        protected override ValueTask<LocalCaptureResult> CaptureActiveCoreAsync(LocalCaptureContext context,
            CancellationToken cancellationToken)
        {
            return CaptureAsync(_activeTransientKinds, ObjectKindSet.Empty, _activeRequestedFullCaptureKinds,
                _activeCapturesAllTracked, context, cancellationToken);
        }

        public override ValueTask<LocalCaptureResult> CaptureFullAsync(ObjectKindSet capturableObjectKinds,
            LocalCaptureContext context, CancellationToken cancellationToken)
        {
            return CaptureAsync(ObjectKindSet.Empty, capturableObjectKinds, ObjectKindSet.Empty, false, context,
                cancellationToken);
        }

        private async ValueTask<LocalCaptureResult> CaptureAsync(ObjectKindSet transientKinds,
            ObjectKindSet fullCaptureKinds, ObjectKindSet requestedFullCaptureKinds, bool captureAllTracked,
            LocalCaptureContext context, CancellationToken cancellationToken)
        {
            var selectedKinds = fullCaptureKinds;
            foreach (var objectKind in transientKinds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!context.HasTarget(objectKind))
                {
                    continue;
                }

                if (context.MatchesTrackedPhysicalState(objectKind))
                {
                    selectedKinds = selectedKinds.Add(objectKind);
                }
                else
                {
                    requestedFullCaptureKinds = requestedFullCaptureKinds.Add(objectKind);
                }
            }

            if (captureAllTracked)
            {
                foreach (var objectKind in ModdedPathsDefinition.ObjectKinds)
                {
                    if (context.HasTarget(objectKind))
                    {
                        selectedKinds = selectedKinds.Add(objectKind);
                    }
                }
            }

            var includeManipulation = captureAllTracked || fullCaptureKinds.Contains(ObjectKind.Player);
            if (selectedKinds.IsEmpty && !includeManipulation)
            {
                return requestedFullCaptureKinds.IsEmpty
                    ? LocalCaptureResult.Empty
                    : new LocalCaptureResult(CharacterSyncPatch.Empty,
                        fullCaptureRequiredKinds: requestedFullCaptureKinds);
            }

            var captured = await capture.CaptureAsync(context.TrackedObjects, selectedKinds,
                    context.Purpose == LocalCapturePurpose.CharacterData
                        ? PenumbraCapturePurpose.CharacterData
                        : !fullCaptureKinds.IsEmpty
                        ? PenumbraCapturePurpose.FullCapture
                        : PenumbraCapturePurpose.IncrementalCapture, includeManipulation, cancellationToken)
                .ConfigureAwait(false);

            Dictionary<CharacterFieldKey, CharacterFieldValue> values = [];
            Dictionary<ObjectKind, LocalModCaptureSidecar> sidecars = [];
            foreach (var objectKind in selectedKinds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!captured.Objects.TryGetValue(objectKind, out var capturedObject))
                {
                    continue;
                }

                values[new CharacterFieldKey(PairChangeType.ModdedPaths, objectKind)] = CharacterFieldValue.From(
                    capturedObject.BuildCanonicalFileReplacements());
                sidecars[objectKind] = capturedObject;
            }

            if (includeManipulation)
            {
                values[new CharacterFieldKey(PairChangeType.Manipulation, ObjectKind.Player)] =
                    CharacterFieldValue.From(captured.ManipulationData);
            }

            return new LocalCaptureResult(values.Count == 0 ? CharacterSyncPatch.Empty : new CharacterSyncPatch(values),
                sidecars, requestedFullCaptureKinds);
        }
    }
}
