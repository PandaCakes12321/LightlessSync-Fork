using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Penumbra.GameData.Files.Materials;
using System.Collections.Immutable;

namespace LightlessSync.Services.TextureCompression;

public sealed class TextureMaterialLookupService
{
    private readonly ILogger<TextureMaterialLookupService> _logger;
    private readonly IDataManager _dataManager;
    private readonly Lock _sync = new();
    private readonly OrderedDictionary<MaterialCandidate, CachedMaterialMap> _materialMapCache = new();
    private readonly OrderedDictionary<string, CachedDirectoryMaterials> _directoryMaterialCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly OrderedDictionary<string, TrackedMaterialSource> _trackedMaterialSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, TextureMapKind>> _trackedTextureKinds = new(StringComparer.OrdinalIgnoreCase);
    private long _trackedMaterialRemovalRevision;

    private const int MaterialMapCacheLimit = 512;
    private const int DirectoryMaterialCacheLimit = 128;
    private const int TrackedMaterialSourceLimit = 512;
    private static readonly long MissingDirectoryWriteTicks = DateTime.FromFileTimeUtc(0).Ticks;

    public TextureMaterialLookupService(ILogger<TextureMaterialLookupService> logger, IDataManager dataManager)
    {
        _logger = logger;
        _dataManager = dataManager;
    }

    public IReadOnlyList<string> TrackStoredMaterial(string? gamePath, string? localMaterialPath)
        => TrackMaterialSource(gamePath, localMaterialPath)?.TexturePaths ?? [];

    private TrackedMaterialSource? TrackMaterialSource(string? gamePath, string? localMaterialPath)
    {
        if (string.IsNullOrWhiteSpace(localMaterialPath)
            || (!IsMaterialPath(gamePath) && !IsMaterialPath(localMaterialPath)))
            return null;

        var candidate = MaterialCandidate.Local(localMaterialPath);
        long removalRevision = Volatile.Read(ref _trackedMaterialRemovalRevision);
        bool wasPresent = TryGetMaterialVersion(candidate, out var version);
        if (wasPresent)
        {
            lock (_sync)
            {
                if (_trackedMaterialSources.TryGetValue(candidate.Path, out var tracked) && tracked.Version == version)
                    return tracked;
            }
        }

        var entries = wasPresent ? GetMaterialMap(candidate, version) : [];
        lock (_sync)
        {
            bool isTracked = _trackedMaterialSources.TryGetValue(candidate.Path, out var tracked);
            if (wasPresent && isTracked && tracked.Version == version)
                return tracked;

            if (isTracked || removalRevision != _trackedMaterialRemovalRevision)
            {
                // A competing registration can replace the source or remove it from the index.
                if (!TryGetMaterialVersion(candidate, out var currentVersion))
                {
                    entries = [];
                }
                else
                {
                    if (isTracked && tracked.Version == currentVersion)
                        return tracked;
                    if (!wasPresent || version != currentVersion)
                        return null;
                }
            }

            return StoreTrackedMaterialSourceLocked(candidate.Path, version, entries);
        }
    }

    internal bool TryGetTrackedKind(string normalizedGamePath, out TextureMapKind kind)
    {
        kind = TextureMapKind.Unknown;
        if (string.IsNullOrEmpty(normalizedGamePath))
            return false;

        lock (_sync)
        {
            if (!_trackedTextureKinds.TryGetValue(normalizedGamePath, out var sources) || sources.Count == 0)
                return false;

            foreach (var sourceKind in sources.Values)
            {
                if (kind == TextureMapKind.Unknown)
                {
                    kind = sourceKind;
                    continue;
                }

                if (kind != sourceKind)
                {
                    kind = TextureMapKind.Unknown;
                    return false;
                }
            }

            return kind != TextureMapKind.Unknown;
        }
    }

