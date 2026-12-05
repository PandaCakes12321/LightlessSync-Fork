namespace LightlessSync.FileCache;

public sealed partial class FileCacheManager
{
    internal FileInventoryReconciliationResult ReconcilePenumbraScope(
        FileInventoryPolicy policy,
        IReadOnlyList<FileInventoryEntry> inventory,
        IReadOnlySet<string>? forceRefreshPaths = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetPenumbraScopeKey(policy.RootPath, out var scope))
        {
            return default;
        }

        var indexed = _fileCacheIndex.GetPenumbraScopeSnapshot(scope);
        return ReconcileInventory(
            FileInventoryComparer.Compare(inventory, indexed, forceRefreshPaths, cancellationToken),
            policy,
            CreateFileEntry,
            cancellationToken);
    }

    internal FileInventoryReconciliationResult ReconcileCacheDirectory(
        FileInventoryPolicy policy,
        IReadOnlyList<FileInventoryEntry> inventory,
        CancellationToken cancellationToken = default)
    {
        var indexed = _fileCacheIndex.GetCacheSnapshot();
        return ReconcileInventory(
            FileInventoryComparer.Compare(inventory, indexed, cancellationToken: cancellationToken),
            policy,
            (path, token) => CreateCacheEntry(path, null, token),
            cancellationToken);
    }

    internal int MovePenumbraScope(string previousScopePath, string currentScopePath)
    {
        if (!TryGetPenumbraScopeKey(previousScopePath, out var previousScope)
            || !TryGetPenumbraScopeKey(currentScopePath, out var currentScope)
            || string.Equals(previousScope, currentScope, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var moved = 0;
        foreach (var entry in _fileCacheIndex.GetPenumbraScopeSnapshot(previousScope))
        {
            var relativePath = Path.GetRelativePath(previousScopePath, entry.ResolvedFilepath);
            if (Path.IsPathRooted(relativePath)
                || relativePath.Equals("..", StringComparison.Ordinal)
                || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            if (MoveFileCachePath(entry, Path.Combine(currentScopePath, relativePath)))
            {
                moved++;
            }
        }

        return moved;
    }

    internal string[] GetIndexedPenumbraScopePaths()
    {
        var root = _getModDirectory();
        if (string.IsNullOrEmpty(root))
        {
            return [];
        }

        var scopes = _fileCacheIndex.GetPenumbraScopesSnapshot();
        for (var index = 0; index < scopes.Length; index++)
        {
            scopes[index] = Path.Combine(root, scopes[index][PenumbraPrefix.Length..].TrimStart('\\', '/'));
        }

        return scopes;
    }

    internal bool TryGetPenumbraScopeKey(string scopePath, out string scope)
    {
        var prefixed = NormalizeToPrefixedPath(scopePath);
        return FileCacheKey.TryGetPenumbraScope(prefixed, out scope);
    }

    private FileInventoryReconciliationResult ReconcileInventory(
        FileInventoryChangeSet changes,
        FileInventoryPolicy policy,
        Func<string, CancellationToken, FileCacheEntity?> create,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (changes.IsEmpty)
        {
            return default;
        }

        var refreshed = 0;
        List<FileInventoryFailure> failures = [];
        var removed = 0;
        foreach (var update in changes.UpdatedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryApplyInventoryUpdate(update, out var current))
            {
                failures.Add(new(update.CurrentPath, null));
                continue;
            }

            if (!update.RequiresMetadataRefresh || TryRefreshInventoryEntry(current, ref removed, failures, cancellationToken))
            {
                refreshed++;
            }
        }

        var added = 0;
        foreach (var path in changes.AddedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (CreateInventoryEntry(path, create, cancellationToken, out var error))
            {
                case InventoryEntryCreation.Added:
                    added++;
                    break;
                case InventoryEntryCreation.Deferred:
                    failures.Add(new(path, error));
                    break;
            }
        }

        foreach (var entry in changes.RemovedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = policy.ClassifyPath(entry.ResolvedFilepath);
            if (status == FileInventoryPathStatus.Unscanned)
            {
                if (entry.IsCacheEntry)
                    ValidateUnscannedEntry(entry, ref refreshed, ref removed, failures, cancellationToken);
            }
            else
            {
                RemoveInventoryEntry(entry, ref removed, failures, requireMissingSource: status == FileInventoryPathStatus.Included);
            }
        }

        FileInventoryReconciliationResult result = new(added, refreshed, removed, failures);
        if (result.HasChanges)
        {
            RequestCheckpoint();
        }

        return result;
    }

    private bool TryApplyInventoryUpdate(FileInventoryUpdate update, out FileCacheEntity current)
    {
        current = update.IndexedEntry;
        if (string.Equals(current.ResolvedFilepath, update.CurrentPath, StringComparison.Ordinal))
        {
            return true;
        }

        var prefixedPath = NormalizeToPrefixedPath(update.CurrentPath);
        if (string.IsNullOrEmpty(prefixedPath))
        {
            return false;
        }

        _ = MoveFileCachePath(current, update.CurrentPath);
        if (!_fileCacheIndex.TryGetByPath(prefixedPath, out var moved)
            || !string.Equals(moved.PrefixedFilePath, prefixedPath, StringComparison.Ordinal))
        {
            return false;
        }

        current = moved;
        return true;
    }

    private InventoryEntryCreation CreateInventoryEntry(string path, Func<string, CancellationToken, FileCacheEntity?> create,
        CancellationToken cancellationToken, out Exception? error)
    {
        error = null;
        var prefixedPath = NormalizeToPrefixedPath(path);
        if (string.IsNullOrEmpty(prefixedPath))
        {
            return InventoryEntryCreation.Deferred;
        }

        lock (GetKeyStripe(_pathLocks, prefixedPath))
        {
            if (_fileCacheIndex.ContainsPath(prefixedPath))
            {
                return InventoryEntryCreation.Unchanged;
            }

            try
            {
                if (create(path, cancellationToken) is not null)
                {
                    return InventoryEntryCreation.Added;
                }
            }
            catch (Exception exception) when (IsUnavailableInventoryFileException(exception))
            {
                error = exception;
            }

            bool missing = IsInventoryFileMissing(path, out Exception? pathError);
            error ??= pathError;
            return missing
                ? InventoryEntryCreation.Unchanged
                : InventoryEntryCreation.Deferred;
        }
    }

    private void ValidateUnscannedEntry(FileCacheEntity entry, ref int refreshed, ref int removed,
        List<FileInventoryFailure> failures, CancellationToken cancellationToken)
    {
        FileState state;
        try
        {
            state = ValidateFileCacheEntity(entry).State;
        }
        catch (Exception exception) when (IsUnavailableInventoryFileException(exception))
        {
            RemoveInventoryEntry(entry, ref removed, failures, error: exception);
            return;
        }

        if (state == FileState.RequireUpdate && TryRefreshInventoryEntry(entry, ref removed, failures, cancellationToken))
            refreshed++;
        else if (state == FileState.RequireDeletion)
            RemoveInventoryEntry(entry, ref removed, failures);
    }

    private bool TryRefreshInventoryEntry(FileCacheEntity entry, ref int removed, List<FileInventoryFailure> failures,
        CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            if (TryRestoreOptimizedFileLength(entry, out _)
                || RefreshFileContent(entry, cancellationToken: cancellationToken) != FileCacheRefreshResult.Unavailable)
                return true;
        }
        catch (Exception exception) when (IsUnavailableInventoryFileException(exception))
        {
            error = exception;
        }

        RemoveInventoryEntry(entry, ref removed, failures, error: error);
        return false;
    }

    private void RemoveInventoryEntry(
        FileCacheEntity entry,
        ref int removed,
        List<FileInventoryFailure> failures,
        bool requireMissingSource = true,
        Exception? error = null)
    {
        lock (GetKeyStripe(_pathLocks, entry.PrefixedFilePath))
        {
            if (requireMissingSource && !IsInventoryFileMissing(entry.ResolvedFilepath, out var pathError))
                failures.Add(new(entry.ResolvedFilepath, error ?? pathError));
            else if (RemoveIndexedEntry(entry))
                removed++;
        }
    }

    private static bool IsInventoryFileMissing(string path, out Exception? error)
    {
        error = null;
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (IsUnavailableInventoryFileException(exception))
        {
            error = exception;
            return false;
        }
    }

    private static bool IsUnavailableInventoryFileException(Exception exception)
        => exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private enum InventoryEntryCreation
    {
        Unchanged,
        Added,
        Deferred,
    }
}

internal readonly record struct FileInventoryFailure(string Path, Exception? Error);

internal readonly record struct FileInventoryReconciliationResult(
    int Added,
    int Refreshed,
    int Removed,
    IReadOnlyList<FileInventoryFailure>? Failures = null)
{
    public IReadOnlyList<FileInventoryFailure> DeferredFiles => Failures ?? [];
    public int Deferred => DeferredFiles.Count;
    public bool HasChanges => Added > 0 || Refreshed > 0 || Removed > 0;
    public bool HasDeferredFiles => Deferred > 0;
}
