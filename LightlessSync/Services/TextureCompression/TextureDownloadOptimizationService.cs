using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;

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
        var entry = _fileCacheManager.GetDownloadFileByHash(hash, DownloadAssetKind.Texture);
        if (entry is not null)
            return _derivedCacheService.GetPreferredPath(hash, entry.ResolvedFilepath, policy);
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
        PendingTextureReference? pending = PendingTextureReference.Create(hash, filePath, gamePaths, source);

        if (pending is null)
            return false;

        var (selectedGamePath, mapKind) = _downscaleService.SelectTextureMap(pending.Value.GamePaths, filePath);
        var decision = _downscaleService.EvaluateScheduleDecision(hash, filePath, selectedGamePath, mapKind);
        if (!decision.ShouldSchedule)
            return false;

        _downscaleService.ScheduleDownscale(hash, filePath, selectedGamePath, decision.MapKind, preserveOriginal, token, priority);
        return true;
    }

    private void ScheduleTexture(
        string hash,
        string filePath,
        string gamePath,
        TextureMapKind? mapKindOverride,
        AssetProcessingPriority priority,
        CancellationToken token,
        string source,
        TextureDownscaleService.DownloadCompression? download = null)
    {
        if (!AssetPathClassifier.IsTexturePath(gamePath))
            return;

        var decision = _downscaleService.EvaluateScheduleDecision(hash, filePath, gamePath, mapKindOverride);
        if (decision.ShouldSchedule)
        {
            if (download is not null)
            {
                download.Schedule(hash, filePath, gamePath, decision.MapKind, priority, token);
                return;
            }
            _downscaleService.ScheduleDownscale(
                hash,
                filePath,
                gamePath,
                decision.MapKind,
                token,
                priority);
            return;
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

        if (!File.Exists(cachePath))
            return false;

        path = cachePath;
        return true;
    }

    internal static Dictionary<string, List<string>> BuildTextureLookup(
        IEnumerable<FileReplacementData> replacements, IReadOnlyDictionary<string, DownloadAssetRequest> assets, out Dictionary<string, string[]> texturePathsByHash)
    {
        Dictionary<string, List<string>> lookup = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> pathsByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in replacements)
        {
            if (replacement is null || string.IsNullOrWhiteSpace(replacement.Hash)
                || !assets.TryGetValue(replacement.Hash, out var asset) || !asset.CanUseXubc7)
                continue;

            if (!pathsByHash.TryGetValue(replacement.Hash, out var hashPaths))
                pathsByHash[replacement.Hash] = hashPaths = new(StringComparer.OrdinalIgnoreCase);
            foreach (var gamePath in replacement.GamePaths ?? [])
            {
                if (!string.IsNullOrWhiteSpace(gamePath))
                    hashPaths.Add(gamePath);
            }
        }

        texturePathsByHash = pathsByHash.ToDictionary(static entry => entry.Key, static entry => entry.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, paths) in texturePathsByHash)
        {
            foreach (var path in paths)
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
        var sourcePath = TryResolveTextureSourcePath(pending.Hash, policy, out var resolvedPath)
            ? resolvedPath
            : pending.FilePath;
        if (!_derivedCacheService.IsCompatibleSourcePath(pending.Hash, sourcePath, policy))
            return;

        var (gamePath, mapKind) = _downscaleService.SelectTextureMap(pending.GamePaths, sourcePath);
        ScheduleTexture(pending.Hash, sourcePath, gamePath, mapKind, priority, token, pending.Source, download);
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
        {
            string? firstPath = null;
            HashSet<string>? seen = null;
            List<string>? paths = null;
            foreach (string gamePath in gamePaths)
            {
                if (AssetPathClassifier.IsEffectTexturePath(gamePath))
                    return null;
                if (!AssetPathClassifier.IsTexturePath(gamePath))
                    continue;

                if (firstPath is null)
                {
                    firstPath = gamePath;
                    continue;
                }

                seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase) { firstPath };
                if (seen.Add(gamePath))
                    (paths ??= [firstPath]).Add(gamePath);
            }

            return firstPath is null ? null : new PendingTextureReference(hash, filePath, source, paths?.ToArray() ?? [firstPath]);
        }

    }
}

public sealed class TextureDownloadOptimizationSession
{
    private readonly TextureDownloadOptimizationService _service;
    private readonly IReadOnlyDictionary<string, List<string>> _textureLookup;
    private readonly AssetProcessingPriority _priority;
    private readonly IReadOnlyDictionary<string, DownloadAssetRequest> _assets;
    private readonly IReadOnlyDictionary<string, string[]> _texturePathsByHash;
    private readonly ConcurrentDictionary<string, TextureDownloadOptimizationService.PendingTextureReference> _pendingTextures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _pendingMaterials = new(StringComparer.OrdinalIgnoreCase);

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
        if (!IsActive)
            return;

        foreach (FileReplacementData replacement in replacements)
        {
            string? materialPath = replacement?.GamePaths?.FirstOrDefault(TextureMaterialLookupService.IsMaterialPath);
            if (materialPath is not null && !string.IsNullOrWhiteSpace(replacement!.Hash)
                && !service.TryTrackCachedMaterial(replacement.Hash, materialPath) && assets.ContainsKey(replacement.Hash))
                _pendingMaterials.TryAdd(replacement.Hash, materialPath);
        }
    }

    private bool IsActive => _textureLookup.Count > 0;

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
        => IsActive && _pendingMaterials.IsEmpty && _texturePathsByHash.TryGetValue(hash, out var paths)
            ? _service.TryBeginDownload(hash, paths, token) : null;

    internal bool CanReplaceOriginal(string hash, TextureDownscaleService.DownloadCompression download)
        => download.CanReplaceOriginal(hash) && IsActive && _pendingMaterials.IsEmpty
            && _texturePathsByHash.TryGetValue(hash, out var paths)
            && download.MatchesSelection(_service.ResolveDownloadMapKind(hash, paths));

    internal void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token,
        TextureDownscaleService.DownloadCompression? download)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing)
            return;

        _pendingMaterials.TryGetValue(hash, out var materialPath);
        var materialTextures = _service.TrackStoredMaterial(materialPath ?? gamePath, filePath);

        if (AssetPathClassifier.IsTexturePath(gamePath))
        {
            if (download is not null && _pendingMaterials.IsEmpty && _texturePathsByHash.TryGetValue(hash, out var paths))
            {
                _pendingTextures.TryRemove(hash, out _);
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
            _pendingMaterials.TryRemove(hash, out _);
        FlushReady(token);
    }

    private void FlushReady(CancellationToken token)
    {
        if (_pendingMaterials.IsEmpty)
            Flush(token);
    }

    public void Flush(CancellationToken token)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing || _pendingTextures.Count == 0)
            return;

        foreach (var hash in _pendingTextures.SnapshotKeys())
        {
            if (token.IsCancellationRequested)
                return;

            if (!_pendingTextures.TryRemove(hash, out var pending))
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
        _pendingTextures.AddOrUpdate(hash, pending, (_, existing) => pending with
        {
            FilePath = File.Exists(filePath) ? filePath : existing.FilePath,
            Source = string.Equals(existing.Source, source, StringComparison.OrdinalIgnoreCase) ? source : "session",
        });
    }
}
