using System.Collections.Immutable;
using System.IO.Enumeration;

namespace LightlessSync.FileCache;

internal enum FileInventoryPathStatus
{
    Unscanned,
    Excluded,
    Included,
}

internal readonly struct FileInventoryPolicy
{
    public static ImmutableArray<string> AllowedFileExtensions => FileReplacementFormatPolicy.AllowedExtensions;

    private readonly InventorySource _source;
    private readonly bool _blockCharacterLegacyShpk;

    private FileInventoryPolicy(string rootPath, InventorySource source, bool blockCharacterLegacyShpk = false)
    {
        RootPath = rootPath;
        _source = source;
        _blockCharacterLegacyShpk = blockCharacterLegacyShpk;
    }

    public string RootPath { get; }
    public bool RecurseSubdirectories => _source == InventorySource.Penumbra;
    public bool MissingRootIsEmpty => _source == InventorySource.Penumbra;

    public static FileInventoryPolicy ForPenumbra(string scopePath, bool blockCharacterLegacyShpk)
        => new(scopePath, InventorySource.Penumbra, blockCharacterLegacyShpk);

    public static FileInventoryPolicy ForCache(string cachePath)
        => new(cachePath, InventorySource.Cache);

    public bool IncludesPath(string path)
        => ClassifyPath(path) == FileInventoryPathStatus.Included;

    public FileInventoryPathStatus ClassifyPath(string path)
    {
        if (!FileInventoryPath.TryGetRelative(RootPath, path, out var relative)
            || (!RecurseSubdirectories && relative.AsSpan().ContainsAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
            return FileInventoryPathStatus.Unscanned;

        if (_source == InventorySource.Penumbra)
            return IsAllowedPenumbraPath(relative) ? FileInventoryPathStatus.Included : FileInventoryPathStatus.Excluded;

        if (IsCachePath(path))
            return FileInventoryPathStatus.Included;

        return FileReplacementFormatPolicy.IsSupportedPath(path) ? FileInventoryPathStatus.Unscanned : FileInventoryPathStatus.Excluded;
    }

    internal bool IncludesEntry(ref FileSystemEntry entry)
        => !entry.IsDirectory
            && (_source == InventorySource.Cache
                ? IsCacheEntry(ref entry)
                : IsAllowedPenumbraFile(entry.FileName));

    internal bool ShouldRecurse(ref FileSystemEntry entry)
        => _source != InventorySource.Penumbra || !IsExcludedPenumbraDirectory(entry.FileName);

    private bool IsAllowedPenumbraPath(string relativePath)
    {
        var remaining = relativePath.AsSpan();
        while (true)
        {
            var separator = remaining.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (separator < 0)
            {
                return IsAllowedPenumbraFile(remaining);
            }

            if (IsExcludedPenumbraDirectory(remaining[..separator]))
            {
                return false;
            }

            remaining = remaining[(separator + 1)..];
        }
    }

    private bool IsAllowedPenumbraFile(ReadOnlySpan<char> fileName)
    {
        if (_blockCharacterLegacyShpk
            && fileName.Equals("characterlegacy.shpk", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var extension = Path.GetExtension(fileName);
        foreach (var allowed in AllowedFileExtensions)
        {
            if (extension.Equals(allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCacheEntry(ref FileSystemEntry entry)
        => IsCacheFileName(entry.FileName, out var checkSidecar) && (!checkSidecar || !File.Exists(entry.ToFullPath() + ".etag"));

    private static bool IsCachePath(string path)
        => IsCacheFileName(Path.GetFileName(path.AsSpan()), out var checkSidecar) && (!checkSidecar || !File.Exists(path + ".etag"));

    private static bool IsCacheFileName(ReadOnlySpan<char> fileName, out bool checkSidecar)
    {
        var extension = Path.GetExtension(fileName);
        var hashStem = IsHashLength(Path.GetFileNameWithoutExtension(fileName).Length);
        checkSidecar = hashStem && extension.Equals(".bin", StringComparison.OrdinalIgnoreCase);
        return (hashStem || IsHashLength(fileName.Length)) && !extension.Equals(".etag", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcludedPenumbraDirectory(ReadOnlySpan<char> name)
        => name.Equals("bg", StringComparison.OrdinalIgnoreCase)
            || name.Equals("bgcommon", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ui", StringComparison.OrdinalIgnoreCase);

    private static bool IsHashLength(int length)
        => length is 40 or 64;

    private enum InventorySource
    {
        Penumbra,
        Cache,
    }
}
