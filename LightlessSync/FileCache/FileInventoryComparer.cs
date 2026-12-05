namespace LightlessSync.FileCache;

internal readonly record struct FileInventoryChangeSet(
    IReadOnlyList<string> AddedPaths,
    IReadOnlyList<FileInventoryUpdate> UpdatedEntries,
    IReadOnlyList<FileCacheEntity> RemovedEntries)
{
    public bool IsEmpty => AddedPaths.Count == 0 && UpdatedEntries.Count == 0 && RemovedEntries.Count == 0;
}

internal readonly record struct FileInventoryUpdate(
    FileCacheEntity IndexedEntry,
    string CurrentPath,
    bool RequiresMetadataRefresh);

internal static class FileInventoryComparer
{
    public static FileInventoryChangeSet Compare(
        IReadOnlyList<FileInventoryEntry> inventory,
        IReadOnlyList<FileCacheEntity> indexedEntries,
        IReadOnlySet<string>? forceRefreshPaths = null,
        CancellationToken cancellationToken = default)
    {
        Dictionary<string, FileCacheEntity> remaining = new(indexedEntries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in indexedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(entry.ResolvedFilepath))
            {
                remaining[entry.ResolvedFilepath] = entry;
            }
        }

        List<string> added = [];
        List<FileInventoryUpdate> updated = [];
        foreach (var file in inventory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!remaining.Remove(file.Path, out var indexed))
            {
                added.Add(file.Path);
                continue;
            }

            var refreshMetadata = indexed.ExpectedFileLength != file.Length
                || indexed.LastModifiedTicks != file.LastModifiedTicks
                || forceRefreshPaths?.Contains(file.Path) == true;
            if (refreshMetadata
                || !string.Equals(indexed.ResolvedFilepath, file.Path, StringComparison.Ordinal))
            {
                updated.Add(new(indexed, file.Path, refreshMetadata));
            }
        }

        return new(added, updated, [.. remaining.Values]);
    }
}