    internal MaterialCandidate[] GetDirectoryMaterialCandidates(string textureDirectory)
    {
        long versionTicks;
        try
        {
            versionTicks = Directory.GetLastWriteTimeUtc(textureDirectory).Ticks;
            if (versionTicks == MissingDirectoryWriteTicks && !Directory.Exists(textureDirectory))
                return [];
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to inspect material directory {Path}", textureDirectory);
            return [];
        }

        lock (_sync)
        {
            if (_directoryMaterialCache.TryGetValue(textureDirectory, out var cached)
                && cached.VersionTicks == versionTicks)
                return cached.Candidates;
        }

        MaterialCandidate[] candidates;
        try
        {
            candidates = Directory.EnumerateFiles(textureDirectory, "*.mtrl").Select(MaterialCandidate.Local).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enumerate material candidates for {Path}", textureDirectory);
            return [];
        }

        lock (_sync)
        {
            _directoryMaterialCache[textureDirectory] = new CachedDirectoryMaterials(versionTicks, candidates);
            TrimOldest(_directoryMaterialCache, DirectoryMaterialCacheLimit);
        }

        return candidates;
    }

    internal bool TryInferKind(MaterialCandidate candidate, string normalizedGamePath, ReadOnlySpan<char> fileName, out TextureMapKind kind)
        => TryInferKind(GetMaterialMap(candidate), normalizedGamePath, fileName, out kind);

