using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.TextureCompression;

public sealed class TextureDownloadOptimizationService
{
    private readonly ILogger<TextureDownloadOptimizationService> _logger;
    private readonly FileCacheManager _fileCacheManager;
    private readonly TextureDerivedCacheService _derivedCacheService;
    private readonly TextureDownscaleService _downscaleService;

    public TextureDownloadOptimizationService(
        ILogger<TextureDownloadOptimizationService> logger,
        FileCacheManager fileCacheManager,
        TextureDerivedCacheService derivedCacheService,
        TextureDownscaleService downscaleService)
    {
        _logger = logger;
        _fileCacheManager = fileCacheManager;
        _derivedCacheService = derivedCacheService;
        _downscaleService = downscaleService;
    }

    internal TextureDownloadOptimizationSession CreateSession(IReadOnlyList<FileReplacementData> replacements,
        bool scheduleTextures, AssetProcessingPriority priority, IReadOnlyDictionary<string, DownloadAssetRequest> assets)
        => new(this, replacements, scheduleTextures, priority, assets);

    internal bool HasEnabledTextureProcessing
        => _downscaleService.HasEnabledTextureProcessing;

    internal Func<IEnumerable<string>, Xubc7TextureOutputPolicy> CaptureOutputPolicy(bool allowDownscale)
    {
        var settings = _downscaleService.CaptureXubc7OutputSettings(allowDownscale);
        return settings.AllowPartial ? paths => _downscaleService.ResolveXubc7OutputPolicy(settings, paths)
            : static _ => Xubc7TextureOutputPolicy.Full;
    }

    internal string? ResolveCachedTexture(string hash, Xubc7TextureOutputPolicy policy)
    {
        if (_fileCacheManager.ResolveDownloadSourcePath(hash, DownloadAssetKind.Texture, null) is { } source)
            return _derivedCacheService.GetPreferredPath(hash, source, policy);
        return _derivedCacheService.TryGetExistingXubc7Path(hash, policy, out var path) ? path : null;
    }

    internal IReadOnlyList<string> TrackStoredMaterial(string gamePath, string filePath)
        => _downscaleService.TrackStoredMaterial(gamePath, filePath);

    internal bool TryTrackCachedMaterial(string hash, string gamePath)
    {
        string? path = _fileCacheManager.GetFileCacheByHash(hash)?.ResolvedFilepath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return false;
        TrackStoredMaterial(gamePath, path);
        return true;
    }

    internal bool ScheduleTexture(
        string hash,
        string filePath,
        IReadOnlyCollection<string> gamePaths,
        bool preserveOriginal,
        AssetProcessingPriority priority,
        CancellationToken token,
        string source)
    {
        if (CollectTexturePaths(gamePaths) is not { } paths)
            return false;

        var (selectedGamePath, mapKind) = _downscaleService.SelectTextureMap(paths, filePath);
        return ScheduleTexture(hash, filePath, selectedGamePath, mapKind, priority, token, source, preserveOriginal);
    }

