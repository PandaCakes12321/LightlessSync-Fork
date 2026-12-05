using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using Microsoft.Extensions.Logging;
using System.Threading.Channels;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal static class PlayerReconciliationSchedule
{
    private static readonly TimeSpan ZoningRecheckDelay = TimeSpan.FromMilliseconds(250);

    public static DateTimeOffset? RetryAtForRuntimeBlock(TimeSpan? remaining, DateTimeOffset observedAt)
    {
        if (remaining is null)
        {
            // If we're in tue middle of zoning, check back in a bit.
            return observedAt + ZoningRecheckDelay;
        }

        return remaining is { } delay && delay > TimeSpan.Zero ? observedAt + delay : null;
    }
}

internal sealed partial class PairHandler
{
    private enum PlayerRealizationPhase
    {
        Preparing,
        Applying
    }

    private sealed class ActivePlayerRealization(
        PlayerRealizationPlan plan,
        CancellationTokenSource preparationCancellation) : IDisposable
    {
        public PlayerRealizationPlan Plan { get; } = plan;

        public PairPlayerApplyState.OptimizationReplay? OptimizationReplay { get; init; }
        public CancellationTokenSource PreparationCancellation { get; } = preparationCancellation;
        public CancellationTokenSource? LiveApplyCancellation { get; private set; }
        public PairTarget? TargetAuthority { get; private set; }
        public PlayerRealizationPhase Phase { get; private set; } = PlayerRealizationPhase.Preparing;

        public CancellationToken BeginLiveApply()
        {
            if (Phase != PlayerRealizationPhase.Preparing)
            {
                throw new InvalidOperationException("The realization has already left preparation.");
            }

            LiveApplyCancellation = CancellationTokenSource.CreateLinkedTokenSource(PreparationCancellation.Token);
            Phase = PlayerRealizationPhase.Applying;
            return LiveApplyCancellation.Token;
        }

        public void ClaimTarget(PairTarget target)
        {
            TargetAuthority = target;
        }

        public void RevokeTarget()
        {
            TargetAuthority = null;
        }

        public void Dispose()
        {
            LiveApplyCancellation?.Dispose();
            PreparationCancellation.Dispose();
        }
    }

    private sealed class PairPlayerRealizationResult
    {
        /// <summary>
        /// A snapshot containing the character data that was successfully prepared.
        /// That includes which files were downloaded, for example.
        /// </summary>
        public CharacterSyncSnapshot? PreparedSnapshot { get; set; }

        /// <summary>Which types were applied successfully</summary>
        public PairChangeType AppliedTypes { get; set; }

        /// <summary>Which types have been deferred for later (example: missing optional plugin)</summary>
        public PairChangeType DeferredTypes { get; set; }

        /// <summary>Which types should be retried immediately (example: a first download failure)</summary>
        public PairChangeType RetryNowTypes { get; set; }

        /// <summary>Which types should be retried later (example: consecutive download failures)</summary>
        public PairChangeType RetryAfterTypes { get; set; }

        /// <summary>
        /// Which types require some external event to actually make forward progress.
        /// The easiest example is receiving data for a pair that isn't visible on screen.
        /// The data is not useful until the pair becomes visible.
        /// </summary>
        public PairChangeType WaitForWakeTypes { get; set; }

        /// <summary>Which target (for example, a player) data was applied to</summary>
        public PairTarget? AppliedTarget { get; set; }

        /// <summary>Optimization work that remains to be done after apply.</summary>
        public PairPostApplyOptimizationWork? PostApplyOptimization { get; set; }

        public void Merge(PairPlayerApplySettlement settlement)
        {
            AppliedTypes |= settlement.AppliedTypes;
            DeferredTypes |= settlement.DeferredTypes;
            RetryAfterTypes |= settlement.RetryTypes;
        }
    }

    private readonly record struct PairPostApplyOptimizationWork(
        CharacterSyncSnapshot AppliedSnapshot,
        PairPostApplyOptimization FollowUp);

