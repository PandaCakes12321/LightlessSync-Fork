using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    /// <summary>
    /// The runner performs one realization attempt and returns its result.
    ///
    /// Realization is the whole enchilada: it attempts to take one desired character
    /// state snapshot and make it reality ("realizing" it). That includes resolving
    /// file replacements, downloading files, performing texture/model optimization,
    /// invoking the various sync plugin IPCs, managing the pair's Penumbra collection,
    /// performing any required redraws, and reporting which fields were applied,
    /// deferred, or require another attempt.
    ///
    /// See <see cref="PairPlayerRealizationResult"/> for the realization outcomes.
    ///
    /// An attempt is "superseded" when its desired state input no longer matches
    /// the reconciler's latest desired state (such as a new character update arriving).
    /// Being superseded doesn't mean every part of the attempt is interrupted.
    /// The active attempt has separate cancellation controls for preparation
    /// and apply. The reconciler decides which work, if any, should be canceled.
    ///
    /// A concrete example is an initial full snapshot followed by an Honorific update
    /// while files are downloading. The Honorific change supersedes the attempt, but
    /// does not invalidate its asset preparation, so the reconciler allows downloads
    /// and other preparation work to continue. Once preparation finishes, the runner
    /// asks the reconciler for permission to begin live apply. If the attempt remains
    /// superseded, the reconciler refuses and the runner stops without applying the
    /// stale snapshot.
    ///
    /// The reconciler also checks for superseded attempts when accepting the final
    /// result, so a stale result can't be acknowledged.
    /// </summary>
    private sealed class PairPlayerRealizationRunner(PairHandler host, PairPlayerReconciler reconciler)
    {
        public DateTime? LastApplyAttemptAt { get; private set; }

        public DateTime? LastSuccessfulApplyAt { get; private set; }

        public int MissingCriticalMods { get; private set; }

        public int MissingNonCriticalMods { get; private set; }

        public int MissingForbiddenMods { get; private set; }

        public int MissingInvalidMods { get; private set; }

        private readonly record struct PreparedPlayerState(
            CharacterSyncSnapshot Snapshot,
            Dictionary<(string GamePath, string? Hash), string> ModdedPaths,
            PairPostApplyOptimization PostApplyOptimization,
            PulsarPreparationResult PulsarPreparation,
            PlayerPerformanceMeasurement? PerformanceMeasurement);

        /// <summary>
        /// A method receiving this candidate as a parameter must confirm the candidate
        /// is still active/valid before doing anything with it.
        /// </summary>
        private readonly record struct PlayerApplyCandidate(GameObjectHandler Handler, CancellationToken Token);

        public async Task<PairPlayerRealizationResult> RunAsync(ActivePlayerRealization active)
        {
            var plan = active.Plan;
            var preparationToken = active.PreparationCancellation.Token;
            var applicationBase = plan.ApplicationBase;
            var selectedTypes = plan.ChangeSet.Player;
            var result = new PairPlayerRealizationResult();

            using var applyProfile = host._applyMetricsTracker.BeginProfile(applicationBase);
            var applyStarted = false;
            var redrawScopeStarted = false;
            CancellationTokenSource? papPrewarmCancellation = null;
            Task papPrewarmTask = Task.CompletedTask;
            try
            {
                LastApplyAttemptAt = DateTime.UtcNow;
                host.ClearFailureState();
                if (!await TryPrepareAttemptHostAsync(plan, result, preparationToken).ConfigureAwait(false))
                {
                    return result;
                }

                host.SetUploading(false);
                host._pairRedrawManager.BeginPlayerScope(selectedTypes);
                redrawScopeStarted = true;
                host._applyMetricsTracker.RecordDispatchStart(applicationBase, selectedTypes, plan.ForceReplay);
                ReportAttemptStarted(selectedTypes);

                if (!host._cleanupQuiescenceGate.TryEnter(out var cleanupAdmission))
                {
                    result.WaitForWakeTypes |= selectedTypes;
                    host._applyMetricsTracker.RecordCancellation("pair cleanup has closed apply admission",
                        applicationBase);
                    return result;
                }

                using var cleanupLease = cleanupAdmission;

                // Acquire a lease to prevent cache files included in this pair's desired files from being cleaned up
                // during realization.
                // This is one of the many causes of missing body parts, though it's a somewhat uncommon race condition.
                // Note: *this* lease only covers realization; PenumbraIntegration grabs its own lease while building
                // the Penumbra collection, which is retained for the lifetime of those files.
                await using var cacheLease = plan.ChangeSet.RequiresModdedPathUpdate
                    ? await host._penumbraIntegration.AcquireModFileLeaseAsync(plan.DesiredSnapshot, preparationToken)
                        .ConfigureAwait(false)
                    : null;

                var prepared = await PreparePlayerStateAsync(plan, result, preparationToken).ConfigureAwait(false);
                if (prepared is not { } preparedState)
                {
                    return result;
                }

                if (!reconciler.TryBeginLiveApply(active, out var liveApplyToken))
                {
                    result.RetryNowTypes |= selectedTypes;
                    host._applyMetricsTracker.RecordDrop("superseded before live apply", applicationBase);
                    return result;
                }

                preparationToken.ThrowIfCancellationRequested();
                if (CollectPapMetadataPaths(preparedState.ModdedPaths) is { } papPaths)
                {
                    papPrewarmCancellation = CancellationTokenSource.CreateLinkedTokenSource(liveApplyToken);
                    papPrewarmTask = PrewarmPapMetadataAsync(papPaths, papPrewarmCancellation.Token);
                }

                var candidate = await PreparePlayerApplyCandidateAsync(plan, result, liveApplyToken)
                    .ConfigureAwait(false);
                if (candidate is not { } playerCandidate)
                {
                    return result;
                }

                var applicationLease = await AcquireApplicationLeaseAsync(plan, result, playerCandidate.Token)
                    .ConfigureAwait(false);
                if (applicationLease is null)
                {
                    return result;
                }

                await using var applicationLeaseScope = applicationLease;
                playerCandidate.Token.ThrowIfCancellationRequested();

                if (!await ConfirmPlayerApplyCandidateAsync(plan, playerCandidate, result).ConfigureAwait(false))
                {
                    return result;
                }

                applyStarted = true;
                result.PreparedSnapshot = preparedState.Snapshot;
                await ApplyPreparedPlayerStateAsync(active, preparedState, playerCandidate, result, applicationLease)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (preparationToken.IsCancellationRequested)
            {
                result.WaitForWakeTypes |= selectedTypes;
                host._applyMetricsTracker.RecordCancellation("operation canceled", applicationBase);
            }
            catch (Exception ex)
            {
                result.RetryAfterTypes |= selectedTypes;
                host.Logger.LogError(ex, "[BASE-{appBase}] Download/apply failed for {handler}", applicationBase,
                    host.GetLogIdentifier());
                host.RecordFailure($"Download/apply failed: {ex.Message}", "Exception");
                host._applyMetricsTracker.RecordDrop("download or dispatch exception", applicationBase);
            }
            finally
            {
                if (papPrewarmCancellation != null)
                {
                    papPrewarmCancellation.Cancel();
                    await papPrewarmTask.ConfigureAwait(false);
                    papPrewarmCancellation.Dispose();
                }

                if (redrawScopeStarted && !applyStarted)
                {
                    host._pairRedrawManager.AbortPlayerScope();
                }
            }

            return result;
        }

        private async Task<bool> TryPrepareAttemptHostAsync(PlayerRealizationPlan plan,
            PairPlayerRealizationResult result, CancellationToken preparationToken)
        {
            var applicationBase = plan.ApplicationBase;
            var selectedTypes = plan.ChangeSet.Player;
            if (host.BlockIfBlacklisted("ApplyCharacterData", applicationBase))
            {
                result.WaitForWakeTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop("preconditions failed: blacklisted", applicationBase);
                return false;
            }

            // Preflight checks: check if in combat, instance, gpose, zoning, Penumbra/Glamourer available, etc.
            if (host.DeferForRuntimeState() is { } reason)
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop(reason, applicationBase);
                return false;
            }

            if (host.CurrentGameObjectHandler is not null && host.PlayerCharacter != IntPtr.Zero)
            {
                return true;
            }

            var constructedFromTracking = !host._actorObjectService.HooksActive &&
                                          await host._dalamudUtil
                                              .RunOnFrameworkAsync(host.TryConstructHandlerFromTracking,
                                                  preparationToken)
                                              .ConfigureAwait(false);
            if (constructedFromTracking)
            {
                return true;
            }

            host._applyMetricsTracker.RecordDrop(host.HandleUnavailableHandlerApply(), applicationBase);
            result.WaitForWakeTypes |= selectedTypes;
            return false;
        }

        private void ReportAttemptStarted(PairChangeType selectedTypes)
        {
            host.Mediator.Publish(new EventMessage(new Event(host.PlayerName, host._pair.UserData, nameof(PairHandler),
                EventSeverity.Informational, "Applying Character Data")));
            if (selectedTypes != PairChangeType.None)
            {
                host._pluginWarningNotificationManager.NotifyForMissingPlugins(host._pair.UserData, host.PlayerName!,
                    selectedTypes);
            }
        }

        private async Task<PreparedPlayerState?> PreparePlayerStateAsync(PlayerRealizationPlan plan,
            PairPlayerRealizationResult result, CancellationToken preparationToken)
        {
            var applicationBase = plan.ApplicationBase;
            var selectedTypes = plan.ChangeSet.Player;
            PairAssetPreparationOutcome preparationOutcome;
            using (host._applyMetricsTracker.BeginStage(PairApplyMetricStage.Download))
            {
                var heightOutcome = await host._playerPerformanceService
                    .CheckHeightUsageThresholdsAsync(host, plan.DesiredSnapshot, preparationToken)
                    .ConfigureAwait(false);
                if (heightOutcome != HeightThresholdCheckOutcome.Allowed)
                {
                    result.WaitForWakeTypes |= selectedTypes;
                    if (heightOutcome == HeightThresholdCheckOutcome.Blocked)
                    {
                        host.RecordFailure("Auto pause triggered by height threshold", "HeightThreshold");
                        host._applyMetricsTracker.RecordDrop("height threshold blocked preparation", applicationBase);
                    }
                    return null;
                }

                preparationOutcome = await host._modAssetPreparer
                    .PrepareAsync(plan, host.CurrentGameObjectHandler, preparationToken)
                    .ConfigureAwait(false);
            }

            if (preparationOutcome.Resolution is { } assetResolution)
            {
                UpdateMissingModCounts(assetResolution);
            }

            if (preparationOutcome is PairAssetsBlocked blocked)
            {
                host.RecordFailure(blocked.Failure.Reason, blocked.Failure.Kind.ToString());
                if (blocked.Failure.Kind == PairAssetPreparationFailureKind.AssetResolutionPending)
                {
                    result.RetryAfterTypes |= selectedTypes;
                }
                else
                {
                    result.WaitForWakeTypes |= selectedTypes;
                }

                host._applyMetricsTracker.RecordDrop($"asset preparation blocked ({blocked.Failure.Kind})",
                    applicationBase);
                return null;
            }

            var preparedAssets = preparationOutcome as PairAssetsReady ??
                                 throw new InvalidOperationException(
                                     $"Unsupported asset preparation outcome: {preparationOutcome.GetType().Name}");
            var preparedSnapshot = preparedAssets.PreparedSnapshot;
            var pulsarPreparation = await PreparePulsarAsync(plan, preparationToken).ConfigureAwait(false);
            if (selectedTypes.Has(PairChangeType.Pulsar) && !pulsarPreparation.IsReady)
            {
                if (pulsarPreparation.ShouldRetry)
                {
                    result.RetryAfterTypes |= PairChangeType.Pulsar;
                    host._applyMetricsTracker.RecordDrop("required Pulsar file unavailable", applicationBase);
                    return null;
                }

                preparedSnapshot = ProjectUnavailablePulsar(preparedSnapshot);
            }

            return new PreparedPlayerState(preparedSnapshot, preparedAssets.ModdedPaths,
                preparedAssets.PostApplyOptimization, pulsarPreparation, preparedAssets.PerformanceMeasurement);
        }

        private async ValueTask<PulsarPreparationResult> PreparePulsarAsync(PlayerRealizationPlan plan,
            CancellationToken preparationToken)
        {
            var selectedTypes = plan.ChangeSet.Player;
            if (!selectedTypes.Has(PairChangeType.Pulsar))
            {
                return new PulsarPreparationResult(null);
            }

            if (!PulsarIntegration.TryDecode(plan.DesiredSnapshot.GetString(PairChangeType.Pulsar, ObjectKind.Player),
                    out var desiredPulsar))
            {
                return new PulsarPreparationResult(null, FileTransferStatus.Invalid);
            }

            return await host._pulsarIntegration
                .PrepareInboundPlayerAsync(desiredPulsar, host.GetRuntimeOwnerKey(),
                    host.GetDownloadPriority(host._lightlessConfigService.Current.PrioritizeDirectAndPreferredPairDownloads),
                    preparationToken)
                .ConfigureAwait(false);
        }

        private async Task<PlayerApplyCandidate?> PreparePlayerApplyCandidateAsync(PlayerRealizationPlan plan,
            PairPlayerRealizationResult result, CancellationToken liveApplyToken)
        {
            var applicationBase = plan.ApplicationBase;
            var selectedTypes = plan.ChangeSet.Player;
            if (!host.IsVisiblePlayerRuntimeOpen())
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop("runtime unavailable after preparation", applicationBase);
                return null;
            }

            if (host.DeferForRuntimeState() is { } reason)
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop(reason, applicationBase);
                return null;
            }

            if (liveApplyToken.IsCancellationRequested)
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordCancellation("live apply canceled before target mutation",
                    applicationBase);
                return null;
            }

            var handlerForApply = host.CurrentGameObjectHandler;
            if (!host.IsCurrentPlayerHandler(handlerForApply))
            {
                host.RecordFailure("Handler not available for application", "HandlerUnavailable");
                result.WaitForWakeTypes |= selectedTypes;
                host._applyMetricsTracker.RecordDrop("handler unavailable", applicationBase);
                return null;
            }

            bool targetPrepared;
            try
            {
                using var timing = OperationTimingProfile.MeasureCurrent("apply.target_ready");
                targetPrepared = await TryPrepareApplyTargetAsync(handlerForApply, liveApplyToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (liveApplyToken.IsCancellationRequested)
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordCancellation("live apply canceled while waiting for target readiness",
                    applicationBase);
                return null;
            }

            if (targetPrepared)
            {
                return new PlayerApplyCandidate(handlerForApply, liveApplyToken);
            }

            if (liveApplyToken.IsCancellationRequested)
            {
                result.RetryNowTypes |= selectedTypes;
            }
            else
            {
                result.RetryAfterTypes |= selectedTypes;
            }

            host._applyMetricsTracker.RecordDrop("target preparation failed", applicationBase);
            return null;
        }

        private async ValueTask<IPairProcessingLease?> AcquireApplicationLeaseAsync(PlayerRealizationPlan plan,
            PairPlayerRealizationResult result, CancellationToken liveApplyToken)
        {
            try
            {
                using var timing = OperationTimingProfile.MeasureCurrent("apply.wait_pair_slot");
                return await host._pairProcessingLimiter.AcquireApplicationAsync(liveApplyToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (liveApplyToken.IsCancellationRequested)
            {
                result.RetryNowTypes |= plan.ChangeSet.Player;
                host._applyMetricsTracker.RecordCancellation("live apply canceled while waiting for pair slot",
                    plan.ApplicationBase);
                return null;
            }
        }

        private async Task<bool> ConfirmPlayerApplyCandidateAsync(PlayerRealizationPlan plan,
            PlayerApplyCandidate candidate, PairPlayerRealizationResult result)
        {
            var selectedTypes = plan.ChangeSet.Player;
            bool targetStillReady;
            try
            {
                targetStillReady = host.IsCurrentPlayerHandler(candidate.Handler) &&
                                   await IsApplyTargetStillReadyAsync(candidate.Handler, candidate.Token)
                                       .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (candidate.Token.IsCancellationRequested)
            {
                result.RetryNowTypes |= selectedTypes;
                host._applyMetricsTracker.RecordCancellation("live apply canceled during final target readiness check",
                    plan.ApplicationBase);
                return false;
            }

            if (targetStillReady)
            {
                return true;
            }

            host.RecordFailure("Player target changed or resumed drawing before application", "TargetReadinessChanged");
            result.RetryAfterTypes |= selectedTypes;
            host._applyMetricsTracker.RecordDrop("target readiness changed after pair slot admission",
                plan.ApplicationBase);
            return false;
        }

        private static Dictionary<string, string>? CollectPapMetadataPaths(
            IReadOnlyDictionary<(string GamePath, string? Hash), string> moddedPaths)
        {
            Dictionary<string, string>? papPathsByHash = null;
            foreach (var ((gamePath, hash), resolvedPath) in moddedPaths)
            {
                if (string.IsNullOrWhiteSpace(hash) ||
                    string.IsNullOrWhiteSpace(resolvedPath) ||
                    !AssetPathClassifier.IsPapPath(gamePath) || papPathsByHash?.ContainsKey(hash) == true ||
                    !File.Exists(resolvedPath))
                {
                    continue;
                }

                papPathsByHash ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                papPathsByHash.Add(hash, resolvedPath);
            }

            return papPathsByHash;
        }

        private async Task PrewarmPapMetadataAsync(IReadOnlyDictionary<string, string> papPathsByHash,
            CancellationToken token)
        {
            await Task.Yield();

            foreach (var (hash, papPath) in papPathsByHash)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    await host._papAnimationService.GetOrParsePapMetadataAsync(hash, papPath, token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    host.Logger.LogDebug(ex, "Best effort PAP metadata prewarm failed for {hash} at {path}", hash,
                        papPath);
                }
            }
        }

        private static CharacterSyncSnapshot ProjectUnavailablePulsar(CharacterSyncSnapshot preparedSnapshot)
        {
            var builder = new CharacterSyncBuilder(preparedSnapshot);
            builder.SetString(PairChangeType.Pulsar, ObjectKind.Player, string.Empty);
            return builder.Build();
        }

        private async Task ApplyPreparedPlayerStateAsync(ActivePlayerRealization active, PreparedPlayerState prepared,
            PlayerApplyCandidate candidate, PairPlayerRealizationResult realizationResult,
            IPairProcessingLease applicationLease)
        {
            var token = candidate.Token;
            var plan = active.Plan;
            var applicationBase = plan.ApplicationBase;
            var selectedPlayerTypes = plan.ChangeSet.Player;
            List<PairIntegrationApplyStepReport> outcomes = [];
            var applyCompletedSuccessfully = false;
            var lifecycleGateAcquired = false;
            PairApplyTargetContext? targetContext = null;

            try
            {
                await host._integrationLifecycleGate.WaitAsync(token).ConfigureAwait(false);
                lifecycleGateAcquired = true;

                if (!TryCreatePlayerApplyTargetContext(active, prepared.Snapshot, candidate, outcomes, out targetContext))
                {
                    return;
                }

                host._pairRedrawManager.QueuePlannedRedraws(plan.RedrawPlan);

                if (plan.ChangeSet.RequiresModdedPathUpdate &&
                    !await ApplyPenumbraStageAsync(plan, prepared, targetContext!, selectedPlayerTypes, outcomes)
                        .ConfigureAwait(false))
                {
                    return;
                }

                var customizationTypes = selectedPlayerTypes & ~PairChangeType.ModdedPaths;
                if (customizationTypes != PairChangeType.None &&
                    !await ApplyCustomizationStageAsync(plan, prepared.PulsarPreparation,
                            targetContext!, customizationTypes, outcomes)
                        .ConfigureAwait(false))
                {
                    return;
                }

                applyCompletedSuccessfully = true;
            }
            catch (OperationCanceledException)
            {
                AddUnresolvedOutcome(selectedPlayerTypes, outcomes, "Application was canceled before convergence");
                host._applyMetricsTracker.RecordCancellation("application canceled", applicationBase);
            }
            catch (Exception ex)
            {
                host.Logger.LogWarning(ex, "[{applicationId}] Cancelled", applicationBase);
                AddUnresolvedOutcome(selectedPlayerTypes, outcomes, $"Application failed: {ex.Message}");
                host.RecordFailure($"Application failed: {ex.Message}", "Exception");
                host._applyMetricsTracker.RecordDrop("application exception", applicationBase);
            }
            finally
            {
                try
                {
                    applicationLease.BeginSettlement();
                    await CompletePlayerApplyAsync(plan, prepared, candidate, targetContext, outcomes,
                            applyCompletedSuccessfully, realizationResult)
                        .ConfigureAwait(false);
                }
                finally
                {
                    if (lifecycleGateAcquired)
                    {
                        host._integrationLifecycleGate.Release();
                    }
                }
            }
        }

        private bool TryCreatePlayerApplyTargetContext(ActivePlayerRealization active, CharacterSyncSnapshot preparedSnapshot,
            PlayerApplyCandidate candidate, List<PairIntegrationApplyStepReport> outcomes, out PairApplyTargetContext? targetContext)
        {
            var plan = active.Plan;
            var selectedPlayerTypes = plan.ChangeSet.Player;
            var handlerForApply = candidate.Handler;
            targetContext = null;
            if (selectedPlayerTypes == PairChangeType.None)
            {
                return true;
            }

            if (!host.TryCaptureCurrentPlayerRealization(handlerForApply, out var target) ||
                !reconciler.TryClaimTarget(active, target) ||
                !host.IsCurrentPlayerRealizationTarget(target))
            {
                AddApplyOutcome(outcomes, selectedPlayerTypes,
                    IntegrationApplyResult.Retry("Player target changed before integration apply"));
                host._applyMetricsTracker.RecordDrop("player target changed before integration apply",
                    plan.ApplicationBase);
                return false;
            }

            targetContext = new PairApplyTargetContext(plan.ApplicationBase, preparedSnapshot, selectedPlayerTypes,
                target, candidate.Token, host, host._effectReceipts,
                string.IsNullOrWhiteSpace(handlerForApply.Name) ? host.PlayerName : handlerForApply.Name,
                host._penumbraSession)
            {
                CanWriteModPaths = plan.ChangeSet.RequiresModdedPathUpdate
                    ? () => plan.UsesCurrentOriginalAssets(host._pair.OriginalAssetOverrides)
                    : null,
            };
            return true;
        }

        /// <summary>
        /// Penumbra must precede customization: a Glamourer race swap performed
        /// against the old collection can briefly select a vanilla skeleton.
        /// </summary>
        private async Task<bool> ApplyPenumbraStageAsync(PlayerRealizationPlan plan, PreparedPlayerState prepared,
            PairApplyTargetContext targetContext, PairChangeType selectedPlayerTypes,
            List<PairIntegrationApplyStepReport> outcomes)
        {
            IntegrationApplyResult penumbraResult;
            using (host._applyMetricsTracker.BeginStage(PairApplyMetricStage.Penumbra))
            {
                penumbraResult = await host._penumbraIntegration
                    .ApplyModStateAsync(targetContext, prepared.ModdedPaths, host._animationPolicy, host.GetRuntimeOwnerKey())
                    .ConfigureAwait(false);
            }

            AddApplyOutcome(outcomes, PairChangeType.ModdedPaths, penumbraResult);
            if (penumbraResult.AllowsCharacterCommit)
            {
                var usedPaths = new HashSet<string>(CachePathUtils.LocalPathComparer);
                foreach (string path in prepared.ModdedPaths.Values)
                {
                    if (usedPaths.Add(path))
                        host._fileCacheManager.TouchManagedCachePath(path);
                }
                return true;
            }

            var blockedTypes = selectedPlayerTypes & ~PairChangeType.ModdedPaths;
            if (blockedTypes != PairChangeType.None)
            {
                AddApplyOutcome(outcomes, blockedTypes,
                    IntegrationApplyResult.Retry("Customization was blocked by Penumbra apply failure"));
            }

            host._applyMetricsTracker.RecordDrop("penumbra stage stopped apply", plan.ApplicationBase);
            return false;
        }

        private async Task<bool> ApplyCustomizationStageAsync(PlayerRealizationPlan plan,
            PulsarPreparationResult pulsarPreparation,
            PairApplyTargetContext targetContext, PairChangeType customizationTypes,
            List<PairIntegrationApplyStepReport> outcomes)
        {
            PairIntegrationApplyReport? customizationOutcome;
            using (host._applyMetricsTracker.BeginStage(PairApplyMetricStage.Customization))
            {
                customizationOutcome = await host
                    .ApplyPlayerCustomizationBatchAsync(targetContext, customizationTypes, pulsarPreparation)
                    .ConfigureAwait(false);
            }

            if (customizationOutcome is not { } outcome)
            {
                AddApplyOutcome(outcomes, customizationTypes,
                    IntegrationApplyResult.Retry("Player target changed during customization"));
                host._applyMetricsTracker.RecordDrop("customization apply failed", plan.ApplicationBase);
                return false;
            }

            var reportedTypes = PairChangeType.None;
            foreach (var step in outcome.Steps)
            {
                AddApplyOutcome(outcomes, step.Types, step.Result);
                reportedTypes |= step.Types;
            }

            var blockedTypes = customizationTypes & ~reportedTypes;
            if (blockedTypes != PairChangeType.None)
            {
                AddApplyOutcome(outcomes, blockedTypes,
                    IntegrationApplyResult.Retry("Customization field was blocked by an earlier pipeline step"));
            }

            return true;
        }

        private void AddUnresolvedOutcome(PairChangeType unresolvedTypes, List<PairIntegrationApplyStepReport> outcomes,
            string reason)
        {
            foreach (var step in outcomes)
                unresolvedTypes &= ~step.Types;
            if (unresolvedTypes != PairChangeType.None)
            {
                AddApplyOutcome(outcomes, unresolvedTypes, IntegrationApplyResult.Retry(reason));
            }
        }

        private void AddApplyOutcome(List<PairIntegrationApplyStepReport> outcomes, PairChangeType types,
            IntegrationApplyResult result)
        {
            outcomes.Add(new PairIntegrationApplyStepReport(types, result));
            if (result.InvalidatedTypes != PairChangeType.None)
            {
                host._playerReconciler.InvalidateAndWake(result.InvalidatedTypes);
            }
            if (result.Disposition == IntegrationApplyDisposition.Applied)
            {
                host._pairRedrawManager.QueueIntegrationRedraw(types, result.RedrawIntent);
            }
        }

        private async Task CompletePlayerApplyAsync(PlayerRealizationPlan plan, PreparedPlayerState prepared,
            PlayerApplyCandidate candidate, PairApplyTargetContext? targetContext,
            IReadOnlyList<PairIntegrationApplyStepReport> outcomes, bool applyCompletedSuccessfully,
            PairPlayerRealizationResult realizationResult)
        {
            var pendingSettlement = PairPlayerApplySettlement.Prepare(plan, outcomes);
            var redrawSucceeded = false;
            if (applyCompletedSuccessfully)
            {
                redrawSucceeded = await CompletePlayerRedrawAsync(plan, candidate, targetContext, pendingSettlement.AppliedRedrawTypes)
                    .ConfigureAwait(false);
            }
            else
            {
                host._pairRedrawManager.AbortPlayerScope();
            }

            try
            {
                var settlement = pendingSettlement.Complete(redrawSucceeded);
                realizationResult.Merge(settlement);
                if (settlement.AppliedTypes != PairChangeType.None)
                {
                    realizationResult.AppliedTarget = targetContext?.Target;
                }

                if (!redrawSucceeded)
                {
                    return;
                }

                // Stash the snapshot builder for lazy building when the explorer is opened.
                host._pendingSnapshotBuilder = host._animationPolicy.LastSnapshotBuilder;
                host.LastAnimationValidationSnapshot = null;
                if (settlement.AppliedTypes == PairChangeType.None)
                {
                    return;
                }

                CommitApplySuccess(prepared.Snapshot, prepared.PerformanceMeasurement);
                if (host.Logger.IsEnabled(LogLevel.Debug))
                    host.Logger.LogDebug("[{applicationId}] Applied {changes} for {handler}",
                        plan.ApplicationBase, settlement.AppliedTypes, host.GetLogIdentifier());
                if (prepared.PostApplyOptimization.HasWork)
                {
                    realizationResult.PostApplyOptimization = new PairPostApplyOptimizationWork(prepared.Snapshot,
                        prepared.PostApplyOptimization);
                }
            }
            catch (Exception ex)
            {
                host.Logger.LogWarning(ex, "[{applicationId}] Apply completion failed for {handler}",
                    plan.ApplicationBase, host.GetLogIdentifier());
                host.RecordFailure("Apply completion failed", "ApplyCompletionFailed");
            }
        }

        private async Task<bool> CompletePlayerRedrawAsync(PlayerRealizationPlan plan, PlayerApplyCandidate candidate,
            PairApplyTargetContext? targetContext, PairChangeType appliedTypes)
        {
            var token = candidate.Token;
            PairPenumbraSessionSnapshot? appliedPenumbraState = host._penumbraSession.Current;
            try
            {
                using var redrawProfile = host._applyMetricsTracker.BeginStage(PairApplyMetricStage.Redraw);
                var redrawDecision = await host._pairRedrawManager.CompletePlayerScopeAsync(candidate.Handler,
                        targetContext, host._ownedObjectSyncCoordinator, plan.ApplicationBase, appliedTypes, token)
                    .ConfigureAwait(false);
                if (redrawDecision == PairRedrawDecision.HardRedraw &&
                    targetContext is { } appliedContext && appliedPenumbraState is { } penumbraState)
                {
                    token.ThrowIfCancellationRequested();
                    if (!host.IsCurrentPlayerRealizationTarget(appliedContext.Target))
                        return false;

                    host._penumbraSession.TryCompleteApplyRedraw(penumbraState, appliedContext.Target);
                }

                if (targetContext is not null && (plan.ForceReplay || redrawDecision != PairRedrawDecision.None))
                    await TryReapplyRetainedLivePoseAsync(targetContext, token).ConfigureAwait(false);

                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                host._applyMetricsTracker.RecordCancellation("deferred redraw canceled", plan.ApplicationBase);
            }
            catch (Exception ex)
            {
                host.Logger.LogWarning(ex, "[{applicationId}] Deferred redraw failed for {handler}",
                    plan.ApplicationBase, host.GetLogIdentifier());
                host.RecordFailure("Deferred redraw failed", "DeferredRedrawFailed");
            }

            return false;
        }

        private async Task TryReapplyRetainedLivePoseAsync(PairApplyTargetContext targetContext, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var livePose = host._ipcManager.LivePose;
            if (!livePose.APIAvailable)
                return;

            try
            {
                var executed = await host._dalamudUtil.RunOnFrameworkAsync(
                        () => targetContext.ExecuteOnValidatedTarget(
                            target => livePose.ReapplyRetainedPoseOnFrameworkThread(target.ObjectIndex),
                            token, out _), token)
                    .ConfigureAwait(false);
                if (!executed)
                {
                    host.Logger.LogDebug("[{applicationId}] Skipped LivePose restore because the player target changed",
                        targetContext.ApplicationId);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                host.Logger.LogWarning(exception,
                    "[{applicationId}] Failed to restore retained LivePose state for {handler}",
                    targetContext.ApplicationId, host.GetLogIdentifier());
            }
        }

        private async Task<bool> TryPrepareApplyTargetAsync(GameObjectHandler handlerForApply, CancellationToken token)
        {
            if (!await host.WaitForPlayerReadyAsync(handlerForApply, token).ConfigureAwait(false))
            {
                host.RecordFailure("Actor not ready within timeout", "ActorReadyTimeout");
                return false;
            }

            token.ThrowIfCancellationRequested();
            return handlerForApply.Address != nint.Zero;
        }

        private async Task<bool> IsApplyTargetStillReadyAsync(GameObjectHandler handlerForApply, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (host._dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                return false;
            }

            var expectedAddress = handlerForApply.Address;
            var expectedObjectIndex = handlerForApply.ObjectIndex;
            if (expectedAddress == nint.Zero)
            {
                return false;
            }

            var runtime = await host._actorObjectService.TryGetObjectRuntimeStateAsync(expectedAddress, token)
                .ConfigureAwait(false);
            return runtime is { Success: true, State.IsReady: true } &&
                   runtime.State.Address == expectedAddress &&
                   runtime.State.ObjectIndex == expectedObjectIndex &&
                   handlerForApply.Address == expectedAddress &&
                   handlerForApply.ObjectIndex == expectedObjectIndex;
        }

        private void CommitApplySuccess(CharacterSyncSnapshot desiredSnapshot,
            PlayerPerformanceMeasurement? preparedMeasurement)
        {
            using var commitProfile = host._applyMetricsTracker.BeginStage(PairApplyMetricStage.Commit);
            ResetMissingModCounts();

            if (preparedMeasurement is not null || host.LastAppliedVram.ApproximateEffectiveVramBytes < 0)
            {
                if (preparedMeasurement is { } measurement)
                    host.LastAppliedVram = measurement;
                else
                    host._playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(host, desiredSnapshot, [], true);
                host.NotifyPerformanceMetricsChanged();
            }

            LastSuccessfulApplyAt = DateTime.UtcNow;
            host.RequestTriangleRefresh();
            host.ClearFailureState();
        }

        public void ResetDiagnostics()
        {
            ResetMissingModCounts();
        }

        private void UpdateMissingModCounts(PairAssetResolutionProgress result)
        {
            MissingCriticalMods = result.MissingCriticalMods;
            MissingNonCriticalMods = result.MissingNonCriticalMods;
            MissingForbiddenMods = result.MissingForbiddenMods;
            MissingInvalidMods = result.MissingInvalidMods;
        }

        private void ResetMissingModCounts()
        {
            MissingCriticalMods = 0;
            MissingNonCriticalMods = 0;
            MissingForbiddenMods = 0;
            MissingInvalidMods = 0;
        }

    }
}