    private bool ScheduleTexture(
        string hash,
        string filePath,
        string gamePath,
        TextureMapKind? mapKindOverride,
        AssetProcessingPriority priority,
        CancellationToken token,
        string source,
        bool? preserveOriginal = null,
        TextureDownscaleService.DownloadCompression? download = null)
    {
        var decision = _downscaleService.EvaluateScheduleDecision(hash, filePath, gamePath, mapKindOverride);
        if (decision.ShouldSchedule)
        {
            if (download is not null)
                download.Schedule(hash, filePath, gamePath, decision.MapKind, priority, token);
            else if (preserveOriginal is { } preserve)
                _downscaleService.ScheduleDownscale(hash, filePath, gamePath, decision.MapKind, preserve, token, priority);
            else
                _downscaleService.ScheduleDownscale(hash, filePath, gamePath, decision.MapKind, token, priority);
            return true;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Skipping {Source} texture processing for {Hash}; {Reason} ({Decision})",
                source,
                hash,
                decision.Reason,
                decision.Kind);
        }
        return false;
    }

    internal bool TryResolveTextureSourcePath(string hash, Xubc7TextureOutputPolicy policy, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(hash))
            return false;

        var cachePath = _fileCacheManager.GetCacheFilePath(hash, "tex");
        var preferredPath = _derivedCacheService.GetPreferredPath(hash, cachePath, policy);
        if (!string.IsNullOrWhiteSpace(preferredPath)
            && _derivedCacheService.IsCompatibleSourcePath(hash, preferredPath, policy) && File.Exists(preferredPath))
        {
            path = preferredPath;
            return true;
        }

        if (CachePathUtils.LocalPathComparer.Equals(cachePath, preferredPath) || !File.Exists(cachePath))
            return false;

        path = cachePath;
        return true;
    }

    internal static Dictionary<string, List<string>> BuildTextureLookup(
        IEnumerable<FileReplacementData> replacements, IReadOnlyDictionary<string, DownloadAssetRequest> assets, out Dictionary<string, string[]> texturePathsByHash)
    {
        Dictionary<string, List<string>> lookup = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, DistinctGamePaths> pathsByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in replacements)
        {
            if (replacement is null || string.IsNullOrWhiteSpace(replacement.Hash)
                || !assets.TryGetValue(replacement.Hash, out var asset) || !asset.CanUseXubc7)
                continue;

            ref var paths = ref CollectionsMarshal.GetValueRefOrAddDefault(pathsByHash, replacement.Hash, out _);
            foreach (var gamePath in replacement.GamePaths ?? [])
            {
                if (!string.IsNullOrWhiteSpace(gamePath))
                    paths.Add(gamePath);
            }
        }

        texturePathsByHash = new(pathsByHash.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, paths) in pathsByHash)
        {
            string[] aliases = paths.ToArray();
            texturePathsByHash.Add(hash, aliases);
            foreach (var path in aliases)
            {
                var normalized = TextureMapKindResolver.NormalizeLookupPath(path);
                if (string.IsNullOrEmpty(normalized))
                    continue;
                if (!lookup.TryGetValue(normalized, out var references))
                    lookup[normalized] = references = [];
                if (references.Count == 0 || !string.Equals(references[^1], hash, StringComparison.OrdinalIgnoreCase))
                    references.Add(hash);
            }
        }
        return lookup;
    }

    internal void SchedulePendingTexture(
        PendingTextureReference pending,
        Xubc7TextureOutputPolicy policy,
        AssetProcessingPriority priority,
        CancellationToken token,
        TextureDownscaleService.DownloadCompression? download = null)
    {
        if (!TryResolveTextureSourcePath(pending.Hash, policy, out var sourcePath))
        {
            sourcePath = pending.FilePath;
            if (!_derivedCacheService.IsCompatibleSourcePath(pending.Hash, sourcePath, policy))
                return;
        }

        var (gamePath, mapKind) = _downscaleService.SelectTextureMap(pending.GamePaths, sourcePath);
        if (AssetPathClassifier.IsTexturePath(gamePath))
            ScheduleTexture(pending.Hash, sourcePath, gamePath, mapKind, priority, token, pending.Source, download: download);
    }

    internal TextureDownscaleService.DownloadCompression? TryBeginDownload(string hash, string[] paths, CancellationToken token)
    {
        var (gamePath, mapKind) = ResolveDownloadMapKind(hash, paths);
        return _downscaleService.TryBeginDownloadCompression(hash, gamePath, mapKind, token);
    }

    internal (string GamePath, TextureMapKind MapKind) ResolveDownloadMapKind(string hash, string[] paths)
        => _downscaleService.SelectTextureMap(paths, _fileCacheManager.GetCacheFilePath(hash, "tex"));

    internal readonly record struct PendingTextureReference(string Hash, string FilePath, string Source, string[] GamePaths)
    {
        public static PendingTextureReference? Create(string hash, string filePath, IReadOnlyCollection<string> gamePaths, string source)
            => CollectTexturePaths(gamePaths) is { } paths ? new(hash, filePath, source, paths) : null;
    }

    private static string[]? CollectTexturePaths(IReadOnlyCollection<string> gamePaths)
    {
        string? firstPath = null;
        HashSet<string>? seen = null;
        List<string>? paths = null;
        foreach (var path in gamePaths)
        {
            if (AssetPathClassifier.IsEffectTexturePath(path))
                return null;
            if (path is null || !AssetPathClassifier.IsTexturePath(path))
                continue;

            if (firstPath is null)
            {
                firstPath = path;
                continue;
            }

            if (seen is null && string.Equals(firstPath, path, StringComparison.OrdinalIgnoreCase))
                continue;

            seen ??= new(StringComparer.OrdinalIgnoreCase) { firstPath };
            if (seen.Add(path))
                (paths ??= [firstPath]).Add(path);
        }
        return firstPath is null ? null : paths?.ToArray() ?? [firstPath];
    }
}

public sealed class TextureDownloadOptimizationSession
{
    private readonly TextureDownloadOptimizationService _service;
    private readonly IReadOnlyDictionary<string, List<string>> _textureLookup;
    private readonly AssetProcessingPriority _priority;
    private readonly IReadOnlyDictionary<string, DownloadAssetRequest> _assets;
    private readonly IReadOnlyDictionary<string, string[]> _texturePathsByHash;
    private readonly ConcurrentDictionary<string, TextureDownloadOptimizationService.PendingTextureReference>? _pendingTextures;
    private readonly ConcurrentDictionary<string, string>? _pendingMaterials;