    /// <summary>
    /// Tracks desired player data, applied fields, pending work, retries, and the current realization attempt.
    /// </summary>
    private sealed class PairPlayerReconciler
    {
        private readonly record struct PendingField(DateTimeOffset? NotBefore, bool ForceReplay)
        {
            public bool IsDue(DateTimeOffset now)
            {
                return NotBefore is { } deadline && deadline <= now;
            }
        }

        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

        private readonly PairHandler _host;
        private readonly PairPlayerApplyState _appliedState;
        private readonly PairPlayerRealizationRunner _runner;
        private readonly Lock _gate = new();

        private readonly Channel<byte> _signals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        private readonly Dictionary<PairChangeType, PendingField> _pending = [];

        private PairEffectiveDesiredState? _desired;
        private ActivePlayerRealization? _active;

        public PairPlayerReconciler(PairHandler host)
        {
            _host = host;
            _appliedState = new PairPlayerApplyState(host._characterSyncAlgebra);
            _runner = new PairPlayerRealizationRunner(host, this);
            Completion = Task.Run(RunWorkerAsync);
        }

        public bool IsApplying
        {
            get
            {
                lock (_gate)
                {
                    return _active is not null;
                }
            }
        }

        public Task Completion { get; }

        public DateTime? LastApplyAttemptAt => _runner.LastApplyAttemptAt;
        public DateTime? LastSuccessfulApplyAt => _runner.LastSuccessfulApplyAt;
        public int MissingCriticalMods => _runner.MissingCriticalMods;
        public int MissingNonCriticalMods => _runner.MissingNonCriticalMods;
        public int MissingForbiddenMods => _runner.MissingForbiddenMods;
        public int MissingInvalidMods => _runner.MissingInvalidMods;

        public void SetDesired(PairEffectiveDesiredState desired, bool forceReplay)
        {
            CancellationTokenSource? cancellation = null;
            lock (_gate)
            {
                _desired = desired;
                if (forceReplay)
                {
                    _appliedState.Invalidate(desired.PlayerTypes);
                }

                MergeReadyUnsafe(desired.PlayerTypes, forceReplay);

                if (_active is { } active && IsSuperseded(active.Plan, desired.Snapshot))
                {
                    MergeReadyUnsafe(active.Plan.ChangeSet.Player, active.Plan.ForceReplay);
                    cancellation = active.Phase == PlayerRealizationPhase.Applying ? active.LiveApplyCancellation :
                        PreparationInputsChanged(active.Plan, desired.Snapshot) ? active.PreparationCancellation : null;
                }
            }

            Cancel(cancellation);
            Signal();
        }

        public void Wake(PairChangeType types, bool forceReplay = false)
        {
            if (types == PairChangeType.None || _host.IsHandlerDisposing())
            {
                return;
            }

            lock (_gate)
            {
                if (forceReplay)
                {
                    _appliedState.Invalidate(types);
                }

                MergeReadyUnsafe(types, forceReplay);
            }

            Signal();
        }

        public void InvalidateAndWake(PairChangeType types)
        {
            if (types == PairChangeType.None || _host.IsHandlerDisposing())
            {
                return;
            }

            lock (_gate)
            {
                _appliedState.Invalidate(types);
                MergeReadyUnsafe(types, false);
            }

            Signal();
        }

        public void NotifyRuntimeMayApply()
        {
            Signal();
        }

        public void ClearAcknowledged()
        {
            lock (_gate)
            {
                _appliedState.ClearApplied();
                _active?.RevokeTarget();
            }
        }

        public void ClearAll()
        {
            ActivePlayerRealization? active;
            lock (_gate)
            {
                _desired = null;
                _pending.Clear();
                _appliedState.ClearApplied();
                active = _active;
            }

            Cancel(active?.PreparationCancellation);
            Signal();
        }

