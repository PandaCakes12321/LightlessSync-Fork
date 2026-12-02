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
        PairOriginalAssetOverrides originalAssets,
        bool allowTextureDownscale = true, bool preferXubc7 = false)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetPlan);
        using var timing = OperationTimingProfile.MeasureCurrent("resolve.plan");
        var workItems = new List<PairAssetResolutionWorkItem>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blockLegacyShader = _configService.Current.BlockCharacterLegacyShpk;

        var kinds = PairTrackedObjectKinds.All;
        for (int kindIndex = kinds.Length - 1; kindIndex >= 0; kindIndex--)
        {
            var objectKind = kinds[kindIndex];
            var replacements = desiredSnapshot.GetFiles(PairChangeType.ModdedPaths, objectKind);
            for (int replacementIndex = replacements.Length - 1; replacementIndex >= 0; replacementIndex--)
            {
                var replacement = replacements[replacementIndex];
                var fileSwapPath = replacement.FileSwapPath;
                var hash = replacement.Hash;
                var status = !string.IsNullOrWhiteSpace(fileSwapPath)
                    ? PairAssetResolutionStatus.Resolved
                    : string.IsNullOrWhiteSpace(hash)
                        ? PairAssetResolutionStatus.Invalid
                        : PairAssetResolutionStatus.Pending;

                var paths = replacement.GamePaths;
                for (int pathIndex = paths.Length - 1; pathIndex >= 0; pathIndex--)
                {
                    var gamePath = paths[pathIndex];
                    if (blockLegacyShader && Path.GetFileName(gamePath.AsSpan())
                        .Equals("characterlegacy.shpk", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (seenPaths.Add(gamePath))
                        workItems.Add(new(objectKind, gamePath, hash, fileSwapPath, status));
                }
            }
        }

        workItems.Reverse();
        return new PairAssetResolutionSession(applicationBase, workItems, originalAssets)
        {
            AllowTextureDownscale = allowTextureDownscale,
            PreferXubc7 = preferXubc7,
        };
    }

    internal async ValueTask<bool> TryFindCachedSourcesAsync(PairAssetResolutionSession session, DownloadPreparationResult preparation, CancellationToken token)
    {
        bool found = false;
        foreach (var transfer in preparation.Transfers)
        {
            if (!session.Groups.TryGetValue(transfer.Hash, out var group) || group.CachedSources.HasValue)
                continue;
            var (alternateHash, textures, awaitingDerivedRoute) = _downloadManager.FindCacheSources(preparation, transfer);
            (string Path, FileGenerationSnapshot File)? original = null;
            if (alternateHash is not null)
            {
                var extension = group.HasEffectTexture ? ".atex" : group.Items.Find(session.ShouldUseOriginalAsset)?.GamePathExtension;
                original = await _fileDbManager.FindVerifiedDownloadSourceAsync(transfer.Hash, alternateHash, extension, token).ConfigureAwait(false);
            }
            bool hasSource = original.HasValue || textures != default;
            if (hasSource || !awaitingDerivedRoute)
                group.CachedSources = new(original, textures);
            found |= hasSource;
        }
        return found;
    }

    public async Task<PairAssetResolutionProgress> RealizePendingAsync(PairAssetResolutionSession session,
        CancellationToken token)
    {
        var xubc7OutputSettings = _textureDownscaleService.CaptureXubc7OutputSettings(session.AllowTextureDownscale);

        try
        {
            session.SetCacheFolder(_fileDbManager.CacheFolder);
            var pendingGroups = session.Groups.Values
                .Where(static group => group.HasMissingPaths)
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
            await _scheduler.RunAsync(pendingGroups, static group => group.Hash, group =>
            {
                var state = group.State;
                state.BeginResolutionPass(session.OriginalAssets.Textures.Contains(group.Hash)
                    ? Xubc7TextureOutputPolicy.Full
                    : _textureDownscaleService.ResolveXubc7OutputPolicy(xubc7OutputSettings, group.GamePaths));
                ResolveGroup(new(group, 0));
            }, token).ConfigureAwait(false);

            while (deferred is { } batch)
            {
                deferred = null;
                using (OperationTimingProfile.MeasureCurrent("resolve.recovery"))
                {
                    var candidates = batch.Select(static work => (work.State.PendingRecoveryPath!, work.Group.Hash)).ToArray();
                    var verified = await _fileDbManager.RecoverCacheEntriesAsync(candidates, token).ConfigureAwait(false);
                    for (var i = 0; i < batch.Count; i++)
                    {
                        var work = batch[i];
                        work.State.CompleteRecovery(verified[i]);
                    }
                }
                await _scheduler.RunAsync(batch, static work => work.Group.Hash, ResolveGroup, token)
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
                        var status = _downloadManager.IsForbiddenHash(item.Hash)
                            ? PairAssetResolutionStatus.Forbidden
                            : PairAssetResolutionStatus.Missing;
                        work.Group.SetItemState(item, status, string.Empty);
                        continue;
                    }

                    TrackMaterialIfNeeded(item, path);
                    work.Group.SetItemState(item, PairAssetResolutionStatus.Resolved, path);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BASE-{appBase}] Something went wrong during asset realization", session.ApplicationBase);
        }

        return session.CaptureProgress();
    }

    private readonly record struct GroupCursor(PairAssetResolutionGroup Group, int Index)
    {
        public PairAssetHashResolutionState State => Group.State;
    }

    private string? ResolveItem(PairAssetResolutionSession session, PairAssetResolutionGroup group, PairAssetResolutionWorkItem item, CancellationToken token)
    {
        using (LightlessProfiler.Measure(ProfileZone.PairAssetPreferredPath))
        {
            bool allowDerived = item.IsTexturePath && !session.ShouldUseOriginalAsset(item);
            bool preferDerived = allowDerived && (session.PreferXubc7 || _configService.Current.PreferXubc7TextureDownloads);
            if (preferDerived && GetDerivedTexturePath(session, group, token) is { } derived)
                return derived;
            var source = GetGroupSource(group);
            if (ResolvePreferredPath(session, group, item, source, sourcePathChecked: source.Length > 0) is { } indexed)
                return indexed;
            if (allowDerived && !preferDerived && GetDerivedTexturePath(session, group, token) is { } alternate)
                return alternate;
        }

        if (group.State.GetVerifiedCachePath(item, _fileDbManager, group.StorageExtension) is not { } fallback)
            return null;
        using (LightlessProfiler.Measure(ProfileZone.PairAssetFallbackPath))
        {
            return ResolvePreferredPath(session, group, item, fallback);
        }
    }

    private string GetGroupSource(PairAssetResolutionGroup group)
    {
        if (group.State.SourcePath is { } cached)
            return cached;

        using var profile = LightlessProfiler.Measure(ProfileZone.PairAssetSourceLookup);
        return group.State.SourcePath = _fileDbManager.ResolveDownloadSourcePath(group.Hash, group.SourceKind, group.StorageExtension)
            ?? (group.CachedSources?.Original is { } source
                && CachePathUtils.IsCacheManagedPath(source.Path, _fileDbManager.CacheFolder)
                && source.File.IsCurrent(source.Path) ? source.Path : string.Empty);
    }

    internal string? ResolvePreferredPath(PairAssetResolutionSession session, PairAssetResolutionGroup group,
        PairAssetResolutionWorkItem item, string originalPath, bool sourcePathChecked = false)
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
        var shared = group.Items.Count > 1;
        if (!useOriginalAsset && !item.IsTexturePath && !item.IsModelPath)
            return SourceOrPathExists(originalPath) ? originalPath : null;

        var preferredPathKey = shared ? GetPreferredPathKey(item, useOriginalAsset) : null;
        if (preferredPathKey is not null
            && hashState.GetPreferredResolvedPath(preferredPathKey, originalPath, sourcePathChecked) is { } cachedPreferredPath)
            return cachedPreferredPath;

        string preferredPath;
        if (useOriginalAsset)
        {
            if (FindOriginalPath(group, item, originalPath, sourcePathChecked) is not { } original)
                return null;
            preferredPath = original;
        }
        else if (item.IsTexturePath)
        {
            if (!_textureDerivedCacheService.IsCompatibleSourcePath(hash, originalPath, hashState.TexturePolicy))
                return null;
            preferredPath = _textureDownscaleService.GetPreferredPath(hash, originalPath,
                group.GamePaths, session.AllowTextureDownscale);
        }
        else
        {
            preferredPath = _modelDecimationService.GetPreferredPath(hash, originalPath, item.GamePath);
        }

        if (!useOriginalAsset && !SourceOrPathExists(preferredPath))
            return null;
        if (preferredPathKey is not null)
            hashState.TrackPreferredResolvedPath(preferredPathKey, preferredPath);
        return preferredPath;

        bool SourceOrPathExists(string path)
            => (sourcePathChecked && string.Equals(path, originalPath, StringComparison.Ordinal))
                || (shared ? hashState.PathExists(path) : File.Exists(path));
    }

    private void TrackMaterialIfNeeded(PairAssetResolutionWorkItem item, string resolvedPath)
    {
        if (!item.GamePathExtension.Equals(".mtrl", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _textureDownscaleService.TrackStoredMaterial(item.GamePath, resolvedPath);
    }

    private string? FindOriginalPath(PairAssetResolutionGroup group, PairAssetResolutionWorkItem item, string originalPath, bool sourcePathChecked)
    {
        var extension = item.GamePathExtension;
        if (IsUsableOriginal(originalPath, extension, sourcePathChecked))
            return originalPath;

        if (_fileDbManager.FindOriginalDownloadSource(item.Hash, extension).Path is { } alternative)
            return alternative;

        if (string.Equals(group.StorageExtension, ".bin", StringComparison.Ordinal)
            && _fileDbManager.FindOriginalDownloadSource(item.Hash, ".bin", cacheOnly: true).Path is { } neutral)
            return neutral;

        if (item.IsTexturePath && group.HasEffectTexture && IsUsableOriginal(originalPath, ".atex", sourcePathChecked))
            return originalPath;

        var verified = group.State.GetVerifiedCachePath(item, _fileDbManager, group.StorageExtension);
        return IsUsableOriginal(verified, extension) ? verified : null;
    }

    private string? GetDerivedTexturePath(PairAssetResolutionSession session, PairAssetResolutionGroup group, CancellationToken token)
    {
        var state = group.State;
        if (state.DerivedTexturePath is { } previous)
            return state.PathExists(previous) ? previous : null;

        state.DerivedTexturePath = string.Empty;
        var hash = group.Hash;
        var policy = state.TexturePolicy;
        if (!_textureDerivedCacheService.TryGetExistingXubc7Path(hash, policy, out var path))
        {
            if (group.CachedSources is not { } sources || sources.Textures == default || GetGroupSource(group).Length != 0
                || _textureDerivedCacheService.FindReusableTexture(sources.Textures, policy, token, session.PreferXubc7) is not { } texture)
                return null;
            hash = texture.Hash;
            path = texture.Path;
        }

        if (session.AllowTextureDownscale)
        {
            path = _textureDownscaleService.GetPreferredPath(hash, path, group.GamePaths, true);
            if (!state.PathExists(path))
                return null;
        }
        return state.DerivedTexturePath = path;
    }

    private bool IsUsableOriginal(string? candidatePath, string expectedExtension, bool sourcePathChecked = false)
        => !string.IsNullOrWhiteSpace(candidatePath)
            && !candidatePath.EndsWith(FileCacheManager.WrappedUploadExtension, StringComparison.OrdinalIgnoreCase)
            && !ManagedAssetPathUtils.IsDerivedCachePath(candidatePath, _configService.Current.CacheFolder)
            && (expectedExtension.Length == 0 || ManagedAssetPathUtils.HasExtension(candidatePath, expectedExtension)
                || (AssetPathClassifier.IsNeutralOriginal(candidatePath, expectedExtension) && CachePathUtils.IsCacheManagedPath(candidatePath, _fileDbManager.CacheFolder)))
            && (sourcePathChecked || File.Exists(candidatePath));

    private string GetPreferredPathKey(PairAssetResolutionWorkItem item, bool useOriginalAsset)
        => useOriginalAsset
            ? item.GamePathExtension
            : item.IsTexturePath
                ? "texture"
                : _modelDecimationService.IsDecimationAllowedForPath(item.GamePath)
                    ? "model|allowed"
                    : "model|excluded";
}

/// <summary> Unresolved files and counts after an asset resolution pass. </summary>
internal readonly record struct PairAssetResolutionProgress(
    List<FileReplacementData> MissingFiles,
    int MissingCriticalMods,
    int MissingNonCriticalMods,
    int MissingForbiddenMods,
    int MissingInvalidMods);
