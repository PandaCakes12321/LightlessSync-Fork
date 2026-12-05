using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> default apply asset resolver for modded dictionary and forbidden hash decisions </summary>
internal sealed class PairAssetResolver
{
    private readonly ILogger                      _logger;
    private readonly FileCacheManager             _fileDbManager;
    private readonly FileDownloadManager          _downloadManager;
    private readonly TextureDerivedCacheService   _textureDerivedCacheService;
    private readonly TextureDownscaleService      _textureDownscaleService;
    private readonly ModelDecimationService       _modelDecimationService;
    private readonly PairAssetResolutionScheduler _scheduler;
    private readonly LightlessConfigService       _configService;

    public PairAssetResolver(
        ILogger<PairAssetResolver> logger,
        FileCacheManager fileDbManager,
        FileDownloadManager downloadManager,
        TextureDerivedCacheService textureDerivedCacheService,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        PairAssetResolutionScheduler scheduler,
        LightlessConfigService configService)
    {
        _logger                     = logger;
        _fileDbManager              = fileDbManager;
        _downloadManager            = downloadManager;
        _textureDerivedCacheService = textureDerivedCacheService;
        _textureDownscaleService    = textureDownscaleService;
        _modelDecimationService     = modelDecimationService;
        _scheduler                  = scheduler;
        _configService              = configService;
    }