        public void CancelActive(string reason)
        {
            ActivePlayerRealization? active;
            lock (_gate)
            {
                active = _active;
            }

            if (active is null)
            {
                return;
            }

            _host.LogDownloadCancellation(reason);
            Cancel(active.PreparationCancellation);
        }

        public void CancelLiveApply()
        {
            CancellationTokenSource? cancellation;
            lock (_gate)
            {
                cancellation = _active?.LiveApplyCancellation;
            }

            Cancel(cancellation);
        }

        public bool TryBeginLiveApply(ActivePlayerRealization active, out CancellationToken token)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_active, active) || _desired is null || IsSuperseded(active.Plan, _desired.Snapshot))
                {
                    token = default;
                    return false;
                }

                token = active.BeginLiveApply();
                return true;
            }
        }

        public bool TryClaimTarget(ActivePlayerRealization active, PairTarget target)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_active, active) || active.Phase != PlayerRealizationPhase.Applying
                    || _desired is null || IsSuperseded(active.Plan, _desired.Snapshot))
                {
                    return false;
                }

                active.ClaimTarget(target);
                _appliedState.BeginApply(active.Plan.ChangeSet.Player);
                return true;
            }
        }

        public void ResetDiagnostics()
        {
            _runner.ResetDiagnostics();
        }

        private async Task RunWorkerAsync()
        {
            var token = _host._disposeCancellationTokenSource.Token;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (TryCreateAttempt(out var active, out var retryAt))
                    {
                        _host.NotifyPerformanceMetricsChanged();
                        PairPlayerRealizationResult result;
                        try
                        {
                            result = await _runner.RunAsync(active).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (active.PreparationCancellation.IsCancellationRequested)
                        {
                            result = new PairPlayerRealizationResult
                            {
                                WaitForWakeTypes = active.Plan.ChangeSet.Player
                            };
                        }
                        catch (Exception exception)
                        {
                            _host.Logger.LogError(exception, "Player realization worker failed for {handler}",
                                _host.GetLogIdentifier());
                            result = new PairPlayerRealizationResult
                            {
                                RetryAfterTypes = active.Plan.ChangeSet.Player
                            };
                        }

                        CompleteAttempt(active, result);
                        continue;
                    }

                    await WaitForSignalOrDeadlineAsync(retryAt, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private bool TryCreateAttempt(out ActivePlayerRealization active, out DateTimeOffset? retryAt)
        {
            active = null!;
            retryAt = null;

            lock (_gate)
            {
                if (_active is not null || _desired is null)
                {
                    return false;
                }

                var now = DateTimeOffset.UtcNow;
                PairChangeType due = PairChangeType.None;
                foreach (var (type, pending) in _pending)
                {
                    if (pending.IsDue(now))
                        due |= type;
                    else
                        retryAt = Earlier(retryAt, pending.NotBefore);
                }

                if (due == PairChangeType.None || !_host.CanStartPlayerReconciliation(out retryAt))
                    return false;

                var selectedTypes = PairChangeType.None;
                var forceReplay = false;
                var realizationSnapshot = _desired.Snapshot;
                var originalAssets = _host._pair.OriginalAssetOverrides;
                var optimizationReplay = due.Has(PairChangeType.ModdedPaths)
                    ? _appliedState.GetOptimizationReplay(realizationSnapshot, originalAssets) : null;
                foreach (var type in due.EnumerateInOrder())
                {
                    _pending.Remove(type, out var pending);
                    if (!_desired.PlayerTypes.Has(type))
                    {
                        continue;
                    }

                    bool replay = pending.ForceReplay || type == PairChangeType.ModdedPaths && optimizationReplay is not null;
                    if (_appliedState.ShouldAttempt(type, realizationSnapshot, replay))
                    {
                        selectedTypes |= type;
                        forceReplay |= replay;
                    }
                }

                if (selectedTypes == PairChangeType.None)
                {
                    Signal();
                    return false;
                }

                var applicationBase = Guid.NewGuid();
                var acknowledged = _appliedState.CaptureAcknowledged();
                bool includesMods = selectedTypes.Has(PairChangeType.ModdedPaths);
                var acknowledgedPatch = includesMods ? _host.ProjectBlockedPapForDiff(acknowledged.Patch) : acknowledged.Patch;
                var projectedDesired = includesMods ? _host.ProjectBlockedPapForDiff(realizationSnapshot) : realizationSnapshot;
                var changeSet = _host._applyChangeSetResolver.Resolve(acknowledgedPatch, projectedDesired, selectedTypes, forceReplay);
                if (!changeSet.HasChanges)
                {
                    _host._applyMetricsTracker.RecordDrop("dispatch planner returned empty plan", applicationBase);
                    Signal();
                    return false;
                }

                if (!includesMods)
                    optimizationReplay = null;

                var redrawPlan = PairRedrawPlan.Create(acknowledgedPatch, realizationSnapshot, changeSet,
                    acknowledged.UnsettledTypes, optimizationReplay?.Redraw ?? PairRedrawDecision.None);
                var plan = new PlayerRealizationPlan(applicationBase, forceReplay, realizationSnapshot, originalAssets,
                    changeSet, redrawPlan);
                active = new ActivePlayerRealization(plan, _host.CreateOperationCancellation())
                {
                    OptimizationReplay = optimizationReplay,
                };
                _appliedState.BeginAttempt();
                _active = active;
                return true;
            }
        }

        private void CompleteAttempt(ActivePlayerRealization active, PairPlayerRealizationResult result)
        {
            var plan = active.Plan;
            PairPostApplyOptimizationWork? postApplyOptimization = null;
            var recognized = false;
            lock (_gate)
            {
                if (ReferenceEquals(_active, active))
                {
                    recognized = true;
                    var selectedTypes = plan.ChangeSet.Player;
                    if (_desired is not null && !plan.UsesCurrentOriginalAssets(_host._pair.OriginalAssetOverrides))
                    {
                        _appliedState.Invalidate(PairChangeType.ModdedPaths);
                        MergeReadyUnsafe(PairChangeType.ModdedPaths | result.RetryAfterTypes, plan.ForceReplay);
                    }

                    var canAccept = _desired is not null && !HasDesiredDifference(plan, _desired.Snapshot);
                    if (canAccept)
                    {
                        if (result.AppliedTypes != PairChangeType.None && result.PreparedSnapshot is null)
                        {
                            _host.Logger.LogError(
                                "Player realization reported applied fields without a prepared snapshot for {handler}",
                                _host.GetLogIdentifier());
                            result.RetryAfterTypes |= result.AppliedTypes;
                            result.AppliedTypes = PairChangeType.None;
                            result.PostApplyOptimization = null;
                        }

                        if (result.AppliedTypes != PairChangeType.None &&
                            (result.AppliedTarget is not { } appliedTarget || active.TargetAuthority != appliedTarget))
                        {
                            result.RetryNowTypes |= result.AppliedTypes;
                            result.AppliedTypes = PairChangeType.None;
                            result.PostApplyOptimization = null;
                        }

                        var invalidatedTypes = _appliedState.InvalidatedTypes & selectedTypes;
                        result.AppliedTypes &= ~invalidatedTypes;
                        result.DeferredTypes &= ~invalidatedTypes;
                        result.RetryNowTypes |= invalidatedTypes;
                        if (invalidatedTypes.Has(PairChangeType.ModdedPaths))
                            result.PostApplyOptimization = null;
                        var classifiedTypes = result.AppliedTypes |
                                              result.DeferredTypes |
                                              result.RetryNowTypes |
                                              result.RetryAfterTypes |
                                              result.WaitForWakeTypes;
                        result.RetryAfterTypes |= selectedTypes & ~classifiedTypes;

                        var retryOrWakeTypes = result.RetryNowTypes | result.RetryAfterTypes | result.WaitForWakeTypes;
                        foreach (var type in result.DeferredTypes.EnumerateInOrder())
                        {
                            _appliedState.Defer(type, plan.DesiredSnapshot);
                        }

                        _appliedState.ForgetDeferred(retryOrWakeTypes & ~result.AppliedTypes);
                        if (result.AppliedTypes != PairChangeType.None)
                        {
                            _appliedState.ApplySuccessfulFields(result.PreparedSnapshot!, result.AppliedTypes);
                            if (result.AppliedTypes.Has(PairChangeType.ModdedPaths))
                            {
                                _appliedState.CompleteOptimizationReplay(active.OptimizationReplay);
                                postApplyOptimization = result.PostApplyOptimization;
                            }
                        }

                        MergeReadyUnsafe(result.RetryNowTypes, plan.ForceReplay);
                        MergeRetryUnsafe(result.RetryAfterTypes, plan.ForceReplay,
                            DateTimeOffset.UtcNow + RetryDelay);
                        MergeWaitForWakeUnsafe(result.WaitForWakeTypes, plan.ForceReplay);
                    }

                    _active = null;
                }
            }

            active.Dispose();
            if (!recognized)
            {
                return;
            }

            _host.NotifyPerformanceMetricsChanged();
            if (postApplyOptimization is { } work)
            {
                _ = WaitForOptimizationAndReapplyAsync(work, plan,
                    _host._disposeCancellationTokenSource.Token);
            }

            Signal();
        }

        private void MergeReadyUnsafe(PairChangeType types, bool forceReplay)
        {
            MergePendingUnsafe(types, new PendingField(DateTimeOffset.MinValue, forceReplay));
        }

        private void MergeRetryUnsafe(PairChangeType types, bool forceReplay, DateTimeOffset retryAt)
        {
            MergePendingUnsafe(types, new PendingField(retryAt, forceReplay));
        }

        private void MergeWaitForWakeUnsafe(PairChangeType types, bool forceReplay)
        {
            MergePendingUnsafe(types, new PendingField(null, forceReplay));
        }

        private void MergePendingUnsafe(PairChangeType types, PendingField incoming)
        {
            foreach (var type in types.EnumerateInOrder())
            {
                _pending[type] = _pending.TryGetValue(type, out var current) ? Merge(current, incoming) : incoming;
            }
        }

        private static PendingField Merge(PendingField current, PendingField incoming)
        {
            return new PendingField(Earlier(current.NotBefore, incoming.NotBefore),
                current.ForceReplay || incoming.ForceReplay);
        }

        private static DateTimeOffset? Earlier(DateTimeOffset? left, DateTimeOffset? right)
        {
            if (left is null)
            {
                return right;
            }

            if (right is null)
            {
                return left;
            }

            return left <= right ? left : right;
        }

        private bool IsSuperseded(PlayerRealizationPlan plan, CharacterSyncSnapshot latestDesired)
            => !plan.UsesCurrentOriginalAssets(_host._pair.OriginalAssetOverrides) || HasDesiredDifference(plan, latestDesired);

        private bool HasDesiredDifference(PlayerRealizationPlan plan, CharacterSyncSnapshot latestDesired)
        {
            return _host._characterSyncAlgebra.HasPlayerRealizationDifference(plan.DesiredSnapshot, latestDesired,
                GetRealizationDependencies(plan.ChangeSet));
        }

        private bool PreparationInputsChanged(PlayerRealizationPlan plan, CharacterSyncSnapshot latestDesired)
        {
            if (!plan.UsesCurrentOriginalAssets(_host._pair.OriginalAssetOverrides))
                return true;

            var dependencies = GetRealizationDependencies(plan.ChangeSet);
            var modFilesChanged = dependencies.Has(PairChangeType.ModdedPaths) &&
                                  _host._characterSyncAlgebra.HasPlayerRealizationDifference(plan.DesiredSnapshot,
                                      latestDesired, PairChangeType.ModdedPaths);
            var pulsarFilesChanged = dependencies.Has(PairChangeType.Pulsar) &&
                                     !HaveSamePulsarFiles(plan.DesiredSnapshot, latestDesired);
            return modFilesChanged || pulsarFilesChanged;
        }

        private static bool HaveSamePulsarFiles(CharacterSyncSnapshot attempted, CharacterSyncSnapshot latest)
        {
            var attemptedValue = attempted.GetString(PairChangeType.Pulsar, ObjectKind.Player);
            var latestValue = latest.GetString(PairChangeType.Pulsar, ObjectKind.Player);
            if (!PulsarIntegration.TryDecode(attemptedValue, out var attemptedData) ||
                !PulsarIntegration.TryDecode(latestValue, out var latestData))
            {
                return false;
            }

            return SameHash(attemptedData?.CurrentHash, latestData?.CurrentHash) &&
                   SameHash(PulsarIntegration.GetPrefetchHash(attemptedData),
                       PulsarIntegration.GetPrefetchHash(latestData));
        }

        private static bool SameHash(string? left, string? right)
        {
            return string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        private static PairChangeType GetRealizationDependencies(PairApplyChangeSet changeSet)
        {
            return changeSet.Player |
                   (changeSet.RequiresModdedPathUpdate
                       ? PairChangeType.ModdedPaths | PairChangeType.Manipulation
                       : PairChangeType.None);
        }

        private async Task WaitForSignalOrDeadlineAsync(DateTimeOffset? retryAt, CancellationToken token)
        {
            if (retryAt is null)
            {
                await _signals.Reader.ReadAsync(token).ConfigureAwait(false);
                return;
            }

            var delay = retryAt.Value - DateTimeOffset.UtcNow;
            if (delay <= TimeSpan.Zero)
            {
                return;
            }

            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var signal = _signals.Reader.ReadAsync(waitCancellation.Token).AsTask();
            var deadline = Task.Delay(delay, waitCancellation.Token);
            var completed = await Task.WhenAny(signal, deadline).ConfigureAwait(false);
            await waitCancellation.CancelAsync().ConfigureAwait(false);
            await completed.ConfigureAwait(false);
        }

        private void Signal()
        {
            _signals.Writer.TryWrite(0);
        }

        private static void Cancel(CancellationTokenSource? cancellation)
        {
            if (cancellation is null)
            {
                return;
            }

            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private async Task WaitForOptimizationAndReapplyAsync(PairPostApplyOptimizationWork work,
            PlayerRealizationPlan plan, CancellationToken token)
        {
            PairRedrawDecision redraw;
            try
            {
                var (texturesChanged, modelsChanged) = await _host._assetOptimizationScheduler
                    .WaitForChangesAsync(work.FollowUp.TextureWork, work.FollowUp.ModelWork, token)
                    .ConfigureAwait(false);
                redraw = PairPostApplyOptimization.GetReplayRedrawDecision(texturesChanged, modelsChanged);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _host.Logger.LogDebug(ex, "[BASE-{appBase}] Failed waiting for optimization completion for {handler}",
                    plan.ApplicationBase, _host.GetLogIdentifier());
                return;
            }

            if (redraw == PairRedrawDecision.None || token.IsCancellationRequested)
            {
                return;
            }

            lock (_gate)
            {
                if (token.IsCancellationRequested || _desired is not { } desired || !desired.PlayerTypes.Has(PairChangeType.ModdedPaths)
                    || !_appliedState.QueueOptimizationReplay(desired.Snapshot, _host._pair.OriginalAssetOverrides,
                        work.AppliedSnapshot, new(plan.DesiredSnapshot, plan.OriginalAssets, redraw)))
                    return;

                MergeReadyUnsafe(PairChangeType.ModdedPaths, forceReplay: false);
            }

            if (_host.Logger.IsEnabled(LogLevel.Trace))
                _host.Logger.LogTrace("[{applicationId}] Queued optimized asset reapply for {handler} (redraw={redraw})",
                    plan.ApplicationBase, _host.GetLogIdentifier(), redraw);
            Signal();
        }
    }
}
