using LightlessSync.FileCache;
using LightlessSync.Services;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using System.Runtime.InteropServices;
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

internal sealed record DownloadCacheSources((string Path, FileGenerationSnapshot File)? Original, DownloadedTextureCandidates Textures)
{
    public static readonly DownloadCacheSources Empty = new(null, default);
}

internal sealed class PairAssetResolutionGroup(string hash)
{
    private DownloadAssetKind _kind;
    private string? _representativeGamePath;
    private string _storageExtension = string.Empty;
    private int _originalItemIndex = -1;
    private object? _items;
    private int _missingCount;
    private int _forbiddenCount;
    private bool _storageChecked;
    private string? _verifiedStoragePath;
    private Dictionary<string, string?>? _alternateCachePaths;
    private Dictionary<string, bool>? _pathExistence;
    private Dictionary<string, string>? _preferredResolvedPathsByKey;
    private string? _preferredSourcePath;
    private (string Path, string Extension)? _pendingRecovery;

    public string Hash { get; } = hash;
    public int ItemCount => _items switch
    {
        List<PairAssetResolutionWorkItem> items => items.Count,
        null => 0,
        _ => 1,
    };
    public PairAssetResolutionWorkItem this[int index] => _items switch
    {
        List<PairAssetResolutionWorkItem> items => items[index],
        PairAssetResolutionWorkItem item when index == 0 => item,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };
    public string[] GamePaths { get; private set; } = [];
    public bool HasMissingPaths => _missingCount > 0;
    public bool HasForbiddenPaths => _forbiddenCount > 0;
    public DownloadCacheSources? CachedSources { get; set; }
    public bool HasEffectTexture => _kind == DownloadAssetKind.EffectTexture;
    public DownloadAssetKind SourceKind => _kind.SourceKind(HasOriginalOverride);
    public bool HasOriginalOverride => _originalItemIndex >= 0;
    public string? DownloadAliasExtension => HasEffectTexture ? ".atex"
        : HasOriginalOverride ? this[_originalItemIndex].GamePathExtension : null;

    public string StorageExtension => _storageExtension;
    public string? SourcePath { get; set; }
    public string? DerivedTexturePath { get; set; }
    public string? PendingRecoveryPath => _pendingRecovery?.Path;
    public Xubc7TextureOutputPolicy? TexturePolicy { get; private set; } = Xubc7TextureOutputPolicy.Full;

    public void Add(PairAssetResolutionWorkItem item, bool useOriginal)
    {
        if (useOriginal && !HasOriginalOverride)
            _originalItemIndex = ItemCount;
        if (_items is List<PairAssetResolutionWorkItem> items)
            items.Add(item);
        else if (_items is PairAssetResolutionWorkItem first)
            _items = new List<PairAssetResolutionWorkItem>(4) { first, item };
        else
            _items = item;
        CountStatus(item.Status, 1);
    }

    public void SetItemState(PairAssetResolutionWorkItem item, PairAssetResolutionStatus status, string path)
    {
        if (item.Status != status)
        {
            CountStatus(item.Status, -1);
            CountStatus(status, 1);
        }
        item.SetState(status, path);
    }

    public void CompleteGamePaths()
    {
        var first = this[0];
        var paths = new string[ItemCount];
        paths[0] = first.GamePath;
        for (int i = 1; i < paths.Length; i++)
            paths[i] = this[i].GamePath;
        GamePaths = paths;
        if (paths.Length == 1 && (first.IsTexturePath || first.IsModelPath))
        {
            _representativeGamePath = first.GamePath;
            _kind = first.IsTexturePath ? DownloadAssetKind.Texture : DownloadAssetKind.Model;
        }
        else
            _kind = AssetPathClassifier.GetDownloadKind(paths, out _representativeGamePath);
        _storageExtension = first.GamePathExtension;
        var fixedExtension = _kind.FixedStorageExtension(HasOriginalOverride);
        if (fixedExtension is not null && !_storageExtension.AsSpan().TrimStart('.').SequenceEqual(fixedExtension))
            _storageExtension = "." + fixedExtension;
        else if (_storageExtension.Length == 0)
            _storageExtension = ".bin";
    }

