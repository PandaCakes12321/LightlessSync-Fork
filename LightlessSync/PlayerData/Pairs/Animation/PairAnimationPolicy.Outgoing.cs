using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Notifications;
using Microsoft.Extensions.Logging;
using LightlessSync.PlayerData.Data;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairAnimationPolicy
{
    private readonly ILogger?                      _logger;
    private readonly FileCacheManager?             _fileCacheManager;
    private readonly LightlessConfigService?       _configService;
    private readonly AnimationRuntimeCacheManager? _animationRuntimeCacheManager;
    private readonly PapAnimationService?          _papAnimationService;
    private readonly LightlessMediator?            _lightlessMediator;
    private readonly TransientResourceManager?     _transientResourceManager;

    public PairAnimationPolicy(
        ILogger logger,
        FileCacheManager fileCacheManager,
        LightlessConfigService configService,
        AnimationRuntimeCacheManager animationRuntimeCacheManager,
        PapAnimationService papAnimationService,
        LightlessMediator lightlessMediator,
        TransientResourceManager transientResourceManager)
    {
        _logger                       = logger;
        _fileCacheManager             = fileCacheManager;
        _configService                = configService;
        _animationRuntimeCacheManager = animationRuntimeCacheManager;
        _papAnimationService          = papAnimationService;
        _lightlessMediator            = lightlessMediator;
        _transientResourceManager     = transientResourceManager;
    }

    private async Task VerifyOutgoingPlayerAnimationBonesCoreAsync(
        IReadOnlyList<SkeletonDefinition>? playerSkeletons, HashSet<FileReplacement> replacements,
        CancellationToken ct)
    {
        var logger = _logger ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var configService = _configService ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var animationRuntimeCacheManager = _animationRuntimeCacheManager ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var lightlessMediator = _lightlessMediator ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var transientResourceManager = _transientResourceManager ?? throw new InvalidOperationException("Outgoing animation policy not configured");

        var mode = configService.Current.AnimationValidationModeV2;

        if (mode == AnimationValidationMode.Off)
        {
            lightlessMediator.Publish(NotificationAlerts.Resolved(NotificationAlertIds.InvalidSkeletonSetup));
            return;
        }

        var papGroups = replacements
            .Where(f => !f.IsFileSwap
                        && !string.IsNullOrEmpty(f.Hash)
                        && f.GamePaths is { Count: > 0 }
                        && f.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)))
            .GroupBy(f => f.Hash!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        void RemovePapMappingsForHash(string papHash)
        {
            var removedGamePaths = replacements
                .Where(fr => !fr.IsFileSwap
                             && string.Equals(fr.Hash, papHash, StringComparison.OrdinalIgnoreCase)
                             && fr.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)))
                .SelectMany(fr => fr.GamePaths.Where(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            replacements.RemoveWhere(fr =>
                !fr.IsFileSwap
                && string.Equals(fr.Hash, papHash, StringComparison.OrdinalIgnoreCase)
                && fr.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)));

            foreach (var gp in removedGamePaths)
                transientResourceManager.RemoveTransientResource(ObjectKind.Player, gp);
        }

        var noValidationFailed = 0;
        if (playerSkeletons == null || playerSkeletons.Count == 0)
        {
            foreach (var papGroup in papGroups)
                RemovePapMappingsForHash(papGroup.Key);

            noValidationFailed = papGroups.Count;
            logger.LogWarning(
                "Could not resolve current local skeletons for outgoing animation validation; dropping {count} PAP groups",
                noValidationFailed);
        }
        else
        {
            Dictionary<string, TargetSkeletonDefinitionSet> targetContexts = new(StringComparer.Ordinal);

            if (configService.Current.VerboseDiagnosticLogging)
            {
                logger.LogDebug("SEND active skeletons: {skeletons}",
                    string.Join(", ", playerSkeletons.Select(static skeleton => $"{skeleton.NormalizedName}(bones={skeleton.BoneCount})")));
            }

            foreach (var g in papGroups)
            {
                ct.ThrowIfCancellationRequested();

                var hash = g.Key;

                var resolvedPaths = g.Select(f => f.ResolvedPath).Distinct(StringComparer.OrdinalIgnoreCase);
                var papPathSummary = string.Join(", ", resolvedPaths);
                if (string.IsNullOrEmpty(papPathSummary))
                    papPathSummary = "<unknown pap path>";

                var metadataOutcome = await GetPapMetadataByHashAsync(hash, ct).ConfigureAwait(false);
                var papMetadata = metadataOutcome.Result?.Metadata;
                if (papMetadata == null || papMetadata.Bindings.Count == 0)
                {
                    noValidationFailed++;
                    logger.LogWarning(
                        "Animation PAP could not be parsed for compatibility check; dropping mappings for {papPath}. Reason: {reason}",
                        papPathSummary, metadataOutcome.FailureReason ?? "PAP has no animation bindings");
                    RemovePapMappingsForHash(hash);
                    continue;
                }

                bool isCompatible = true;
                string reason = string.Empty;
                var targetKinds = g.SelectMany(static replacement => replacement.GamePaths)
                    .Where(static path => path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))
                    .Select(static path => AnimationTargetUtility.GetPapTargetSkeletonKind(path) ?? string.Empty)
                    .Distinct(StringComparer.Ordinal);
                foreach (string kind in targetKinds)
                {
                    if (!targetContexts.TryGetValue(kind, out var targetSkeletons))
                    {
                        targetSkeletons = AnimationSkeletonUtility.BuildTargetSkeletonDefinitionSet(
                            playerSkeletons, kind.Length == 0 ? null : kind);
                        targetSkeletons = targetSkeletons with
                        {
                            Signature = AnimationSkeletonUtility.BuildSkeletonDefinitionSignature(targetSkeletons.Ordered),
                        };
                        targetContexts.Add(kind, targetSkeletons);
                    }

                    var validationKey = BuildPapValidationCacheKey(hash, targetSkeletons.Signature, mode);
                    if (!animationRuntimeCacheManager.TryGetPapValidationResult(validationKey, out isCompatible, out reason))
                    {
                        try
                        {
                            isCompatible = PapAnimationService.IsPapCompatibleWithTargetSkeletons(
                                papMetadata, targetSkeletons, mode, out reason);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Error validating PAP bindings for hash={hash}, path={path}. Treating as incompatible.", hash, papPathSummary);
                            reason = $"Exception during PAP validation: {ex.Message}";
                            isCompatible = false;
                        }

                        animationRuntimeCacheManager.UpsertPapValidationResult(validationKey, isCompatible, reason);
                    }
                    if (!isCompatible)
                        break;
                }

                if (isCompatible)
                    continue;

                noValidationFailed++;

                logger.LogWarning(
                    "Animation PAP is not compatible with current target skeletons; dropping mappings for {papPath}. Reason: {reason}",
                    papPathSummary,
                    reason);
                RemovePapMappingsForHash(hash);
            }
        }

        if (noValidationFailed > 0)
        {
            lightlessMediator.Publish(NotificationAlerts.Active(
                NotificationAlertIds.InvalidSkeletonSetup,
                "Invalid Skeleton Setup",
                $"Your client is attempting to send {noValidationFailed} animation files that failed parsing, could not be checked against your current local skeletons, or don't match your current animation validation mode ({mode}). " +
                "Please adjust your skeleton/mods or change the validation mode if this is unexpected. " +
                "Those animation files have been removed from your sent (player) data. (Check /xllog for details).",
                NotificationType.Warning,
                TimeSpan.FromSeconds(10),
                delivery: NotificationDelivery.Configured));
            return;
        }

        lightlessMediator.Publish(NotificationAlerts.Resolved(NotificationAlertIds.InvalidSkeletonSetup));
    }

    private async Task<PapMetadataLoadOutcome> GetPapMetadataByHashAsync(string hash, CancellationToken ct)
    {
        var papAnimationService = _papAnimationService ?? throw new InvalidOperationException("Outgoing animation policy not configured");
        var fileCacheManager = _fileCacheManager ?? throw new InvalidOperationException("Outgoing animation policy not configured");

        if (string.IsNullOrWhiteSpace(hash))
            return new(null, Error: "PAP content hash is missing");

        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
            return new(null, Error: "PAP content hash is missing");

        var cacheEntity = fileCacheManager.GetFileCacheByHash(normalizedHash);
        var papPath = cacheEntity?.ResolvedFilepath;
        return await papAnimationService.GetOrParsePapMetadataAsync(normalizedHash, papPath, ct).ConfigureAwait(false);
    }

    private static string BuildPapValidationCacheKey(
        string papHash,
        string localSkeletonSignature,
        AnimationValidationMode mode)
    {
        return string.Concat(
            AnimationCacheUtility.NormalizeCacheKey(papHash),
            "|",
            localSkeletonSignature,
            "|",
            (int)mode);
    }

}
