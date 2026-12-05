using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using System.Collections.Concurrent;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal enum PairAssetResolutionStatus
{
    Pending,
    Resolved,
    Missing,
    Forbidden,
    Invalid,
}

internal readonly record struct DownloadCacheSources((string Path, FileGenerationSnapshot File)? Original, DownloadedTextureCandidates Textures);

internal sealed class PairAssetResolutionGroup(string hash)
{
    private DownloadAssetKind _kind;

    public List<PairAssetResolutionWorkItem> Items { get; } = [];
    public FileReplacementData Download { get; } = new() { Hash = hash };
    public PairAssetHashResolutionState State { get; } = new();
    public int MissingCount;
    public int ForbiddenCount;
    public DownloadCacheSources? CachedSources { get; set; }
    public bool HasEffectTexture => _kind == DownloadAssetKind.EffectTexture;
    public DownloadAssetKind SourceKind => _kind.SourceKind(RequiresOriginal);
    public bool RequiresOriginal { get; private set; }

    public string StorageExtension { get; private set; } = string.Empty;

    public void Add(PairAssetResolutionWorkItem item, bool useOriginal)
    {
        Items.Add(item);
        RequiresOriginal |= useOriginal;
    }

    public void CompleteGamePaths()
    {
        var paths = new string[Items.Count];
        for (int i = 0; i < paths.Length; i++)
            paths[i] = Items[i].GamePath;
        Download.GamePaths = paths;
        _kind = AssetPathClassifier.GetDownloadKind(paths, out _);
        StorageExtension = Items[0].GamePathExtension;
        var fixedExtension = _kind.FixedStorageExtension(RequiresOriginal);
        if (fixedExtension is not null && !StorageExtension.AsSpan().TrimStart('.').SequenceEqual(fixedExtension))
            StorageExtension = "." + fixedExtension;
        else if (StorageExtension.Length == 0)
            StorageExtension = ".bin";
    }
}

internal sealed class PairAssetHashResolutionState
{
    private Dictionary<string, string?>? _actualCachePathsByExtension;
    private Dictionary<string, bool>? _pathExistence;
    private Dictionary<string, string>? _preferredResolvedPathsByKey;

    public string? SourcePath { get; set; }
    public string? DerivedTexturePath { get; set; }
    private (string Path, string Extension)? _pendingRecovery;
    public string? PendingRecoveryPath => _pendingRecovery?.Path;
    public Xubc7TextureOutputPolicy TexturePolicy { get; private set; }

    public void BeginResolutionPass(Xubc7TextureOutputPolicy texturePolicy)
    {
        TexturePolicy = texturePolicy;
        SourcePath = null;
        DerivedTexturePath = null;
        _pendingRecovery = null;
        _actualCachePathsByExtension?.Clear();
        _pathExistence?.Clear();
        _preferredResolvedPathsByKey?.Clear();
    }

    public bool PathExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var paths = _pathExistence ??= new(CachePathUtils.LocalPathComparer);
        if (paths.TryGetValue(path, out var exists))
        {
            return exists;
        }

        exists = File.Exists(path);
        paths[path] = exists;
        return exists;
    }

    public string? GetVerifiedCachePath(PairAssetResolutionWorkItem item, FileCacheManager files, string storageExtension)
    {
        var extension = item.GamePathExtension;
        if (string.IsNullOrWhiteSpace(item.Hash))
            return null;

        if (!string.Equals(storageExtension, extension, CachePathUtils.LocalPathComparison))
        {
            var stored = GetOrQueue(storageExtension);
            if (stored is not null || _pendingRecovery.HasValue)
                return stored;
        }
        return extension.Length == 0 ? null : GetOrQueue(extension);

        string? GetOrQueue(string suffix)
        {
            var paths = _actualCachePathsByExtension ??= new(CachePathUtils.LocalPathComparer);
            if (paths.TryGetValue(suffix, out var cached))
                return cached;
            if (!_pendingRecovery.HasValue)
            {
                var candidate = files.ResolveBestCachePathByHash(item.Hash, suffix, includeDerivedCacheEntries: false);
                if (candidate is null)
                    paths[suffix] = null;
                else
                    _pendingRecovery = (candidate, suffix);
            }
            return null;
        }
    }

    public void CompleteRecovery(FileGenerationSnapshot? verified)
    {
        var (path, suffix) = _pendingRecovery!.Value;
        _actualCachePathsByExtension![suffix] = verified?.IsCurrent(path) == true ? path : null;
        _pendingRecovery = null;
        _pathExistence?.Clear();
    }

    public string? GetPreferredResolvedPath(string key)
    {
        if (_preferredResolvedPathsByKey is null || !_preferredResolvedPathsByKey.TryGetValue(key, out var path))
            return null;
        if (PathExists(path))
            return path;
        _preferredResolvedPathsByKey.Remove(key);
        return null;
    }

    public void TrackPreferredResolvedPath(string key, string path)
        => (_preferredResolvedPathsByKey ??= new(StringComparer.OrdinalIgnoreCase))[key] = path;
}