    public DownloadAssetRequest CreateDownloadAsset(Func<string, bool> allowModel, bool preferXubc7)
    {
        var request = DownloadAssetRequest.CreateForPaths(GamePaths, _kind, _representativeGamePath, allowModel,
            new(HasOriginalOverride, TexturePolicy));
        return request with { PreferXubc7 = preferXubc7 && request.OutputPolicy.HasValue };
    }

    private void CountStatus(PairAssetResolutionStatus status, int delta)
    {
        if (status is PairAssetResolutionStatus.Pending or PairAssetResolutionStatus.Missing)
            _missingCount += delta;
        else if (status == PairAssetResolutionStatus.Forbidden)
            _forbiddenCount += delta;
    }

    public void BeginResolutionPass(Xubc7TextureOutputPolicy? texturePolicy)
    {
        TexturePolicy = texturePolicy;
        SourcePath = null;
        DerivedTexturePath = null;
        _pendingRecovery = null;
        _storageChecked = false;
        _verifiedStoragePath = null;
        _alternateCachePaths?.Clear();
        _pathExistence?.Clear();
        _preferredResolvedPathsByKey?.Clear();
        _preferredSourcePath = null;
    }

    public bool PathExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (ItemCount == 1)
            return File.Exists(path);

        var paths = _pathExistence ??= new(CachePathUtils.LocalPathComparer);
        if (paths.TryGetValue(path, out var exists))
            return exists;

        return paths[path] = File.Exists(path);
    }

    public string? GetVerifiedCachePath(string extension, FileCacheManager files)
    {
        if (!string.Equals(StorageExtension, extension, CachePathUtils.LocalPathComparison))
        {
            var stored = GetOrQueue(StorageExtension);
            if (stored is not null || _pendingRecovery.HasValue)
                return stored;
        }
        return extension.Length == 0 ? null : GetOrQueue(extension);

        string? GetOrQueue(string suffix)
        {
            if (CachePathUtils.LocalPathComparer.Equals(suffix, StorageExtension))
            {
                if (_storageChecked)
                    return _verifiedStoragePath;
            }
            else if (_alternateCachePaths?.TryGetValue(suffix, out var cached) == true)
                return cached;
            if (_pendingRecovery.HasValue)
                return null;

            if (files.ResolveBestCachePathByHash(Hash, suffix, includeDerivedCacheEntries: false) is { } candidate)
                _pendingRecovery = (candidate, suffix);
            else
                StoreCachePath(suffix, null);
            return null;
        }
    }

    public void CompleteRecovery(FileGenerationSnapshot? verified)
    {
        var (path, suffix) = _pendingRecovery!.Value;
        StoreCachePath(suffix, verified?.IsCurrent(path) == true ? path : null);
        _pendingRecovery = null;
        _pathExistence?.Clear();
    }

    private void StoreCachePath(string suffix, string? path)
    {
        if (CachePathUtils.LocalPathComparer.Equals(suffix, StorageExtension))
        {
            _storageChecked = true;
            _verifiedStoragePath = path;
        }
        else
            (_alternateCachePaths ??= new(CachePathUtils.LocalPathComparer))[suffix] = path;
    }

    public string? GetPreferredResolvedPath(string key, string sourcePath, bool sourcePathChecked)
    {
        if (!string.Equals(_preferredSourcePath, sourcePath, StringComparison.Ordinal))
        {
            _preferredSourcePath = sourcePath;
            _preferredResolvedPathsByKey?.Clear();
            return null;
        }

        if (_preferredResolvedPathsByKey is null || !_preferredResolvedPathsByKey.TryGetValue(key, out var path))
            return null;
        if ((sourcePathChecked && string.Equals(path, sourcePath, StringComparison.Ordinal)) || PathExists(path))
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
        ObjectKind objectKind,
        string gamePath,
        string hash,
        string fileSwapPath,
        PairAssetResolutionStatus status)
    {
        ObjectKind = objectKind;
        GamePath = gamePath;
        GamePathExtension = gamePath.EndsWith(".tex", StringComparison.Ordinal) ? ".tex"
            : gamePath.EndsWith(".mdl", StringComparison.Ordinal) ? ".mdl" : Path.GetExtension(gamePath);
        IsTexturePath = AssetPathClassifier.IsTexturePath(GamePathExtension);
        IsModelPath = AssetPathClassifier.IsModelPath(GamePathExtension);
        Hash = hash;
        FileSwapPath = fileSwapPath;
        IsFileSwap = !string.IsNullOrWhiteSpace(fileSwapPath);
        Status = status;
        ResolvedPath = status == PairAssetResolutionStatus.Resolved && IsFileSwap
            ? fileSwapPath
            : string.Empty;
    }

    public ObjectKind ObjectKind { get; }
    public string GamePath { get; }
    public string GamePathExtension { get; }
    public bool IsTexturePath { get; }
    public bool IsModelPath { get; }
    public string Hash { get; }
    public string FileSwapPath { get; }
    public PairAssetResolutionStatus Status { get; private set; }
    public string ResolvedPath { get; private set; }
    public bool HasResolvedPath => Status == PairAssetResolutionStatus.Resolved
        && !string.IsNullOrWhiteSpace(ResolvedPath);
    public bool IsFileSwap { get; }
    public bool NeedsResolution => !IsFileSwap && (Status == PairAssetResolutionStatus.Pending || Status == PairAssetResolutionStatus.Missing);

    public void SetState(PairAssetResolutionStatus status, string path)
    {
        Status = status;
        ResolvedPath = path;
    }
}

