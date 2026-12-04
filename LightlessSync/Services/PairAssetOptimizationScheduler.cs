using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files.Models;
using System.Runtime.InteropServices;

namespace LightlessSync.Services;

/// <summary> schedules optimization for a complete pair asset set </summary>
public sealed class PairAssetOptimizationScheduler(
    FileCacheManager fileCacheManager,
    TextureDownloadOptimizationService textureOptimizationService,
    TextureDownscaleService textureDownscaleService,
    ModelDecimationService modelDecimationService)
{
    internal PairAssetOptimizationScheduleResult Schedule(
        PairAssetOptimizationTargets targets,
        bool forceRebuild,
        PairOriginalAssetOverrides? originalAssets,
        AssetProcessingPriority priority,
        CancellationToken cancellationToken,
        Func<string, DownloadAssetSource?>? resolveSource = null)
    {
        List<PairAssetOptimizationWork>? scheduledTextures = null;
        List<PairAssetOptimizationWork>? scheduledModels = null;
        var missingTextures = 0;
        var missingModels = 0;

        if (targets.Textures.Count > 0)
        {
            var resolveXubc7Policy = textureDownscaleService.CaptureXubc7OutputPolicy();
            foreach (var target in targets.Textures)
            {
                if (originalAssets?.Textures.Contains(target.Hash) == true)
                    continue;

                var outputPolicy = resolveSource?.Invoke(target.Hash) is { } source ? source.Xubc7 : resolveXubc7Policy(target.GamePaths);
                if (!textureOptimizationService.TryResolveTextureSourcePath(target.Hash, outputPolicy, out var sourcePath))
                {
                    missingTextures++;
                    continue;
                }

                if (!forceRebuild && AlternateOutputExists(sourcePath,
                    textureDownscaleService.GetPreferredPath(target.Hash, sourcePath, target.GamePaths, allowDownscale: true)))
                    continue;

                if (forceRebuild)
                    textureDownscaleService.TryClearDownscaledTexture(target.Hash, deleteFile: true);

                var outputVersion = textureDownscaleService.GetOutputVersion(target.Hash);
                if (textureOptimizationService.ScheduleTexture(
                        target.Hash,
                        sourcePath,
                        target.GamePaths,
                        preserveOriginal: forceRebuild,
                        priority,
                        cancellationToken,
                        forceRebuild ? "manual pair reprocess" : "pair realization"))
                {
                    (scheduledTextures ??= []).Add(new PairAssetOptimizationWork(target.Hash, outputVersion));
                }
            }
        }

        foreach (var target in targets.Models)
        {
            if (originalAssets?.Models.Contains(target.Hash) == true)
                continue;

            var sourcePath = fileCacheManager.GetCacheFilePath(target.Hash, "mdl");
            if (!File.Exists(sourcePath))
            {
                missingModels++;
                continue;
            }

            var gamePath = SelectModelPath(target.GamePaths);
            if (!forceRebuild && AlternateOutputExists(sourcePath,
                modelDecimationService.GetPreferredPath(target.Hash, sourcePath, gamePath)))
                continue;

            if (forceRebuild)
                modelDecimationService.TryClearDecimatedModel(target.Hash, deleteFile: true);

            var outputVersion = modelDecimationService.GetOutputVersion(target.Hash);
            var wasScheduled = forceRebuild
                ? modelDecimationService.TryScheduleDecimationPreserveOriginal(
                    target.Hash, sourcePath, gamePath, cancellationToken, priority)
                : modelDecimationService.TryScheduleDecimation(
                    target.Hash, sourcePath, gamePath, cancellationToken, priority);
            if (wasScheduled)
                (scheduledModels ??= []).Add(new PairAssetOptimizationWork(target.Hash, outputVersion));
        }

        if (scheduledTextures is null && scheduledModels is null && missingTextures == 0 && missingModels == 0)
            return PairAssetOptimizationScheduleResult.Empty;

        return new PairAssetOptimizationScheduleResult(
            scheduledTextures is null ? [] : scheduledTextures,
            scheduledModels is null ? [] : scheduledModels,
            missingTextures,
            missingModels);
    }

    internal Task WaitForJobsAsync(IEnumerable<string>? textures, IEnumerable<string>? models, CancellationToken token)
    {
        var textureJobs = textureDownscaleService.WaitForPendingJobsAsync(textures, CancellationToken.None);
        var modelJobs = modelDecimationService.WaitForPendingJobsAsync(models, CancellationToken.None);
        var jobs = textureJobs.IsCompletedSuccessfully ? modelJobs
            : modelJobs.IsCompletedSuccessfully ? textureJobs : Task.WhenAll(textureJobs, modelJobs);
        return jobs.WaitAsync(token);
    }

    internal async Task<(bool TexturesChanged, bool ModelsChanged)> WaitForChangesAsync(
        IReadOnlyList<PairAssetOptimizationWork> textures, IReadOnlyList<PairAssetOptimizationWork> models, CancellationToken token)
    {
        await WaitForJobsAsync(textures.Count == 0 ? null : textures.Select(static work => work.Hash),
            models.Count == 0 ? null : models.Select(static work => work.Hash), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (textures.Any(work => work.HasNewOutput(textureDownscaleService.GetOutputVersion(work.Hash))),
            models.Any(work => work.HasNewOutput(modelDecimationService.GetOutputVersion(work.Hash))));
    }

    private static bool AlternateOutputExists(string sourcePath, string preferredPath)
        => !CachePathUtils.LocalPathComparer.Equals(preferredPath, sourcePath) && File.Exists(preferredPath);

    private string SelectModelPath(IReadOnlyList<string> gamePaths)
        => gamePaths.FirstOrDefault(path => !modelDecimationService.IsDecimationAllowedForPath(path))
            ?? gamePaths.FirstOrDefault()
            ?? string.Empty;
}

/// <summary> one scheduled optimization and the output version observed before it started </summary>
public readonly record struct PairAssetOptimizationWork(string Hash, long OutputVersion)
{
    internal bool HasNewOutput(long currentVersion) => currentVersion > OutputVersion;
}

/// <summary> optimization work scheduled from a complete pair asset set </summary>
public sealed class PairAssetOptimizationScheduleResult(
    IReadOnlyList<PairAssetOptimizationWork> textureWork,
    IReadOnlyList<PairAssetOptimizationWork> modelWork,
    int missingTextureSources,
    int missingModelSources)
{
    public static PairAssetOptimizationScheduleResult Empty { get; } = new([], [], 0, 0);

    public IReadOnlyList<PairAssetOptimizationWork> TextureWork { get; } = textureWork;
    public IReadOnlyList<PairAssetOptimizationWork> ModelWork { get; } = modelWork;
    public int MissingTextureSources { get; } = missingTextureSources;
    public int MissingModelSources { get; } = missingModelSources;
}

/// <summary> one hash and every game path that defines its optimization policy </summary>
public sealed record PairAssetOptimizationTarget(string Hash, IReadOnlyList<string> GamePaths);

/// <summary> complete texture and model targets collected from pair character data </summary>
public sealed record PairAssetOptimizationTargets(
    IReadOnlyList<PairAssetOptimizationTarget> Textures,
    IReadOnlyList<PairAssetOptimizationTarget> Models)
{
    internal static PairAssetOptimizationTargets Collect(CharacterData data, bool includeTextures, bool includeModels)
    {
        var targets = new TargetCollector(includeTextures, includeModels);
        foreach (var replacements in data.FileReplacements.Values)
        {
            foreach (var replacement in replacements)
            {
                targets.Add(replacement.Hash, replacement.GamePaths);
            }
        }

        return targets.Build();
    }

    internal static PairAssetOptimizationTargets Collect(CharacterSyncSnapshot snapshot, bool includeTextures, bool includeModels)
    {
        var targets = new TargetCollector(includeTextures, includeModels);
        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            foreach (NormalizedFileReplacement replacement in snapshot.GetFiles(PairChangeType.ModdedPaths, objectKind))
            {
                targets.Add(replacement.Hash, replacement.GamePaths.AsSpan());
            }
        }

        return targets.Build();
    }

    private readonly struct TargetCollector(bool includeTextures, bool includeModels)
    {
        private readonly Dictionary<string, DistinctGamePaths>? _textures = includeTextures ? new(StringComparer.OrdinalIgnoreCase) : null;
        private readonly Dictionary<string, DistinctGamePaths>? _models = includeModels ? new(StringComparer.OrdinalIgnoreCase) : null;

        public void Add(string hash, ReadOnlySpan<string> gamePaths)
        {
            if (string.IsNullOrWhiteSpace(hash))
                return;

            if (_textures is not null)
            {
                ref var paths = ref CollectionsMarshal.GetValueRefOrAddDefault(_textures, hash, out _);
                if (gamePaths.IsEmpty)
                    paths.Add(string.Empty);
                foreach (var path in gamePaths)
                    if (path is not null)
                        paths.Add(path);
            }

            if (_models is not null)
            {
                foreach (var path in gamePaths)
                {
                    if (path is not null && AssetPathClassifier.IsModelPath(path))
                        CollectionsMarshal.GetValueRefOrAddDefault(_models, hash, out _).Add(path);
                }
            }
        }

        public PairAssetOptimizationTargets Build() => new(
            _textures is null ? [] : BuildTargets(_textures.Where(static pair => pair.Value.HasTexturePath())),
            _models is null ? [] : BuildTargets(_models));
    }

    private static IReadOnlyList<PairAssetOptimizationTarget> BuildTargets(IEnumerable<KeyValuePair<string, DistinctGamePaths>> targets)
        => targets.Select(static pair => new PairAssetOptimizationTarget(pair.Key, pair.Value.ToArray())).ToArray();
}