internal sealed class PairAssetResolutionWorkItem
{
    public PairAssetResolutionWorkItem(
        int sequence,
        ObjectKind objectKind,
        string gamePath,
        string hash,
        string fileSwapPath,
        PairAssetResolutionStatus status)
    {
        Sequence = sequence;
        ObjectKind = objectKind;
        GamePath = gamePath;
        GamePathExtension = Path.GetExtension(gamePath);
        IsTexturePath = AssetPathClassifier.IsTexturePath(gamePath);
        IsModelPath = AssetPathClassifier.IsModelPath(gamePath);
        Hash = hash;
        FileSwapPath = fileSwapPath;
        Status = status;
        ResolvedPath = status == PairAssetResolutionStatus.Resolved && !string.IsNullOrWhiteSpace(fileSwapPath)
            ? fileSwapPath
            : string.Empty;
    }

    public int Sequence { get; }
    public ObjectKind ObjectKind { get; }
    public string GamePath { get; }
    public string GamePathExtension { get; }
    public bool IsTexturePath { get; }
    public bool IsModelPath { get; }
    public string Hash { get; }
    public string FileSwapPath { get; }
    public PairAssetResolutionStatus Status { get; set; }
    public string ResolvedPath { get; set; }
    public bool IsFileSwap => !string.IsNullOrWhiteSpace(FileSwapPath);
    public bool NeedsResolution => !IsFileSwap && (Status == PairAssetResolutionStatus.Pending || Status == PairAssetResolutionStatus.Missing);
}