internal sealed class PairAssetResolutionSession
{
    private readonly Dictionary<string, PairAssetResolutionGroup> _groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PairAssetResolutionWorkItem> _workItems;
    private (FileTransferConnection Connection, Dictionary<string, DownloadFileTransfer> Transfers)? _downloadMetadata;
    private string? _cacheFolder;

    public PairAssetResolutionSession(Guid applicationBase, List<PairAssetResolutionWorkItem> workItems,
        PairOriginalAssetOverrides originalAssets)
    {
        _workItems = workItems;
        ApplicationBase = applicationBase;
        OriginalAssets = originalAssets;

        foreach (var workItem in workItems)
        {
            if (workItem.IsFileSwap)
                continue;
            if (string.IsNullOrWhiteSpace(workItem.Hash))
            {
                HashlessWorkItems.Add(workItem);
                continue;
            }

            ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(_groups, workItem.Hash, out _);
            group ??= new(workItem.Hash);
            group.Add(workItem, ShouldUseOriginalAsset(workItem));
        }

        foreach (var group in _groups.Values)
            group.CompleteGamePaths();
    }

    public Guid ApplicationBase { get; }
    public IReadOnlyDictionary<string, PairAssetResolutionGroup> Groups => _groups;
    public List<PairAssetResolutionWorkItem> HashlessWorkItems { get; } = [];
    public PairOriginalAssetOverrides OriginalAssets { get; }
    public bool AllowTextureDownscale { get; init; } = true;
    public bool PreferXubc7 { get; init; }

    public Xubc7TextureOutputPolicy? GetTexturePolicy(string hash)
        => _groups[hash].TexturePolicy;

    public Dictionary<string, DownloadFileTransfer> GetKnownDownloadTransfers(FileTransferConnection connection)
    {
        if (_downloadMetadata is { } known && ReferenceEquals(known.Connection, connection))
            return known.Transfers;

        var transfers = new Dictionary<string, DownloadFileTransfer>(StringComparer.OrdinalIgnoreCase);
        _downloadMetadata = (connection, transfers);
        return transfers;
    }