    internal TextureDownloadOptimizationSession(
        TextureDownloadOptimizationService service,
        IEnumerable<FileReplacementData> replacements,
        bool scheduleTextures,
        AssetProcessingPriority priority,
        IReadOnlyDictionary<string, DownloadAssetRequest> assets)
    {
        _service = service;
        _priority = priority;
        if (scheduleTextures)
        {
            _textureLookup = TextureDownloadOptimizationService.BuildTextureLookup(replacements, assets, out var paths);
            _texturePathsByHash = paths;
        }
        else
        {
            _textureLookup = ReadOnlyDictionary<string, List<string>>.Empty;
            _texturePathsByHash = ReadOnlyDictionary<string, string[]>.Empty;
        }
        _assets = assets;
        if (_textureLookup.Count == 0)
            return;

        _pendingTextures = new(StringComparer.OrdinalIgnoreCase);
        foreach (FileReplacementData replacement in replacements)
        {
            string? materialPath = replacement?.GamePaths?.FirstOrDefault(TextureMaterialLookupService.IsMaterialPath);
            if (materialPath is not null && !string.IsNullOrWhiteSpace(replacement!.Hash)
                && !service.TryTrackCachedMaterial(replacement.Hash, materialPath) && assets.ContainsKey(replacement.Hash))
                (_pendingMaterials ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(replacement.Hash, materialPath);
        }
    }

    private bool IsActive => _pendingTextures is not null;

    private bool HasPendingMaterials => _pendingMaterials is { IsEmpty: false };

    public void ScheduleTexture(string hash, string filePath, string gamePath, CancellationToken token, string source)
    {
        if (!token.IsCancellationRequested && IsActive && _service.HasEnabledTextureProcessing && AssetPathClassifier.IsTexturePath(gamePath))
        {
            AddPendingTexture(hash, filePath, source);
            FlushReady(token);
        }
    }

    public void ScheduleDerivedTexture(string hash, string filePath, CancellationToken token, string source)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing)
            return;
        AddPendingTexture(hash, filePath, source);
        FlushReady(token);
    }

    public void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token)
        => TrackStoredFile(hash, filePath, gamePath, token, null);

    internal TextureDownscaleService.DownloadCompression? TryBeginDownload(string hash, CancellationToken token)
        => IsActive && !HasPendingMaterials && _texturePathsByHash.TryGetValue(hash, out var paths)
            ? _service.TryBeginDownload(hash, paths, token) : null;

    internal bool CanReplaceOriginal(string hash, TextureDownscaleService.DownloadCompression download)
        => download.CanReplaceOriginal(hash) && IsActive && !HasPendingMaterials
            && _texturePathsByHash.TryGetValue(hash, out var paths)
            && download.MatchesSelection(_service.ResolveDownloadMapKind(hash, paths));

    internal void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token,
        TextureDownscaleService.DownloadCompression? download)
    {
        if (token.IsCancellationRequested || _pendingTextures is not { } textures || !_service.HasEnabledTextureProcessing)
            return;

        string? materialPath = null;
        _pendingMaterials?.TryGetValue(hash, out materialPath);
        var materialTextures = _service.TrackStoredMaterial(materialPath ?? gamePath, filePath);

        if (AssetPathClassifier.IsTexturePath(gamePath))
        {
            if (download is not null && !HasPendingMaterials && _texturePathsByHash.TryGetValue(hash, out var paths))
            {
                textures.TryRemove(hash, out _);
                SchedulePendingTexture(new(hash, filePath, "queued", paths), token, download);
            }
            else
                AddPendingTexture(hash, filePath, "queued");
        }
        foreach (string texturePath in materialTextures)
        {
            if (!_textureLookup.TryGetValue(TextureMapKindResolver.NormalizeLookupPath(texturePath), out var references))
                continue;

            foreach (string textureHash in references)
            {
                Xubc7TextureOutputPolicy policy = _assets[textureHash].OutputPolicy;
                if (_service.TryResolveTextureSourcePath(textureHash, policy, out string sourcePath))
                    AddPendingTexture(textureHash, sourcePath, "material index");
            }
        }

        if (materialPath is not null)
            _pendingMaterials?.TryRemove(hash, out _);
        FlushReady(token);
    }

    private void FlushReady(CancellationToken token)
    {
        if (!HasPendingMaterials)
            Flush(token);
    }

    public void Flush(CancellationToken token)
    {
        if (token.IsCancellationRequested || _pendingTextures is not { IsEmpty: false } textures
            || !_service.HasEnabledTextureProcessing)
            return;

        foreach (var hash in textures.SnapshotKeys())
        {
            if (token.IsCancellationRequested)
                return;

            if (!textures.TryRemove(hash, out var pending))
                continue;

            SchedulePendingTexture(pending, token);
        }
    }

    private void SchedulePendingTexture(TextureDownloadOptimizationService.PendingTextureReference pending,
        CancellationToken token, TextureDownscaleService.DownloadCompression? download = null)
    {
        _service.SchedulePendingTexture(pending, _assets[pending.Hash].OutputPolicy, _priority, token, download);
    }

    private void AddPendingTexture(string hash, string filePath, string source)
    {
        if (!_texturePathsByHash.TryGetValue(hash, out string[]? paths))
            return;
        TextureDownloadOptimizationService.PendingTextureReference pending = new(hash, filePath, source, paths);
        _pendingTextures?.AddOrUpdate(hash, static (_, incoming) => incoming,
            static (_, existing, incoming) => incoming with
            {
                FilePath = string.Equals(incoming.FilePath, existing.FilePath, StringComparison.Ordinal) || File.Exists(incoming.FilePath)
                    ? incoming.FilePath : existing.FilePath,
                Source = string.Equals(existing.Source, incoming.Source, StringComparison.OrdinalIgnoreCase) ? incoming.Source : "session",
            }, pending);
    }
}
