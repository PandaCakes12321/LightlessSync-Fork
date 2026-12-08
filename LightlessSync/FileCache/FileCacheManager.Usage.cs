using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.FileCache;

public sealed partial class FileCacheManager
{
    private readonly Lock _usageRootLock = new();
    private readonly CacheInventory _cacheInventory = new();
    private readonly CacheUsageStore _usageStore = new();
    private string? _inventoryConfiguredRoot;
    private DateTime _lastUsageCheckpointUtc;
    private bool _usageClosing;
    private static readonly TimeSpan UsageCheckpointInterval = TimeSpan.FromMinutes(1);

    internal CacheInventory CacheInventory
    {
        get
        {
            lock (_usageRootLock)
            {
                RefreshCacheInventoryRootLocked();
                return _cacheInventory;
            }
        }
    }

    private string RefreshCacheInventoryRootLocked()
    {
        string root = _configService.Current.CacheFolder;
        if (!string.Equals(root, _inventoryConfiguredRoot, StringComparison.Ordinal))
        {
            _cacheInventory.SetRoot(root);
            _inventoryConfiguredRoot = root;
        }
        return root;
    }

    internal void TouchManagedCachePaths(IEnumerable<string> paths)
    {
        var unique = new HashSet<string>(CachePathUtils.LocalPathComparer);
        foreach (string path in paths)
            unique.Add(path);
        if (unique.Count == 0)
            return;

        var pending = unique.GetEnumerator();
        while (true)
        {
            string root;
            string? untracked;
            lock (_usageRootLock)
            {
                if (_usageClosing)
                    return;
                root = RefreshCacheInventoryRootLocked();
                untracked = _cacheInventory.RecordKnownUses(ref pending);
                if (untracked is null)
                    return;
            }
            TouchUntrackedManagedCachePath(untracked, root);
        }
    }

    internal void RestoreCacheUsage(CancellationToken token)
    {
        CacheInventory inventory = CacheInventory;
        CacheInventory.State state = inventory.Snapshot;
        if (!state.HasFullAudit || state.UsageRestored || state.Root.Length == 0
            || !CanMutateCacheFilePath(CacheUsageStore.GetPath(state.Root))
            || !CanMutateCacheFilePath(CacheUsageStore.GetPath(state.Root) + ".corrupt"))
            return;
        try
        {
            if (_usageStore.Restore(inventory, state.Root, token))
                _logger.LogWarning("Preserved damaged cache usage metadata for inspection.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not restore cache usage metadata.");
        }
    }

    private void CheckpointCacheUsage(CancellationToken token, bool force)
    {
        CacheInventory inventory = CacheInventory;
        if (!force && (DateTime.UtcNow - _lastUsageCheckpointUtc < UsageCheckpointInterval
                || HasDownloadActivity()))
            return;
        RestoreCacheUsage(token);
        CacheInventory.State state = inventory.Snapshot;
        if ((!force && !state.UsageRestored) || state.Root.Length == 0
            || (!force && !inventory.HasUsageChanges)
            || !CanMutateCacheFilePath(CacheUsageStore.GetPath(state.Root))
            || !CanMutateCacheFilePath(CacheUsageStore.GetPath(state.Root) + ".tmp"))
            return;
        _lastUsageCheckpointUtc = DateTime.UtcNow;
        try
        {
            if (force) _usageStore.Finish(inventory, state.Root, token);
            else _usageStore.Write(inventory, state.Root, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not checkpoint cache usage metadata."); }
    }

    private Task CloseCacheUsageAsync(CancellationToken token)
    {
        lock (_usageRootLock)
        {
            _usageClosing = true;
            if (_inventoryConfiguredRoot is null) return Task.CompletedTask;
        }
        CheckpointCacheUsage(token, true);
        return Task.CompletedTask;
    }
}