internal sealed class PairAssetResolutionSession
{
    private readonly Dictionary<string, PairAssetResolutionGroup> _groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string GamePath, string? Hash), string> _resolvedModdedPaths = new();
    private string? _cacheFolder;
    private int _hashlessMissingOrInvalidCount;
    private int _hashlessForbiddenCount;

    public PairAssetResolutionSession(Guid applicationBase, List<PairAssetResolutionWorkItem> workItems,
        IReadOnlySet<string> originalTextureHashes, IReadOnlySet<string> originalModelHashes)
    {
        ApplicationBase = applicationBase;
        OriginalTextureHashes = originalTextureHashes;
        OriginalModelHashes = originalModelHashes;

        foreach (var workItem in workItems)
        {
            if (!workItem.IsFileSwap)
            {
                if (string.IsNullOrWhiteSpace(workItem.Hash))
                    HashlessWorkItems.Add(workItem);
                else
                {
                    if (!_groups.TryGetValue(workItem.Hash, out var group))
                    {
                        group = new(workItem.Hash);
                        _groups.Add(workItem.Hash, group);
                    }
                    group.Add(workItem, ShouldUseOriginalAsset(workItem));
                }
                ApplyStateDelta(workItem, workItem.Status, 1);
            }
            if (workItem.Status == PairAssetResolutionStatus.Resolved && !string.IsNullOrWhiteSpace(workItem.ResolvedPath))
            {
                _resolvedModdedPaths[(workItem.GamePath, workItem.IsFileSwap ? null : workItem.Hash)] = workItem.ResolvedPath;
            }
        }

        foreach (var group in _groups.Values)
            group.CompleteGamePaths();
    }

    public Guid ApplicationBase { get; }
    public IReadOnlyDictionary<string, PairAssetResolutionGroup> Groups => _groups;
    public List<PairAssetResolutionWorkItem> HashlessWorkItems { get; } = [];
    public IReadOnlySet<string> OriginalTextureHashes { get; }
    public IReadOnlySet<string> OriginalModelHashes { get; }
    public bool AllowTextureDownscale { get; init; } = true;
    public int ResolvedPathCount => _resolvedModdedPaths.Count;

    public void SetCacheFolder(string cacheFolder)
    {
        var previous = _cacheFolder;
        _cacheFolder = cacheFolder;
        if (previous is null || CachePathUtils.LocalPathComparer.Equals(previous, cacheFolder))
            return;

        foreach (var group in _groups.Values)
        {
            group.CachedSources = null;
            foreach (var item in group.Items)
                if (item.Status == PairAssetResolutionStatus.Resolved && CachePathUtils.IsCacheManagedPath(item.ResolvedPath, previous))
                    SetWorkItemState(item, PairAssetResolutionStatus.Pending, string.Empty);
        }
    }

    public bool ShouldUseOriginalAsset(PairAssetResolutionWorkItem workItem)
    {
        return workItem.IsTexturePath
            ? OriginalTextureHashes.Contains(workItem.Hash)
            : workItem.IsModelPath && OriginalModelHashes.Contains(workItem.Hash);
    }

    public void SetWorkItemState(PairAssetResolutionWorkItem workItem, PairAssetResolutionStatus status, string resolvedPath)
    {
        var previousStatus = workItem.Status;
        var previousResolvedPath = workItem.ResolvedPath;
        if (previousStatus == status && string.Equals(previousResolvedPath, resolvedPath, StringComparison.Ordinal))
        {
            return;
        }

        ApplyStateDelta(workItem, previousStatus, -1);
        ApplyStateDelta(workItem, status, 1);

        workItem.Status = status;
        workItem.ResolvedPath = resolvedPath;

        var key = (workItem.GamePath, workItem.IsFileSwap ? null : workItem.Hash);
        if (status == PairAssetResolutionStatus.Resolved && !string.IsNullOrWhiteSpace(resolvedPath))
        {
            _resolvedModdedPaths[key] = resolvedPath;
        }
        else
        {
            _resolvedModdedPaths.TryRemove(key, out _);
        }
    }

    public Dictionary<(string GamePath, string? Hash), string> CreateResolvedModdedPathSnapshot()
    {
        return new Dictionary<(string GamePath, string? Hash), string>(_resolvedModdedPaths);
    }

    public PairAssetResolutionProgress CaptureProgress()
    {
        List<FileReplacementData> missing = [];
        int forbiddenCount = _hashlessForbiddenCount;
        foreach (var group in _groups.Values)
        {
            if (group.MissingCount > 0)
            {
                missing.Add(group.Download);
            }
            else if (group.ForbiddenCount > 0)
            {
                forbiddenCount++;
            }
        }

        return new PairAssetResolutionProgress(missing, missing.Count, 0, forbiddenCount, _hashlessMissingOrInvalidCount);
    }

    public void RefreshHashes(IReadOnlyCollection<string> hashes)
    {
        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash) || !_groups.TryGetValue(hash, out var group))
            {
                continue;
            }

            foreach (var workItem in group.Items)
                SetWorkItemState(workItem, PairAssetResolutionStatus.Missing, string.Empty);
        }
    }

    private void ApplyStateDelta(PairAssetResolutionWorkItem workItem, PairAssetResolutionStatus status, int delta)
    {
        if (workItem.IsFileSwap)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(workItem.Hash))
        {
            if (status is PairAssetResolutionStatus.Missing or PairAssetResolutionStatus.Invalid)
            {
                _hashlessMissingOrInvalidCount += delta;
            }
            else if (status == PairAssetResolutionStatus.Forbidden)
            {
                _hashlessForbiddenCount += delta;
            }

            return;
        }

        if (!_groups.TryGetValue(workItem.Hash, out var counters))
        {
            return;
        }

        if (status is PairAssetResolutionStatus.Pending or PairAssetResolutionStatus.Missing)
        {
            counters.MissingCount += delta;
        }
        else if (status == PairAssetResolutionStatus.Forbidden)
        {
            counters.ForbiddenCount += delta;
        }
    }
}
