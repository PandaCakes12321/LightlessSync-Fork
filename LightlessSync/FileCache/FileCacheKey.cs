using LightlessSync.Utils;
using System.Text;

namespace LightlessSync.FileCache;

internal static class FileCacheKey
{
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

    public static bool TryGetPenumbraScope(string? path, out string scope)
    {
        scope = string.Empty;
        if (string.IsNullOrEmpty(path)
            || !path.StartsWith(FileCacheManager.PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remainder = path.AsSpan(FileCacheManager.PenumbraPrefix.Length);
        while (!remainder.IsEmpty && remainder[0] is '\\' or '/')
        {
            remainder = remainder[1..];
        }
        var separator = remainder.IndexOfAny('\\', '/');
        var directory = separator < 0 ? remainder : remainder[..separator];
        if (directory.IsEmpty)
        {
            scope = FileCacheManager.PenumbraPrefix;
            return true;
        }

        scope = string.Concat(FileCacheManager.PenumbraPrefix, "\\", directory);
        return true;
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

        int firstPossibleLower = normalized.AsSpan().IndexOfAnyInRange('a', char.MaxValue);
        if (firstPossibleLower < 0)
        {
            return normalized;
        }

        foreach (var character in normalized.AsSpan(firstPossibleLower))
        {
            if (char.IsLower(character))
            {
                return normalized.ToUpperInvariant();
            }
        }

        return normalized;
    }

    public static string NormalizeHash(ReadOnlySpan<char> hash)
    {
        hash = hash.Trim();
        if (hash.IsEmpty)
        {
            return string.Empty;
        }

        for (var index = 0; index < hash.Length; index++)
        {
            if (!char.IsLower(hash[index]))
            {
                continue;
            }

            Span<char> buffer = hash.Length <= 128 ? stackalloc char[hash.Length] : new char[hash.Length];
            for (var characterIndex = 0; characterIndex < hash.Length; characterIndex++)
            {
                buffer[characterIndex] = char.ToUpperInvariant(hash[characterIndex]);
            }

            return new string(buffer);
        }

        return hash.ToString();
    }

    public static bool TryNormalizeHash(string? hash, out string normalized)
    {
        if (!IsValidHash(hash.AsSpan().Trim()))
        {
            normalized = string.Empty;
            return false;
        }

        normalized = NormalizeHash(hash);
        return true;
    }

    public static bool TryNormalizeHash(ReadOnlySpan<char> hash, out string normalized)
    {
        hash = hash.Trim();
        if (!IsValidHash(hash))
        {
            normalized = string.Empty;
            return false;
        }

        normalized = NormalizeHash(hash);
        return true;
    }

    private static bool IsValidHash(ReadOnlySpan<char> hash)
    {
        if (hash.Length is not (40 or 64))
        {
            return false;
        }

        for (var index = 0; index < hash.Length; index++)
        {
            if (!IsHexCharacter(hash[index]))
            {
                return false;
            }
        }

        return true;
    }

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
        if (string.IsNullOrEmpty(path)
            || (!path.Contains(separator == '\\' ? '/' : '\\')
                && !path.Contains(separator == '\\' ? "\\\\" : "//", StringComparison.Ordinal)))
        {
            return path ?? string.Empty;
        }

        StringBuilder normalized = new(path.Length);
        var preserveLeadingPair = path.Length > 1
            && IsSeparator(path[0])
            && IsSeparator(path[1]);
        var previousWasSeparator = false;
        for (var index = 0; index < path.Length; index++)
        {
            var character = path[index];
            var isSeparator = IsSeparator(character);
            if (isSeparator
                && previousWasSeparator
                && !(preserveLeadingPair && index == 1))
            {
                continue;
            }

            normalized.Append(isSeparator ? separator : character);
            previousWasSeparator = isSeparator;
        }

        return normalized.ToString();
    }

    private static bool IsSeparator(char character)
        => character is '/' or '\\';

    private static bool IsHexCharacter(char character)
        => character is >= '0' and <= '9'
            or >= 'a' and <= 'f'
            or >= 'A' and <= 'F';
}