    public Dictionary<string, DownloadAssetRequest> CreateDownloadAssets(IReadOnlyList<PairAssetResolutionGroup> pending,
        Func<string, bool> allowModel, CancellationToken token)
    {
        Dictionary<string, DownloadAssetRequest> assets = new(pending.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var group in pending)
        {
            token.ThrowIfCancellationRequested();
            assets.Add(group.Hash, group.CreateDownloadAsset(allowModel, PreferXubc7));
        }
        return assets;
    }

    public void SetCacheFolder(string cacheFolder)
    {
        var previous = _cacheFolder;
        _cacheFolder = cacheFolder;
        if (previous is null || CachePathUtils.LocalPathComparer.Equals(previous, cacheFolder))
            return;

        foreach (var group in _groups.Values)
        {
            group.CachedSources = null;
            for (int index = 0; index < group.ItemCount; index++)
            {
                var item = group[index];
                if (item.HasResolvedPath && CachePathUtils.IsCacheManagedPath(item.ResolvedPath, previous))
                    group.SetItemState(item, PairAssetResolutionStatus.Pending, string.Empty);
            }
        }
    }

    public bool ShouldUseOriginalAsset(PairAssetResolutionWorkItem workItem)
    {
        return workItem.IsTexturePath
            ? OriginalAssets.Textures.Contains(workItem.Hash)
            : workItem.IsModelPath && OriginalAssets.Models.Contains(workItem.Hash);
    }

    public void SetWorkItemState(PairAssetResolutionWorkItem workItem, PairAssetResolutionStatus status, string resolvedPath)
    {
        if (!workItem.IsFileSwap && !string.IsNullOrWhiteSpace(workItem.Hash)
            && _groups.TryGetValue(workItem.Hash, out var group))
            group.SetItemState(workItem, status, resolvedPath);
        else
            workItem.SetState(status, resolvedPath);
    }

    public Dictionary<(string GamePath, string? Hash), string> CreateResolvedModdedPathSnapshot()
    {
        var resolved = new Dictionary<(string GamePath, string? Hash), string>(_workItems.Count);
        foreach (var item in _workItems)
        {
            if (item.HasResolvedPath)
                resolved[(item.GamePath, item.IsFileSwap ? null : item.Hash)] = item.ResolvedPath;
        }
        return resolved;
    }

    public PairAssetResolutionProgress CaptureProgress()
    {
        List<PairAssetResolutionGroup> missing = [];
        var forbiddenCount = 0;
        var invalidCount = 0;
        foreach (var item in HashlessWorkItems)
        {
            if (item.Status is PairAssetResolutionStatus.Missing or PairAssetResolutionStatus.Invalid)
                invalidCount++;
            else if (item.Status == PairAssetResolutionStatus.Forbidden)
                forbiddenCount++;
        }

        foreach (var group in _groups.Values)
        {
            if (group.HasMissingPaths)
            {
                missing.Add(group);
            }
            else if (group.HasForbiddenPaths)
            {
                forbiddenCount++;
            }
        }

        return new PairAssetResolutionProgress(missing, missing.Count, 0, forbiddenCount, invalidCount);
    }

    public async Task<bool> WaitForTextureOutputsAsync(IReadOnlyList<AssetOptimizationJob> textures, CancellationToken token)
    {
        await AssetOptimizationJob.WaitForPendingAsync(textures.Select(static work => work.Completion), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        bool hasNewOutput = false;
        foreach (var work in textures)
        {
            if (!work.HasNewOutput)
                continue;

            hasNewOutput = true;
            if (!string.IsNullOrWhiteSpace(work.Hash) && _groups.TryGetValue(work.Hash, out var group))
            {
                for (int index = 0; index < group.ItemCount; index++)
                    group.SetItemState(group[index], PairAssetResolutionStatus.Missing, string.Empty);
            }
        }
        return hasNewOutput;
    }
}
