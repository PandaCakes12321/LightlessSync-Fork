using LightlessSync.Utils;
using System.Buffers;
using System.Text;

namespace LightlessSync.FileCache;

internal static class FileCacheKey
{
    private static readonly SearchValues<string> RepeatedSeparators = SearchValues.Create(
        ["\\\\", "//", "\\/", "/\\"], StringComparison.Ordinal);
    private static readonly SearchValues<char> CanonicalHexDigits = SearchValues.Create("0123456789ABCDEF");

    internal static IEqualityComparer<string> LookupPathComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : EqualityComparer<string>.Create(
            static (left, right) => ComparerForPath(left).Equals(left, right),
            static path => ComparerForPath(path).GetHashCode(path));

    internal static bool IsPrefixed(string path)
        => path.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(FileCacheManager.PenumbraPrefix, StringComparison.OrdinalIgnoreCase);

    private static StringComparer ComparerForPath(string? path)
        => path is not null && IsPrefixed(path) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static ReadOnlySpan<char> GetPenumbraScope(string? path)
    {
        if (string.IsNullOrEmpty(path)
            || !path.StartsWith(FileCacheManager.PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var remainder = path.AsSpan(FileCacheManager.PenumbraPrefix.Length).TrimStart("\\/");
        var separator = remainder.IndexOfAny('\\', '/');
        var directory = separator < 0 ? remainder : remainder[..separator];
        if (directory.IsEmpty)
            return FileCacheManager.PenumbraPrefix;

        const string prefix = FileCacheManager.PenumbraPrefix + "\\";
        return path.Length - remainder.Length == prefix.Length && path.StartsWith(prefix, StringComparison.Ordinal)
            ? path.AsSpan(0, prefix.Length + directory.Length)
            : string.Concat(prefix, directory);
    }

    public static string NormalizeHash(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return string.Empty;
        }

        var normalized = hash.Trim();
        if (normalized[0] is >= 'a' and <= 'z')
        {
            return normalized.ToUpperInvariant();
        }

        int firstNonCanonical = normalized.AsSpan().IndexOfAnyExcept(CanonicalHexDigits);
        if (firstNonCanonical < 0)
        {
            return normalized;
        }

        foreach (var character in normalized.AsSpan(firstNonCanonical))
        {
            if (char.IsLower(character))
            {
                return normalized.ToUpperInvariant();
            }
        }

        return normalized;
    }

    public static bool TryNormalizeHash(string? hash, out string normalized)
        => TryNormalizeExactHash(hash.AsSpan().Trim(), hash, out normalized);

    public static bool TryNormalizeHash(ReadOnlySpan<char> hash, out string normalized)
        => TryNormalizeExactHash(hash.Trim(), null, out normalized);

    internal static bool TryNormalizeExactHash(string? hash, out string normalized)
        => TryNormalizeExactHash(hash.AsSpan(), hash, out normalized);

    private static bool TryNormalizeExactHash(ReadOnlySpan<char> hash, string? original, out string normalized)
    {
        if (!IsValidHash(hash))
        {
            normalized = string.Empty;
            return false;
        }

        normalized = NormalizeValidHash(hash, original);
        return true;
    }

    private static string NormalizeValidHash(ReadOnlySpan<char> hash, string? original)
    {
        if (!hash.ContainsAnyExcept(CanonicalHexDigits))
            return original is not null && original.Length == hash.Length ? original : hash.ToString();

        Span<char> uppercase = stackalloc char[64];
        hash.ToUpperInvariant(uppercase);
        return new string(uppercase[..hash.Length]);
    }

    internal static bool IsValidHash(ReadOnlySpan<char> hash)
        => hash.Length is 40 or Crypto.Blake3HexLength && Crypto.HasOnlyHexDigits(hash);

    public static string NormalizePath(string? path)
        => NormalizePath(path, '\\');

    internal static bool TryBuildPrefixedPath(string path, string? baseDirectory, string prefix, out string prefixedPath, out int matchedLength)
    {
        prefixedPath = string.Empty;
        if (!TryGetPathSuffix(path, baseDirectory, '\\', out var relative, out matchedLength))
            return false;

        prefixedPath = relative.IsEmpty ? prefix : string.Concat(prefix, "\\", relative.TrimStart('\\'));
        return true;
    }

    internal static bool TryGetPathSuffix(string path, string? baseDirectory, char separator, out ReadOnlySpan<char> suffix, out int matchedLength)
    {
        suffix = default;
        matchedLength = 0;
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(baseDirectory))
            return false;

        string normalized = NormalizePath(path, separator);
        ReadOnlySpan<char> root = NormalizePath(baseDirectory, separator).AsSpan().TrimEnd(separator);
        if (!normalized.AsSpan().StartsWith(root, CachePathUtils.LocalPathComparison)
            || (normalized.Length > root.Length && normalized[root.Length] != separator))
            return false;

        suffix = normalized.AsSpan(root.Length);
        matchedLength = root.Length;
        return true;
    }

    internal static bool TryGetFileNameHash(string path, out string hash)
        => TryNormalizeHash(Path.GetFileNameWithoutExtension(path.AsSpan()), out hash);

    public static string NormalizeResolvedPath(string? path)
        => NormalizePath(path, Path.DirectorySeparatorChar);

    private static string NormalizePath(string? path, char separator)
    {
        if (string.IsNullOrEmpty(path))
            return path ?? string.Empty;

        var alternate = separator == '\\' ? '/' : '\\';
        var afterFirst = path.AsSpan(1);
        if (path.Contains(alternate))
        {
            if (!afterFirst.ContainsAny(RepeatedSeparators))
                return path.Replace(alternate, separator);
        }
        else if (!afterFirst.Contains(separator == '\\' ? "\\\\" : "//", StringComparison.Ordinal))
        {
            return path;
        }

        StringBuilder normalized = new(path.Length);
        var previousWasSeparator = false;
        for (var index = 0; index < path.Length; index++)
        {
            var character = path[index];
            var isSeparator = character is '\\' or '/';
            if (!isSeparator || !previousWasSeparator || index == 1)
                normalized.Append(isSeparator ? separator : character);
            previousWasSeparator = isSeparator;
        }
        return normalized.ToString();
    }
}