    internal static bool TryInferKind(
        ImmutableArray<MaterialMapEntry> entries, string normalizedGamePath, ReadOnlySpan<char> fileName, out TextureMapKind kind)
    {
        kind = TextureMapKind.Unknown;
        bool matchFileName = !fileName.IsEmpty;

        foreach (var entry in entries)
        {
            if (string.Equals(entry.TexturePath, normalizedGamePath, StringComparison.OrdinalIgnoreCase))
            {
                kind = entry.Kind;
                return true;
            }

            if (matchFileName && fileName.Equals(entry.FileName.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                kind = entry.Kind;
                matchFileName = false;
            }
        }

        return kind != TextureMapKind.Unknown;
    }

    internal ImmutableArray<MaterialMapEntry> GetMaterialMap(MaterialCandidate candidate)
    {
        if (TryGetMaterialVersion(candidate, out var version))
            return GetMaterialMap(candidate, version);

        lock (_sync)
            _materialMapCache.Remove(candidate);
        return [];
    }

    private ImmutableArray<MaterialMapEntry> GetMaterialMap(MaterialCandidate candidate, MaterialVersion version)
    {
        lock (_sync)
        {
            if (_materialMapCache.TryGetValue(candidate, out var cached) && cached.Version == version)
                return cached.Entries;
        }

        ImmutableArray<MaterialMapEntry> entries = [];
        try
        {
            byte[]? data = candidate.Source == MaterialSource.Game
                ? _dataManager.GetFile(candidate.Path)?.Data
                : File.ReadAllBytes(candidate.Path);
            if (data is { Length: > 0 })
            {
                var material = new MtrlFile(data);
                if (material.Valid)
                    entries = ExtractMaterialMap(material);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load material {Path}", candidate.Path);
            return [];
        }

        lock (_sync)
        {
            _materialMapCache[candidate] = new CachedMaterialMap(version, entries);
            TrimOldest(_materialMapCache, MaterialMapCacheLimit);
        }

        return entries;
    }

    private TrackedMaterialSource? StoreTrackedMaterialSourceLocked(
        string sourcePath, MaterialVersion version, ImmutableArray<MaterialMapEntry> entries)
    {
        bool removed = RemoveTrackedMaterialSourceLocked(sourcePath);
        if (entries.IsEmpty)
        {
            // A read may still be in progress even if this source was never registered.
            if (!removed)
                Interlocked.Increment(ref _trackedMaterialRemovalRevision);
            return null;
        }

        var texturePaths = ImmutableArray.CreateBuilder<string>(entries.Length);
        foreach (var entry in entries)
        {
            if (!_trackedTextureKinds.TryGetValue(entry.TexturePath, out var sources))
                _trackedTextureKinds[entry.TexturePath] = sources = new Dictionary<string, TextureMapKind>(StringComparer.OrdinalIgnoreCase);

            if (sources.TryAdd(sourcePath, entry.Kind))
                texturePaths.Add(entry.TexturePath);
            else
                sources[sourcePath] = entry.Kind;
        }

        var tracked = new TrackedMaterialSource(version, texturePaths.DrainToImmutable());
        _trackedMaterialSources[sourcePath] = tracked;
        while (_trackedMaterialSources.Count > TrackedMaterialSourceLimit)
            RemoveTrackedMaterialSourceLocked(_trackedMaterialSources.GetAt(0).Key);
        return tracked;
    }

    private bool RemoveTrackedMaterialSourceLocked(string sourcePath)
    {
        if (!_trackedMaterialSources.Remove(sourcePath, out var tracked))
            return false;

        Interlocked.Increment(ref _trackedMaterialRemovalRevision);
        foreach (var texturePath in tracked.TexturePaths)
        {
            if (!_trackedTextureKinds.TryGetValue(texturePath, out var sources))
                continue;

            sources.Remove(sourcePath);
            if (sources.Count == 0)
                _trackedTextureKinds.Remove(texturePath);
        }
        return true;
    }

    private static ImmutableArray<MaterialMapEntry> ExtractMaterialMap(MtrlFile material)
    {
        List<MaterialMapEntry> entries = [];
        foreach (var sampler in material.ShaderPackage.Samplers)
        {
            if (!TextureMapKindResolver.TryMapSamplerId(sampler.SamplerId, out var kind))
                continue;

            if (!TextureMapKindResolver.TryResolveTexturePath(material, sampler.TextureIndex, out var texturePath))
                continue;

            texturePath = TextureMapKindResolver.NormalizeLookupPath(texturePath);
            if (string.IsNullOrEmpty(texturePath))
                continue;

            entries.Add(new MaterialMapEntry(texturePath, Path.GetFileName(texturePath), kind));
        }

        return [.. entries];
    }

    private static void TrimOldest<TKey, TValue>(OrderedDictionary<TKey, TValue> cache, int limit)
        where TKey : notnull
    {
        while (cache.Count > limit)
            cache.RemoveAt(0);
    }

    private static bool TryGetMaterialVersion(MaterialCandidate candidate, out MaterialVersion version)
    {
        version = default;
        if (candidate.Source == MaterialSource.Game)
            return true;

        try
        {
            var info = new FileInfo(candidate.Path);
            if (!info.Exists || info.Length <= 0)
                return false;

            version = new MaterialVersion(info.LastWriteTimeUtc.Ticks, info.Length);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetFullPathOrSelf(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    internal static bool IsMaterialPath(string? path)
        => !string.IsNullOrWhiteSpace(path)
            && path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);

    internal readonly record struct MaterialCandidate(string Path, MaterialSource Source)
    {
        public static MaterialCandidate Game(string path) => new(path, MaterialSource.Game);
        public static MaterialCandidate Local(string path) => new(GetFullPathOrSelf(path), MaterialSource.Local);

        public bool Equals(MaterialCandidate other)
            => Source == other.Source
                && string.Equals(Path ?? string.Empty, other.Path ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => HashCode.Combine(Source, StringComparer.OrdinalIgnoreCase.GetHashCode(Path ?? string.Empty));
    }

    internal enum MaterialSource
    {
        Game,
        Local
    }

    internal readonly record struct MaterialMapEntry(string TexturePath, string FileName, TextureMapKind Kind);
    private readonly record struct MaterialVersion(long LastWriteTicks, long Length);
    private readonly record struct CachedMaterialMap(MaterialVersion Version, ImmutableArray<MaterialMapEntry> Entries);
    private readonly record struct CachedDirectoryMaterials(long VersionTicks, MaterialCandidate[] Candidates);
    private readonly record struct TrackedMaterialSource(MaterialVersion Version, IReadOnlyList<string> TexturePaths);
}
