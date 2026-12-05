using System.IO.Enumeration;

namespace LightlessSync.FileCache;

internal readonly record struct FileInventoryEntry(string Path, long Length, long LastModifiedTicks);

internal readonly record struct FileInventoryScanResult(
    bool Completed,
    IReadOnlyList<FileInventoryEntry> Entries,
    Exception? Error = null);

internal static class FileInventoryScanner
{
    public static FileInventoryScanResult Scan(
        FileInventoryPolicy policy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _ = File.GetAttributes(policy.RootPath);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return policy.MissingRootIsEmpty
                ? new(true, [])
                : new(false, [], exception);
        }
        catch (Exception exception)
        {
            return new(false, [], exception);
        }

        try
        {
            EnumerationOptions options = new()
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = false,
                RecurseSubdirectories = policy.RecurseSubdirectories,
                ReturnSpecialDirectories = false,
            };
            FileSystemEnumerable<FileInventoryEntry> enumerable = new(policy.RootPath, ReadEntry, options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return policy.IncludesEntry(ref entry);
                },
                ShouldRecursePredicate = policy.ShouldRecurse,
            };

            return new(true, new List<FileInventoryEntry>(enumerable));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(false, [], ex);
        }
    }

    private static FileInventoryEntry ReadEntry(ref FileSystemEntry entry)
    {
        var path = entry.ToFullPath();
        if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
            return new(path, entry.Length, entry.LastWriteTimeUtc.UtcTicks);

        return FileCacheHashService.TryReadFileMetadata(new FileInfo(path), out var target)
            ? new(path, target.Length, target.LastModifiedTicks)
            : new(path, -1, 0);
    }
}
