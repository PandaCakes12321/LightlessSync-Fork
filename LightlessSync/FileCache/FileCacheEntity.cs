#nullable disable

using LightlessSync.Utils;
using System.Text.Json.Serialization;

namespace LightlessSync.FileCache;

public class FileCacheEntity
{
    private const long NullSize = long.MinValue;
    private long _compressedSize = NullSize;
    private long _verifiedFileLength = NullSize;
    private FileGenerationIdentity _generation;
    private long _lastModifiedDateTicks;
    private string _resolvedFilepath;
    private string _resolvedPathRoot;
    private int _resolvedPathPrefixLength;
    private long _size = NullSize;

    [JsonConstructor]
    public FileCacheEntity(
        string hash,
        string prefixedFilePath,
        string lastModifiedDateTicks,
        long? size = null,
        long? compressedSize = null,
        string contentHash = null)
        : this(hash, prefixedFilePath, size, compressedSize, contentHash)
    {
        LastModifiedDateTicks = lastModifiedDateTicks;
    }

    internal FileCacheEntity(
        string hash,
        string prefixedFilePath,
        long lastModifiedDateTicks,
        long? size = null,
        long? compressedSize = null,
        string contentHash = null,
        FileGenerationIdentity generation = null)
        : this(hash, prefixedFilePath, size, compressedSize, contentHash)
    {
        _lastModifiedDateTicks = lastModifiedDateTicks;
        Generation = generation is { IsValid: true } ? generation : null;
    }

    private FileCacheEntity(
        string hash,
        string prefixedFilePath,
        long? size,
        long? compressedSize,
        string contentHash)
    {
        Size = size;
        CompressedSize = compressedSize;
        Hash = FileCacheKey.NormalizeHash(hash);
        var normalizedContentHash = string.IsNullOrWhiteSpace(contentHash)
            ? Hash
            : FileCacheKey.NormalizeHash(contentHash);
        ContentHash = string.Equals(normalizedContentHash, Hash, StringComparison.Ordinal) ? Hash : normalizedContentHash;
        PrefixedFilePath = FileCacheKey.NormalizePath(prefixedFilePath);
    }

    public long? CompressedSize
    {
        get => _compressedSize == NullSize ? null : _compressedSize;
        set => _compressedSize = value ?? NullSize;
    }
    public string ContentHash { get; set; }
    public string Hash { get; set; }
    internal FileGenerationIdentity Generation
    {
        get => Volatile.Read(ref _generation);
        set => Volatile.Write(ref _generation, value);
    }
    public bool IsCacheEntry => PrefixedFilePath.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase);
    public bool PreservesLookupHashOnContentChange => IsCacheEntry;
    public string EffectiveContentHash => string.IsNullOrWhiteSpace(ContentHash) ? Hash : ContentHash;
    internal bool IsWrappedLz4 => PrefixedFilePath.EndsWith(FileCacheManager.WrappedUploadExtension, StringComparison.OrdinalIgnoreCase);
    internal string IntegrityHash => IsWrappedLz4 && IsCacheEntry ? Hash : EffectiveContentHash;
    internal bool HasSeparateTransferSize => IsCacheEntry && !string.Equals(Hash, EffectiveContentHash, StringComparison.OrdinalIgnoreCase);
    internal long? ExpectedFileLength => IsWrappedLz4 && IsCacheEntry ? VerifiedFileLength ?? CompressedSize ?? Size
        : HasSeparateTransferSize ? VerifiedFileLength : Size ?? VerifiedFileLength;
    public string LookupHash => Hash;
    public string LastModifiedDateTicks
    {
        get => _lastModifiedDateTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        set => _lastModifiedDateTicks = long.TryParse(
            value,
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var ticks)
                ? ticks
                : 0;
    }
    internal long LastModifiedTicks
    {
        get => _lastModifiedDateTicks;
        set => _lastModifiedDateTicks = value;
    }
    internal long? VerifiedFileLength
    {
        get
        {
            var length = Volatile.Read(ref _verifiedFileLength);
            return length == NullSize ? null : length;
        }
        set => Volatile.Write(ref _verifiedFileLength, value ?? NullSize);
    }
    internal bool ContentHashVerified => VerifiedFileLength.HasValue;
    public string PrefixedFilePath { get; init; }
    public string ResolvedFilepath
    {
        get
        {
            if (_resolvedFilepath != null)
            {
                return _resolvedFilepath;
            }

            if (_resolvedPathRoot is not { } root)
            {
                return string.Empty;
            }

            var resolved = string.Concat(root, GetResolvedSuffix(root));
            if (Path.DirectorySeparatorChar != '\\')
                resolved = resolved.Replace('\\', Path.DirectorySeparatorChar);
            Interlocked.CompareExchange(ref _resolvedFilepath, resolved, null);
            return _resolvedFilepath;
        }
        internal set => SetResolvedFilePath(value);
    }
    public long? Size
    {
        get => _size == NullSize ? null : _size;
        set => _size = value ?? NullSize;
    }

    public void SetResolvedFilePath(string filePath)
    {
        var resolved = FileCacheKey.NormalizeResolvedPath(filePath);
        Interlocked.Exchange(ref _resolvedFilepath, resolved);
        _resolvedPathRoot = null;
        _resolvedPathPrefixLength = 0;
    }

    private ReadOnlySpan<char> GetResolvedSuffix(string root)
    {
        var suffix = PrefixedFilePath.AsSpan(_resolvedPathPrefixLength);
        return root.Length > 1 && Path.EndsInDirectorySeparator(root) && suffix.StartsWith('\\')
            ? suffix[1..]
            : suffix;
    }

    internal ReadOnlySpan<char> GetInventoryPath(Span<char> buffer)
    {
        if (_resolvedFilepath is { } path)
            return path;
        if (_resolvedPathRoot is not { } root)
            return [];

        var suffix = GetResolvedSuffix(root);
        if (root.Length + suffix.Length > buffer.Length)
            return ResolvedFilepath;

        root.AsSpan().CopyTo(buffer);
        var relative = buffer.Slice(root.Length, suffix.Length);
        suffix.CopyTo(relative);
        if (Path.DirectorySeparatorChar != '\\')
            relative.Replace('\\', Path.DirectorySeparatorChar);
        return buffer[..(root.Length + suffix.Length)];
    }

    internal void SetResolvedPathRoot(string root, int prefixLength)
    {
        var normalizedRoot = string.IsNullOrEmpty(root) ? null : FileCacheKey.NormalizeResolvedPath(root);
        if (_resolvedPathPrefixLength == prefixLength
            && string.Equals(_resolvedPathRoot, normalizedRoot, CachePathUtils.LocalPathComparison))
        {
            return;
        }

        _resolvedPathPrefixLength = prefixLength;
        _resolvedPathRoot = normalizedRoot;
        Volatile.Write(ref _resolvedFilepath, null);
    }
}