    public PairAssetResolutionSession CreateResolutionSession(Guid applicationBase, CharacterSyncSnapshot desiredSnapshot,
        IReadOnlySet<string> originalTextureHashes, IReadOnlySet<string> originalModelHashes,
        bool allowTextureDownscale = true)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetPlan);
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var workItemsByGamePath = new Dictionary<string, PairAssetResolutionWorkItem>(StringComparer.OrdinalIgnoreCase);
        var sequence = 0;

        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            var replacements = desiredSnapshot.GetFiles(PairChangeType.ModdedPaths, objectKind);
            foreach (var replacement in replacements)
            {
                var fileSwapPath = replacement.FileSwapPath;
                var hash = replacement.Hash;

                foreach (var gamePath in replacement.GamePaths)
                {
                    if (_configService.Current.BlockCharacterLegacyShpk
                        && Path.GetFileName(gamePath).Equals("characterlegacy.shpk", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var status = !string.IsNullOrWhiteSpace(fileSwapPath)
                        ? PairAssetResolutionStatus.Resolved
                        : string.IsNullOrWhiteSpace(hash)
                            ? PairAssetResolutionStatus.Invalid
                            : PairAssetResolutionStatus.Pending;

                    workItemsByGamePath[gamePath] = new PairAssetResolutionWorkItem(
                        ++sequence,
                        objectKind,
                        gamePath,
                        hash,
                        fileSwapPath,
                        status);
                }
            }
        }

        var workItems = workItemsByGamePath.Values
            .OrderBy(static item => item.Sequence)
            .ToList();

        var session = new PairAssetResolutionSession(applicationBase, workItems, originalTextureHashes, originalModelHashes)
        {
            AllowTextureDownscale = allowTextureDownscale,
        };

        _logger.LogDebug(
            "[BASE-{appBase}] Prepared asset resolution plan in {time}ms, work items: {count}, hashes: {hashCount}",
            applicationBase,
            stopwatch.ElapsedMilliseconds,
            workItems.Count,
            session.Groups.Count);

        return session;
    }

    internal async ValueTask<bool> TryFindCachedSourcesAsync(PairAssetResolutionSession session, DownloadPreparationResult preparation, CancellationToken token)
    {
        bool found = false;
        foreach (var transfer in preparation.Transfers)
        {
            if (!session.Groups.TryGetValue(transfer.Hash, out var group) || group.CachedSources.HasValue)
                continue;
            var (alternateHash, textures) = _downloadManager.FindCacheSources(preparation, transfer);
            (string Path, FileGenerationSnapshot File)? original = null;
            if (alternateHash is not null)
            {
                var extension = group.HasEffectTexture ? ".atex" : group.Items.Find(session.ShouldUseOriginalAsset)?.GamePathExtension;
                original = await _fileDbManager.FindVerifiedDownloadSourceAsync(transfer.Hash, alternateHash, extension, token).ConfigureAwait(false);
            }
            group.CachedSources = new(original, textures);
            found |= original.HasValue || textures != default;
        }
        return found;
    }

    public async Task<PairAssetResolutionProgress> RealizePendingAsync(PairAssetResolutionSession session,
        CancellationToken token)
    {
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var xubc7OutputSettings = _textureDownscaleService.CaptureXubc7OutputSettings(session.AllowTextureDownscale);

        try
        {
            session.SetCacheFolder(_fileDbManager.CacheFolder);
            var pendingGroups = session.Groups.Values
                .Where(static group => group.Items.Exists(static item => item.NeedsResolution))
                .ToList();

            foreach (var item in session.HashlessWorkItems)
            {
                if (!item.NeedsResolution)
                {
                    continue;
                }

                session.SetWorkItemState(item, PairAssetResolutionStatus.Invalid, string.Empty);
            }

            List<GroupCursor>? deferred = null;
            await _scheduler.RunAsync(pendingGroups, static group => group.Download.Hash, group =>
            {
                var state = group.State;
                state.BeginResolutionPass(session.OriginalTextureHashes.Contains(group.Download.Hash)
                    ? Xubc7TextureOutputPolicy.Full
                    : _textureDownscaleService.ResolveXubc7OutputPolicy(xubc7OutputSettings, group.Download.GamePaths));
                ResolveGroup(new(group, 0));
            }, token).ConfigureAwait(false);

            while (deferred is { } batch)
            {
                deferred = null;
                using (OperationTimingProfile.MeasureCurrent("resolve.recovery"))
                {
                    var candidates = batch.Select(static work => (work.State.PendingRecoveryPath!, work.Group.Download.Hash)).ToArray();
                    var verified = await _fileDbManager.RecoverCacheEntriesAsync(candidates, token).ConfigureAwait(false);
                    for (var i = 0; i < batch.Count; i++)
                    {
                        var work = batch[i];
                        work.State.CompleteRecovery(verified[i]);
                    }
                }
                await _scheduler.RunAsync(batch, static work => work.Group.Download.Hash, ResolveGroup, token)
                    .ConfigureAwait(false);
            }

            void ResolveGroup(GroupCursor work)
            {
                using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetResolutionWorker);
                for (var index = work.Index; index < work.Group.Items.Count; index++)
                {
                    var item = work.Group.Items[index];
                    if (!item.NeedsResolution)
                        continue;

                    token.ThrowIfCancellationRequested();
                    var path = ResolveItem(session, work.Group, item, token);
                    if (work.State.PendingRecoveryPath is not null)
                    {
                        lock (pendingGroups)
                            (deferred ??= []).Add(work with { Index = index });
                        return;
                    }

                    if (path is null)
                    {
                        if (_downloadManager.IsForbiddenHash(item.Hash))
                        {
                            session.SetWorkItemState(item, PairAssetResolutionStatus.Forbidden, string.Empty);
                            continue;
                        }

                        session.SetWorkItemState(item, PairAssetResolutionStatus.Missing, string.Empty);
                        continue;
                    }

                    TrackMaterialIfNeeded(item, path);
                    session.SetWorkItemState(item, PairAssetResolutionStatus.Resolved, path);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogDebug("[BASE-{appBase}] Asset resolution canceled", session.ApplicationBase);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BASE-{appBase}] Something went wrong during asset realization", session.ApplicationBase);
        }

        var result = session.CaptureProgress();
        if (result.MissingFiles.Count > 0 || result.MissingForbiddenMods > 0)
        {
            _logger.LogDebug("[BASE-{appBase}] Unresolved hash summary: missing={missingCount}, forbidden={forbiddenCount}",
                session.ApplicationBase, result.MissingFiles.Count, result.MissingForbiddenMods);
        }

        _logger.LogDebug("[BASE-{appBase}] Realized asset plan in {time}ms, missing files: {count}, total files: {total}",
            session.ApplicationBase, stopwatch.ElapsedMilliseconds, result.MissingFiles.Count,
            session.ResolvedPathCount);

        return result;
    }

    private readonly record struct GroupCursor(PairAssetResolutionGroup Group, int Index)
    {
        public PairAssetHashResolutionState State => Group.State;
    }

    private string? ResolveItem(PairAssetResolutionSession session, PairAssetResolutionGroup group, PairAssetResolutionWorkItem item, CancellationToken token)
    {
        var state = group.State;
        using (LightlessProfiler.Measure(ProfileZone.PairAssetPreferredPath))
        {
            bool allowDerived = item.IsTexturePath && !session.ShouldUseOriginalAsset(item);
            bool preferDerived = allowDerived && _configService.Current.PreferXubc7TextureDownloads;
            if (preferDerived && GetDerivedTexturePath(group, session.AllowTextureDownscale, token) is { } derived)
                return derived;
            if (ResolvePreferredPath(session, group, item, GetGroupSourcePath(group)) is { } indexed)
                return indexed;
            if (allowDerived && !preferDerived && GetDerivedTexturePath(group, session.AllowTextureDownscale, token) is { } alternate)
                return alternate;
        }

        if (state.GetVerifiedCachePath(item, _fileDbManager, group.StorageExtension) is not { } fallback)
            return null;
        state.SourcePath = fallback;
        using (LightlessProfiler.Measure(ProfileZone.PairAssetFallbackPath))
        {
            return ResolvePreferredPath(session, group, item, fallback);
        }
    }

    private string GetGroupSourcePath(PairAssetResolutionGroup group)
    {
        if (group.State.SourcePath is { } cached)
            return cached;

        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetSourceLookup);
        var fileCache = _fileDbManager.ResolveDownloadSource(group.Download.Hash, group.SourceKind, group.StorageExtension);
        return group.State.SourcePath = fileCache?.ResolvedFilepath ?? (group.CachedSources?.Original is { } source
            && CachePathUtils.IsCacheManagedPath(source.Path, _fileDbManager.CacheFolder)
            && source.File.IsCurrent(source.Path) ? source.Path : string.Empty);
    }

    internal string? ResolvePreferredPath(PairAssetResolutionSession session, PairAssetResolutionGroup group,
        PairAssetResolutionWorkItem item, string originalPath)
    {
        var hash = item.Hash;
        if (string.IsNullOrWhiteSpace(hash))
            return null;

        var useOriginalAsset = session.ShouldUseOriginalAsset(item);
        if (!useOriginalAsset && string.IsNullOrWhiteSpace(originalPath))
            return null;
        if (AssetPathClassifier.IsEffectTexturePath(item.GamePath) && !AssetPathClassifier.IsEffectTexturePath(originalPath)
            && CachePathUtils.IsCacheManagedPath(originalPath, _fileDbManager.CacheFolder))
            return null;
        var hashState = group.State;
        var preferredPathKey = group.Items.Count > 1 ? BuildPreferredResolvedPathKey(item, useOriginalAsset) : null;
        if (preferredPathKey is not null && hashState.GetPreferredResolvedPath(preferredPathKey) is { } cachedPreferredPath)
            return cachedPreferredPath;

        string preferredPath;
        if (useOriginalAsset)
        {
            if (FindOriginalPath(group, item, originalPath) is not { } original)
                return null;
            preferredPath = original;
        }
        else if (item.IsTexturePath)
        {
            if (!_textureDerivedCacheService.IsCompatibleSourcePath(hash, originalPath, hashState.TexturePolicy))
                return null;
            preferredPath = _textureDownscaleService.GetPreferredPath(hash, originalPath,
                group.Download.GamePaths, session.AllowTextureDownscale);
            if (!File.Exists(preferredPath))
                return null;
        }
        else if (item.IsModelPath)
        {
            preferredPath = _modelDecimationService.GetPreferredPath(hash, originalPath, item.GamePath);
            if (!File.Exists(preferredPath))
                return null;
        }
        else
        {
            if (!(preferredPathKey is null ? File.Exists(originalPath) : hashState.PathExists(originalPath)))
                return null;
            preferredPath = originalPath;
        }

        if (preferredPathKey is not null)
            hashState.TrackPreferredResolvedPath(preferredPathKey, preferredPath);
        return preferredPath;
    }

    private void TrackMaterialIfNeeded(PairAssetResolutionWorkItem item, string resolvedPath)
    {
        if (!item.GamePathExtension.Equals(".mtrl", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _textureDownscaleService.TrackStoredMaterial(item.GamePath, resolvedPath);
    }

    private string? FindOriginalPath(PairAssetResolutionGroup group, PairAssetResolutionWorkItem item, string originalPath)
    {
        var extension = item.GamePathExtension;
        if (IsUsableOriginal(originalPath, extension))
            return originalPath;

        if (_fileDbManager.FindOriginalWithExtension(item.Hash, extension) is { } alternative)
            return alternative.ResolvedFilepath;

        if (string.Equals(group.StorageExtension, ".bin", StringComparison.Ordinal) && _fileDbManager.FindOriginalWithExtension(item.Hash, ".bin", cacheOnly: true) is { } neutral)
            return neutral.ResolvedFilepath;

        if (item.IsTexturePath && group.HasEffectTexture && IsUsableOriginal(originalPath, ".atex"))
            return originalPath;

        var verified = group.State.GetVerifiedCachePath(item, _fileDbManager, group.StorageExtension);
        return IsUsableOriginal(verified, extension) ? verified : null;
    }

    private string? GetDerivedTexturePath(PairAssetResolutionGroup group, bool allowDownscale, CancellationToken token)
    {
        var state = group.State;
        if (state.DerivedTexturePath is { } previous)
            return state.PathExists(previous) ? previous : null;

        state.DerivedTexturePath = string.Empty;
        var hash = group.Download.Hash;
        var policy = state.TexturePolicy;
        if (!_textureDerivedCacheService.TryGetExistingXubc7Path(hash, policy, out var path))
        {
            if (group.CachedSources is not { } sources || sources.Textures == default || GetGroupSourcePath(group).Length != 0
                || _textureDerivedCacheService.FindReusableTexture(sources.Textures, policy, token) is not { } texture)
                return null;
            hash = texture.Hash;
            path = texture.Path;
        }

        if (allowDownscale)
        {
            path = _textureDownscaleService.GetPreferredPath(hash, path, group.Download.GamePaths, true);
            if (!state.PathExists(path))
                return null;
        }
        return state.DerivedTexturePath = path;
    }

    private bool IsUsableOriginal(string? candidatePath, string expectedExtension)
        => !string.IsNullOrWhiteSpace(candidatePath)
            && !candidatePath.EndsWith(FileCacheManager.WrappedUploadExtension, StringComparison.OrdinalIgnoreCase)
            && !ManagedAssetPathUtils.IsDerivedCachePath(candidatePath, _configService.Current.CacheFolder)
            && (expectedExtension.Length == 0 || ManagedAssetPathUtils.HasExtension(candidatePath, expectedExtension)
                || (AssetPathClassifier.IsNeutralOriginal(candidatePath, expectedExtension) && CachePathUtils.IsCacheManagedPath(candidatePath, _fileDbManager.CacheFolder)))
            && File.Exists(candidatePath);

    private string BuildPreferredResolvedPathKey(PairAssetResolutionWorkItem item, bool useOriginalAsset)
        => useOriginalAsset
            ? $"original|{item.GamePathExtension}"
            : item.IsTexturePath
                ? "texture"
                : item.IsModelPath
                    ? _modelDecimationService.IsDecimationAllowedForPath(item.GamePath)
                        ? "model|allowed"
                        : "model|excluded"
                    : "other";
}

/// <summary> Unresolved files and counts after an asset resolution pass. </summary>
internal readonly record struct PairAssetResolutionProgress(
    List<FileReplacementData> MissingFiles,
    int MissingCriticalMods,
    int MissingNonCriticalMods,
    int MissingForbiddenMods,
    int MissingInvalidMods);
