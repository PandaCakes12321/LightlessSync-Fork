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

    internal Func<IReadOnlyList<string>, Xubc7TextureOutputPolicy?> CaptureOutputPolicy(bool allowDownscale)
        => _downscaleService.CaptureXubc7OutputPolicy(allowDownscale);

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

    internal AssetOptimizationJob? ScheduleTexture(
        string hash,
        string filePath,
        IReadOnlyCollection<string> gamePaths,
        bool preserveOriginal,
        AssetProcessingPriority priority,
        CancellationToken token,
        string source)
    {
        if (CollectTexturePaths(gamePaths) is not { } paths)
            return null;

        return ScheduleTexture(hash, filePath, _downscaleService.SelectTextureMap(paths, filePath), priority, token, source, preserveOriginal);
    }

    private AssetOptimizationJob? ScheduleTexture(
        string hash,
        string filePath,
        (string GamePath, TextureMapKind MapKind) selection,
        AssetProcessingPriority priority,
        CancellationToken token,
        string source,
        bool? preserveOriginal = null,
        TextureDownscaleService.DownloadCompression? download = null)
    {
        var (gamePath, mapKind) = selection;
        var decision = _downscaleService.EvaluateScheduleDecision(hash, filePath, gamePath, mapKind);
        if (decision.ShouldSchedule)
        {
            return download is not null
                ? download.Schedule(hash, filePath, gamePath, decision.MapKind, priority, token)
                : _downscaleService.ScheduleDownscaleJob(hash, filePath, gamePath, decision.MapKind, preserveOriginal, token, priority);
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
        return null;
    }

    internal string? FindTextureSourcePath(string hash, Xubc7TextureOutputPolicy? policy)
    {
        if (policy is not { } requested || string.IsNullOrWhiteSpace(hash))
            return null;

        if (_derivedCacheService.FindPreferredXubc7Path(hash, requested) is { } derivedPath)
            return derivedPath;

        if (requested.PreserveFormat)
            return null;

        var cachePath = _fileCacheManager.GetCacheFilePath(hash, "tex");
        return _derivedCacheService.IsCompatibleSourcePath(hash, cachePath, requested) && File.Exists(cachePath) ? cachePath : null;
    }

    internal static (Dictionary<string, List<string>> ReferencesByPath, Dictionary<string, string[]> AliasesByHash) BuildTextureLookup(
        IEnumerable<FileReplacementData> replacements, IReadOnlyDictionary<string, DownloadAssetRequest> assets)
    {
        Dictionary<string, List<string>> lookup = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, DistinctGamePaths> pathsByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in replacements)
        {
            if (replacement is null || string.IsNullOrWhiteSpace(replacement.Hash)
                || !assets.TryGetValue(replacement.Hash, out var asset) || !asset.CanOptimizeTexture)
                continue;

            ref var paths = ref CollectionsMarshal.GetValueRefOrAddDefault(pathsByHash, replacement.Hash, out _);
            foreach (var gamePath in replacement.GamePaths ?? [])
            {
                if (!string.IsNullOrWhiteSpace(gamePath))
                    paths.Add(gamePath);
            }
        }

        Dictionary<string, string[]> texturePathsByHash = new(pathsByHash.Count, StringComparer.OrdinalIgnoreCase);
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
        return (lookup, texturePathsByHash);
    }

    internal void SchedulePendingTexture(
        PendingTextureReference pending,
        Xubc7TextureOutputPolicy? policy,
        AssetProcessingPriority priority,
        CancellationToken token,
        TextureDownscaleService.DownloadCompression? download = null)
    {
        if (policy is not { } requested)
            return;

        string? sourcePath = FindTextureSourcePath(pending.Hash, requested);
        if (sourcePath is null)
        {
            sourcePath = pending.FilePath;
            if ((requested.PreserveFormat && !TextureDerivedCacheService.IsXubc7Path(sourcePath, _fileCacheManager.CacheFolder))
                || !_derivedCacheService.IsCompatibleSourcePath(pending.Hash, sourcePath, requested))
                return;
        }

        var selection = _downscaleService.SelectTextureMap(pending.GamePaths, sourcePath);
        if (AssetPathClassifier.IsTexturePath(selection.GamePath))
            ScheduleTexture(pending.Hash, sourcePath, selection, priority, token, pending.Source, download: download);
    }

    internal TextureDownscaleService.DownloadCompression? TryBeginDownload(string hash, string[] paths, CancellationToken token)
    {
        var (gamePath, mapKind) = ResolveDownloadMapKind(hash, paths);
        return _downscaleService.TryBeginDownloadCompression(hash, gamePath, mapKind, token);
    }

    internal (string GamePath, TextureMapKind MapKind) ResolveDownloadMapKind(string hash, string[] paths)
        => _downscaleService.SelectTextureMap(paths, _fileCacheManager.GetCacheFilePath(hash, "tex"));

    internal readonly record struct PendingTextureReference(string Hash, string FilePath, string Source, string[] GamePaths);

    internal static string[]? CollectTexturePaths(IReadOnlyCollection<string> gamePaths)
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
    private ConcurrentDictionary<string, string>? _pendingMaterials;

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
            (_textureLookup, _texturePathsByHash) = TextureDownloadOptimizationService.BuildTextureLookup(replacements, assets);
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

    private bool HasPendingMaterials => Volatile.Read(ref _pendingMaterials) is not null;

    public void ScheduleTexture(string hash, string filePath, string gamePath, CancellationToken token, string source)
    {
        if (gamePath is not null && AssetPathClassifier.IsTexturePath(gamePath))
            ScheduleDerivedTexture(hash, filePath, token, source);
    }

    public void ScheduleDerivedTexture(string hash, string filePath, CancellationToken token, string source)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing)
            return;
        QueueTexture(hash, filePath, source, token);
    }

    public void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token)
        => TrackStoredFile(hash, filePath, gamePath, token, null);

    internal TextureDownscaleService.DownloadCompression? TryBeginDownload(string hash, CancellationToken token)
        => IsActive && !HasPendingMaterials && _texturePathsByHash.TryGetValue(hash, out var paths)
            && _assets[hash].OutputPolicy is { PreserveFormat: false }
            ? _service.TryBeginDownload(hash, paths, token) : null;

    internal bool CanReplaceOriginal(string hash, TextureDownscaleService.DownloadCompression download)
        => download.CanReplaceOriginal(hash) && IsActive && !HasPendingMaterials
            && _texturePathsByHash.TryGetValue(hash, out var paths)
            && download.MatchesSelection(_service.ResolveDownloadMapKind(hash, paths));

    internal void TrackStoredFile(string hash, string filePath, string gamePath, CancellationToken token,
        TextureDownscaleService.DownloadCompression? download)
    {
        if (token.IsCancellationRequested || !IsActive || !_service.HasEnabledTextureProcessing)
            return;

        var materials = Volatile.Read(ref _pendingMaterials);
        string? materialPath = null;
        materials?.TryGetValue(hash, out materialPath);
        var materialTextures = _service.TrackStoredMaterial(materialPath ?? gamePath, filePath);

        if (AssetPathClassifier.IsTexturePath(gamePath))
            QueueTexture(hash, filePath, "queued", token, download);

        foreach (string texturePath in materialTextures)
        {
            if (!_textureLookup.TryGetValue(TextureMapKindResolver.NormalizeLookupPath(texturePath), out var references))
                continue;

            foreach (string textureHash in references)
            {
                if (_service.FindTextureSourcePath(textureHash, _assets[textureHash].OutputPolicy) is { } sourcePath)
                    QueueTexture(textureHash, sourcePath, "material index", token);
            }
        }

        if (materialPath is not null && materials is not null && materials.TryRemove(hash, out _) && materials.IsEmpty
            && Interlocked.CompareExchange(ref _pendingMaterials, null, materials) == materials)
            Flush(token);
    }

    public void Flush(CancellationToken token)
    {
        if (token.IsCancellationRequested || _pendingTextures is not { IsEmpty: false } textures
            || !_service.HasEnabledTextureProcessing)
            return;

        foreach (var entry in textures)
        {
            if (token.IsCancellationRequested)
                return;

            ScheduleQueuedTexture(entry.Key, token);
        }
    }

    private void ScheduleQueuedTexture(string hash, CancellationToken token)
    {
        if (_pendingTextures is { } textures && textures.TryRemove(hash, out var pending))
            SchedulePendingTexture(pending, token);
    }

    private void SchedulePendingTexture(TextureDownloadOptimizationService.PendingTextureReference pending,
        CancellationToken token, TextureDownscaleService.DownloadCompression? download = null)
    {
        _service.SchedulePendingTexture(pending, _assets[pending.Hash].OutputPolicy, _priority, token, download);
    }

    private void QueueTexture(string hash, string filePath, string source, CancellationToken token,
        TextureDownscaleService.DownloadCompression? download = null)
    {
        if (_pendingTextures is not { } textures || !_texturePathsByHash.TryGetValue(hash, out string[]? paths))
            return;

        TextureDownloadOptimizationService.PendingTextureReference pending = new(hash, filePath, source, paths);
        if (CanDispatchTexture(token))
        {
            if (textures.TryRemove(hash, out var previous) && download is null)
                pending = MergePendingTexture(previous, pending);
            SchedulePendingTexture(pending, token, download);
            return;
        }

        textures.AddOrUpdate(hash, static (_, incoming) => incoming,
            static (_, existing, incoming) => MergePendingTexture(existing, incoming), pending);

        if (CanDispatchTexture(token))
            ScheduleQueuedTexture(hash, token);
    }

    private bool CanDispatchTexture(CancellationToken token)
        => !HasPendingMaterials && !token.IsCancellationRequested && _service.HasEnabledTextureProcessing;

    private static TextureDownloadOptimizationService.PendingTextureReference MergePendingTexture(
        TextureDownloadOptimizationService.PendingTextureReference existing,
        TextureDownloadOptimizationService.PendingTextureReference incoming)
        => incoming with
        {
            FilePath = string.Equals(incoming.FilePath, existing.FilePath, StringComparison.Ordinal) || File.Exists(incoming.FilePath)
                ? incoming.FilePath : existing.FilePath,
            Source = string.Equals(existing.Source, incoming.Source, StringComparison.OrdinalIgnoreCase) ? incoming.Source : "session",
        };
}
