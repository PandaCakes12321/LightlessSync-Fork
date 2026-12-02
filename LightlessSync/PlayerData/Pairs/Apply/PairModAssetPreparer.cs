using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.TextureCompression;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>Creates asset preparation bound to one pair's runtime lifetime.</summary>
    internal sealed class PairModAssetPreparerFactory(
        LightlessMediator mediator,
        FileDownloadManager downloads,
        FileCacheManager cache,
        PairAssetResolver resolver,
        PlayerPerformanceService performance,
        PairAssetOptimizationScheduler optimization,
        PlayerPerformanceConfigService performanceConfig,
        LightlessConfigService config,
        TextureDownscaleService textures,
        PairProcessingLimiter processing)
    {
        public PairModAssetPreparer Create(ILogger logger, IPairPerformanceSubject subject, CancellationToken lifetime)
        {
            return new PairModAssetPreparer(logger, mediator, downloads, cache, resolver, performance, optimization,
                performanceConfig, config, textures, processing, subject, lifetime);
        }
    }

    /// <summary>Resolves, downloads, and optimizes one pair's mod assets before apply.</summary>
    internal sealed class PairModAssetPreparer(
        ILogger logger,
        LightlessMediator mediator,
        FileDownloadManager downloadManager,
        FileCacheManager fileCacheManager,
        PairAssetResolver assetResolver,
        PlayerPerformanceService playerPerformanceService,
        PairAssetOptimizationScheduler assetOptimizationScheduler,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        LightlessConfigService lightlessConfigService,
        TextureDownscaleService textureDownscaleService,
        PairProcessingLimiter pairProcessingLimiter,
        IPairPerformanceSubject performanceSubject,
        CancellationToken pairLifetimeToken)
    {
        public async Task<PairAssetPreparationOutcome> PrepareAsync(PlayerRealizationPlan plan,
            GameObjectHandler? handler, CancellationToken cancellationToken)
        {
            var applicationBase = plan.ApplicationBase;
            PairAssetResolutionProgress? latestResolution = null;

            PairAssetsBlocked Block(PairAssetPreparationFailureKind kind, string reason)
            {
                LogResolution(null, kind);
                return new PairAssetsBlocked(new PairAssetPreparationFailure(kind, reason), latestResolution);
            }

            void LogResolution(int? resolvedPaths, PairAssetPreparationFailureKind? failure)
            {
                if (latestResolution is not { } resolution || !logger.IsEnabled(LogLevel.Debug))
                    return;

                logger.LogDebug(
                    "[{applicationId}] Asset resolution for {handler} (paths={paths}, missing={missing}, forbidden={forbidden}, invalid={invalid}, failure={failure})",
                    applicationBase, performanceSubject.GetPairLogIdentifier(), resolvedPaths, resolution.MissingFiles.Count,
                    resolution.MissingForbiddenMods, resolution.MissingInvalidMods, failure);
            }

            if (!plan.ChangeSet.RequiresModdedPathUpdate)
            {
                return new PairAssetsReady(plan.DesiredSnapshot, [], PairPostApplyOptimization.Empty);
            }

            var ownerKey = performanceSubject.GetRuntimeOwnerKey();
            var priority = performanceSubject.GetDownloadPriority(lightlessConfigService.Current.PrioritizeDirectAndPreferredPairDownloads);
            var optimizationPolicy = CaptureOptimizationPolicy();
            var originalAssets = plan.OriginalAssets;

            var resolutionSession = assetResolver.CreateResolutionSession(applicationBase, plan.DesiredSnapshot,
                originalAssets, optimizationPolicy.OptimizeTextures, performanceSubject.PreferXubc7Downloads);
            var cachedTransfers = new Dictionary<string, DownloadFileTransfer>(StringComparer.OrdinalIgnoreCase);
            List<FileReplacementData> pendingReplacements;
            var resolveAttempts = 0;
            var noProgressAttempts = 0;
            IAsyncDisposable? preparationLease = null;

            async ValueTask ReleasePreparationAsync()
            {
                if (preparationLease is not { } lease)
                    return;

                preparationLease = null;
                await lease.DisposeAsync().ConfigureAwait(false);
            }

            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DownloadStateSignal.Observation? downloadState = preparationLease is null
                        ? null : downloadManager.ObserveDownloadState(ownerKey);
                    using (OperationTimingProfile.MeasureCurrent("download.resolve"))
                    {
                        latestResolution = await assetResolver.RealizePendingAsync(resolutionSession, cancellationToken)
                            .ConfigureAwait(false);
                        pendingReplacements = latestResolution.Value.MissingFiles;
                    }

                    if (pendingReplacements.Count == 0 || resolveAttempts >= 10)
                    {
                        break;
                    }

                    if (!downloadManager.IsReady)
                    {
                        return Block(PairAssetPreparationFailureKind.FileTransferNotInitialized,
                            "File transfer not initialized");
                    }

                    if (handler is not { Address: not 0 } downloadHandler)
                    {
                        return Block(PairAssetPreparationFailureKind.HandlerUnavailable, "Handler not available for download");
                    }

                    if (preparationLease is null)
                    {
                        using (OperationTimingProfile.MeasureCurrent("download.wait_pair_slot"))
                        {
                            preparationLease = await pairProcessingLimiter
                                .AcquirePreparationAsync(pendingReplacements.Count, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        continue;
                    }

                    DownloadPreparationResult preparation;
                    using (OperationTimingProfile.MeasureCurrent("download.prepare"))
                    {
                        preparation = await downloadManager
                            .PrepareDownloadsAsync(downloadHandler, pendingReplacements, cachedTransfers, cancellationToken, ownerKey,
                                optimizationPolicy.OptimizeTextures, hash => resolutionSession.Groups[hash].RequiresOriginal,
                                resolutionSession.PreferXubc7, downloadState)
                            .ConfigureAwait(false);
                    }

                    foreach (var transfer in preparation.DiscoveredTransfers)
                    {
                        if (!string.IsNullOrWhiteSpace(transfer.Hash))
                        {
                            cachedTransfers[transfer.Hash] = transfer;
                            if (transfer.CanBeTransferred && transfer.TotalRaw > 0)
                                fileCacheManager.UpdateSizeInfo(transfer.Hash, original: transfer.TotalRaw);
                        }
                    }

                    if (preparation.Disposition == DownloadPreparationDisposition.ExecuteTransfers
                        && await assetResolver.TryFindCachedSourcesAsync(resolutionSession, preparation, cancellationToken).ConfigureAwait(false))
                        continue;

                    if (preparation.Disposition == DownloadPreparationDisposition.WaitForStateChange)
                    {
                        await ReleasePreparationAsync().ConfigureAwait(false);
                        var timeout = ResolveWaitTimeout(preparation.WaitReason, noProgressAttempts + 1);
                        bool changed;
                        using (OperationTimingProfile.MeasureCurrent("download.wait_state"))
                        {
                            changed = await preparation.ObservedState.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                        }

                        if (changed && preparation.WaitReason == DownloadPreparationWaitReason.DownloadInProgress)
                            noProgressAttempts = 0;
                        else
                        {
                            resolveAttempts++;
                            noProgressAttempts++;
                        }

                        continue;
                    }

                    resolveAttempts++;
                    noProgressAttempts = 0;
                    if (preparation.Disposition == DownloadPreparationDisposition.ResolvePending)
                        continue;

                    if (preparation.Disposition != DownloadPreparationDisposition.ExecuteTransfers)
                    {
                        throw new InvalidOperationException(
                            $"Unsupported download preparation disposition: {preparation.Disposition}");
                    }

                    var transfers = preparation.Transfers;
                    mediator.Publish(new EventMessage(new Event(performanceSubject.PlayerName, performanceSubject.UserData,
                        nameof(PairHandler), EventSeverity.Informational, $"Starting download for {transfers.Count} files")));
                    if (!playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(performanceSubject, plan.DesiredSnapshot,
                            transfers, false))
                    {
                        downloadManager.ClearCharacterDownloads(ownerKey);
                        return Block(PairAssetPreparationFailureKind.VRAMThreshold,
                            "Auto pause triggered by VRAM usage thresholds");
                    }

                    if (downloadHandler.Address == 0)
                    {
                        return Block(PairAssetPreparationFailureKind.HandlerUnavailable, "Handler not available for download");
                    }

                    using (OperationTimingProfile.MeasureCurrent("download.execute"))
                    {
                        var download = downloadManager.StartPreparedPairDownload(preparation, downloadHandler,
                            pendingReplacements, ownerKey, priority, cancellationToken);
                        await download.TransfersFinished.ConfigureAwait(false);
                        await ReleasePreparationAsync().ConfigureAwait(false);
                        DownloadExecutionResult downloadResult = await download.Completion.ConfigureAwait(false);
                        if (downloadResult.FailureKind == DownloadExecutionFailureKind.StorageUnavailable)
                        {
                            return Block(PairAssetPreparationFailureKind.StorageUnavailable,
                                "Storage does not have enough free space for required character files");
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                await ReleasePreparationAsync().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (pendingReplacements.Count > 0)
            {
                return Block(PairAssetPreparationFailureKind.AssetResolutionPending,
                    "Required character files are still unavailable");
            }

            var moddedPaths = resolutionSession.CreateResolvedModdedPathSnapshot();
            var preparedSnapshot = ProjectRealizedFiles(plan.DesiredSnapshot, moddedPaths);
            var scheduled = ScheduleAssetOptimization(preparedSnapshot, optimizationPolicy, originalAssets);
            if (scheduled.TextureWork.Count > 0 && optimizationPolicy.WaitForTexturesBeforeApply)
            {
                PairAssetResolutionProgress? refreshed;
                using (OperationTimingProfile.MeasureCurrent("download.wait_texture_jobs"))
                {
                    refreshed = await PairAwaitedTextureOptimization.RefreshAsync(resolutionSession,
                            scheduled,
                            textureDownscaleService.WaitForPendingJobsAsync,
                            textureDownscaleService.GetOutputVersion,
                            assetResolver.RealizePendingAsync, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (refreshed is { } resolution)
                {
                    latestResolution = resolution;
                    if (resolution.MissingFiles.Count > 0)
                    {
                        return Block(PairAssetPreparationFailureKind.AssetResolutionPending,
                            "Optimized character files could not be resolved");
                    }

                    moddedPaths = resolutionSession.CreateResolvedModdedPathSnapshot();
                    preparedSnapshot = ProjectRealizedFiles(plan.DesiredSnapshot, moddedPaths);
                }
            }

            var postApplyOptimization = PairPostApplyOptimization.From(
                scheduled, optimizationPolicy.WaitForTexturesBeforeApply);
            PlayerPerformanceCheckResult performanceCheck;
            using (OperationTimingProfile.MeasureCurrent("download.thresholds"))
            {
                performanceCheck = playerPerformanceService
                    .EvaluatePerformanceThresholds(performanceSubject, preparedSnapshot, cancellationToken, moddedPaths,
                        originalAssets);
            }

            if (!performanceCheck.Allowed)
                return Block(PairAssetPreparationFailureKind.PerformanceThreshold, "Auto pause triggered by performance thresholds");

            LogResolution(moddedPaths.Count, null);
            return new PairAssetsReady(preparedSnapshot, moddedPaths, postApplyOptimization, latestResolution,
                performanceCheck.Measurement);
        }

        internal static CharacterSyncSnapshot ProjectRealizedFiles(CharacterSyncSnapshot desired,
            IReadOnlyDictionary<(string GamePath, string? Hash), string> moddedPaths)
        {
            CharacterSyncBuilder? builder = null;
            bool hasResolvedPaths = moddedPaths.Count > 0;
            foreach (var objectKind in PairTrackedObjectKinds.All)
            {
                ImmutableArray<NormalizedFileReplacement> files =
                    desired.GetFiles(API.Data.Enum.PairChangeType.ModdedPaths, objectKind);
                if (files.IsEmpty)
                    continue;

                ImmutableArray<NormalizedFileReplacement> realized = hasResolvedPaths
                    ? NormalizedFileReplacement.FilterGamePaths(files, moddedPaths, static (paths, replacement, path) =>
                        paths.ContainsKey((path, replacement.FileSwapPath.Length > 0 ? null : replacement.Hash)))
                    : [];
                if (!realized.Equals(files))
                {
                    builder ??= new CharacterSyncBuilder(desired);
                    builder.SetFiles(API.Data.Enum.PairChangeType.ModdedPaths, objectKind, realized);
                }
            }

            return builder?.Build() ?? desired;
        }

        private static TimeSpan ResolveWaitTimeout(DownloadPreparationWaitReason reason, int noProgressAttempts)
        {
            return reason switch
            {
                DownloadPreparationWaitReason.DownloadInProgress => TimeSpan.FromSeconds(10),
                DownloadPreparationWaitReason.MetadataUnavailable => TimeSpan.FromMilliseconds(noProgressAttempts switch
                {
                    <= 1 => 100,
                    2 => 250,
                    3 => 500,
                    4 => 1000,
                    _ => 2000
                }),
                _ => TimeSpan.Zero
            };
        }

        private PairAssetOptimizationScheduleResult ScheduleAssetOptimization(CharacterSyncSnapshot snapshot,
            AssetOptimizationPolicy policy, PairOriginalAssetOverrides originalAssets)
        {
            if (!policy.OptimizeTextures && !policy.OptimizeModels)
            {
                return PairAssetOptimizationScheduleResult.Empty;
            }

            var targets = PairAssetOptimizationTargets.Collect(snapshot, policy.OptimizeTextures, policy.OptimizeModels);
            return assetOptimizationScheduler.Schedule(targets, forceRebuild: false, originalAssets,
                AssetProcessingPriority.Foreground, pairLifetimeToken);
        }

        private AssetOptimizationPolicy CaptureOptimizationPolicy()
        {
            var config = playerPerformanceConfigService.Current;
            var isPreferred = performanceSubject.IsDirectlyPaired && performanceSubject.HasStickyPermissions;
            return new AssetOptimizationPolicy(
                PairOptimizationService.IsTextureOptimizationEnabled(config) &&
                !(config.SkipTextureDownscaleForPreferredPairs && isPreferred),
                config.EnableModelDecimation && !(config.SkipModelDecimationForPreferredPairs && isPreferred),
                config.OptimizeTexturesBeforeApply);
        }

        private readonly record struct AssetOptimizationPolicy(
            bool OptimizeTextures,
            bool OptimizeModels,
            bool WaitForTexturesBeforeApply);
    }
}
