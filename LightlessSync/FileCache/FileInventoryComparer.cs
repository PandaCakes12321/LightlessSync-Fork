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
    // each scan position stores both a bucket head and its own link and match
    // positions are one based so a cleared slot has no links or match
    private struct PathSlot
    {
        public int Head;
        public int Next;
        public int Hash;
        public int EntryId;
        public bool ExactPath;
    }

    public static FileInventoryChangeSet Compare(
        IReadOnlyList<FileInventoryEntry> inventory,
        IReadOnlyList<FileCacheEntity> indexedEntries,
        IReadOnlySet<string>? forceRefreshPaths = null,
        CancellationToken cancellationToken = default)
    {
        int fileCount = inventory.Count;
        if (indexedEntries.Count == 0)
        {
            string[] paths = new string[fileCount];
            for (int i = 0; i < paths.Length; ++i)
            {
                cancellationToken.ThrowIfCancellationRequested();
                paths[i] = inventory[i].Path;
            }
            return new(paths, [], []);
        }

        // insert backwards so the first occurrence of a disk path receives the match
        var slots = new PathSlot[Math.Max(fileCount, 1)];
        for (int i = fileCount - 1; i >= 0; --i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ref int head = ref GetBucketHead(slots, inventory[i].Path, out int hash);
            slots[i].Hash = hash;
            slots[i].Next = head;
            head = i + 1;
        }

        Dictionary<string, FileCacheEntity>? removed = null;
        Span<char> buffer = stackalloc char[512];
        for (int i = 0; i < indexedEntries.Count; ++i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = indexedEntries[i];
            var path = entry.GetInventoryPath(buffer);
            if (!path.IsEmpty && !TryMatch(slots, inventory, path, i))
                (removed ??= new(StringComparer.OrdinalIgnoreCase))[entry.ResolvedFilepath] = entry;
        }

        List<string>? added = null;
        List<FileInventoryUpdate>? updated = null;
        for (int i = 0; i < fileCount; ++i)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = inventory[i];
            ref readonly var match = ref slots[i];
            if (match.EntryId == 0)
            {
                (added ??= []).Add(file.Path);
                continue;
            }

            var indexed = indexedEntries[match.EntryId - 1];
            bool refresh = indexed.ExpectedFileLength != file.Length
                || indexed.LastModifiedTicks != file.LastModifiedTicks
                || forceRefreshPaths?.Contains(file.Path) == true;
            if (refresh || !match.ExactPath)
                (updated ??= []).Add(new(indexed, file.Path, refresh));
        }

        return new(added is null ? [] : added, updated is null ? [] : updated, removed is null ? [] : [.. removed.Values]);
    }

    private static ref int GetBucketHead(PathSlot[] slots, ReadOnlySpan<char> path, out int hash)
    {
        hash = string.GetHashCode(path, StringComparison.OrdinalIgnoreCase);
        return ref slots[(uint)hash % (uint)slots.Length].Head;
    }

    private static bool TryMatch(PathSlot[] slots, IReadOnlyList<FileInventoryEntry> inventory, ReadOnlySpan<char> path, int entryIndex)
    {
        int head = GetBucketHead(slots, path, out int hash);
        for (int id = head; id != 0; id = slots[id - 1].Next)
        {
            ref var slot = ref slots[id - 1];
            if (slot.Hash != hash)
                continue;

            string diskPath = inventory[id - 1].Path;
            bool exact = path.SequenceEqual(diskPath);
            if (!exact && !path.Equals(diskPath, StringComparison.OrdinalIgnoreCase))
                continue;

            slot.EntryId = entryIndex + 1;
            slot.ExactPath = exact;
            return true;
        }

        return false;
    }
}
