using System.Globalization;

namespace LightlessSync.FileCache;

internal readonly record struct FileCacheCsvParseResult(
    FileCacheEntity Entity,
    bool HasPersistedContentHash,
    bool HasInvalidContentHash);

internal static class FileCacheCsv
{
    public const char Delimiter = '|';
    public const int Version = 1;
    public const string VersionHeaderPrefix = "#lightless-file-cache-version:";

    public static bool IsVersionHeader(string? line)
        => !string.IsNullOrEmpty(line)
            && line.StartsWith(VersionHeaderPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseVersion(string? line, out int version)
    {
        version = 0;
        return IsVersionHeader(line)
            && int.TryParse(
                line.AsSpan(VersionHeaderPrefix.Length),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out version);
    }

    public static bool TryParseEntry(string line, out FileCacheCsvParseResult result, out string error)
        => TryParseEntry(line.AsSpan(), out result, out error);

    public static bool TryParseEntry(ReadOnlySpan<char> line, out FileCacheCsvParseResult result, out string error)
    {
        result = default;
        error = string.Empty;

        Span<Range> fields = stackalloc Range[7];
        var fieldCount = line.Split(fields, Delimiter, StringSplitOptions.None);
        if (fieldCount < 3)
        {
            error = $"Expected at least 3 fields, received {fieldCount}";
            return false;
        }

        var rawHash = line[fields[0]].Trim();
        if (!FileCacheKey.TryNormalizeHash(rawHash, out var hash))
        {
            error = $"Invalid 40 or 64 character hash: {rawHash.ToString()}";
            return false;
        }

        var path = line[fields[1]].ToString();
        var size = ParseNullableInt64(line, fields, fieldCount, 3);
        var compressedSize = ParseNullableInt64(line, fields, fieldCount, 4);
        var contentHash = hash;
        var hasPersistedContentHash = false;
        var hasInvalidContentHash = false;

        if (fieldCount > 5)
        {
            var rawContentHash = line[fields[5]].Trim();
            if (!rawContentHash.IsEmpty)
            {
                if (FileCacheKey.TryNormalizeHash(rawContentHash, out var parsedContentHash))
                {
                    contentHash = parsedContentHash;
                    hasPersistedContentHash = true;
                }
                else
                {
                    hasInvalidContentHash = true;
                }
            }
        }

        var rawTicks = line[fields[2]].Trim();
        FileCacheEntity entity;
        if (long.TryParse(rawTicks, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
        {
            entity = new FileCacheEntity(hash, path, ticks, size, compressedSize, contentHash);
        }
        else
        {
            entity = new FileCacheEntity(hash, path, line[fields[2]].ToString(), size, compressedSize, contentHash);
        }

        result = new FileCacheCsvParseResult(entity, hasPersistedContentHash, hasInvalidContentHash);
        return true;
    }

    private static long? ParseNullableInt64(ReadOnlySpan<char> line, ReadOnlySpan<Range> fields, int fieldCount, int fieldIndex)
        => fieldCount > fieldIndex
            && long.TryParse(line[fields[fieldIndex]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= 0
                ? value
                : null;
}
