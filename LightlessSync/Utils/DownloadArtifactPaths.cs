using LightlessSync.FileCache;

namespace LightlessSync.Utils
{
    /// <summary> owns download artifact names, shard paths and directory validation </summary>
    internal static class DownloadArtifactPaths
    {
        internal const string DirectoryName = "downloads";
        private const string MiscShardName = "misc";

        internal static string CreatePath(string cacheFolder, string identifier, string extension)
        {
            string filename = identifier + "." + extension;
            if (!string.Equals(Path.GetFileName(filename), filename, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Download artifact names must not contain directory separators.",
                    nameof(identifier));
            }

            string directory = Path.Combine(EnsureDirectory(cacheFolder), GetShard(identifier));
            Directory.CreateDirectory(directory);
            return Path.Combine(directory, filename);
        }

        internal static string GetDirectoryPath(string cacheFolder)
            => Path.Combine(cacheFolder, DirectoryName);

        internal static string EnsureDirectory(string cacheFolder)
        {
            string directory = GetDirectoryPath(cacheFolder);
            Directory.CreateDirectory(directory);
            return directory;
        }

        internal static string GetShard(string identifier)
            => HasHexShardPrefix(identifier) ? identifier[..2].ToUpperInvariant() : MiscShardName;

        internal static bool HasSeparateRawOutput(ReadOnlySpan<char> extension)
            => extension.Equals("bin", StringComparison.OrdinalIgnoreCase) || extension.Equals("tex", StringComparison.OrdinalIgnoreCase)
                || extension.Equals("atex", StringComparison.OrdinalIgnoreCase) || extension.Equals("mdl", StringComparison.OrdinalIgnoreCase);

        internal static bool IsArtifactFile(string path)
        {
            string name = Path.GetFileName(path);
            ReadOnlySpan<char> filename = name.AsSpan();
            bool recognized = filename.EndsWith(".blk", StringComparison.OrdinalIgnoreCase)
                && IsArtifactId(filename[..^4]);
            int separator = filename.IndexOfAny('.', '-');
            if (!recognized && separator > 0 && FileCacheKey.TryNormalizeHash(filename[..separator], out _))
            {
                ReadOnlySpan<char> suffix = filename[separator..];
                ReadOnlySpan<char> wireSuffix = suffix;
                int scopeEnd = suffix[1..].IndexOf('.') + 1;
                if (suffix[0] == '.' && scopeEnd > 1)
                {
                    var scope = suffix[1..scopeEnd];
                    if (HasSeparateRawOutput(scope) || (scope.StartsWith("xubc7-", StringComparison.OrdinalIgnoreCase)
                        && uint.TryParse(scope[6..], System.Globalization.NumberStyles.None, null, out _)))
                        wireSuffix = suffix[scopeEnd..];
                }
                recognized = wireSuffix.Equals(".ascf.bin", StringComparison.OrdinalIgnoreCase)
                    || wireSuffix.Equals(".lz4.bin", StringComparison.OrdinalIgnoreCase)
                    || wireSuffix.Equals(".ascf.bin.etag", StringComparison.OrdinalIgnoreCase)
                    || wireSuffix.Equals(".lz4.bin.etag", StringComparison.OrdinalIgnoreCase)
                    || (suffix.StartsWith("-ingest-", StringComparison.OrdinalIgnoreCase)
                        && suffix.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && IsArtifactId(suffix[8..^4]))
                    || (suffix.Length > 33 && suffix[0] == '.' && IsArtifactId(suffix.Slice(1, 32))
                        && (suffix[33..].Equals(".tmp", StringComparison.OrdinalIgnoreCase)
                            || suffix[33..].Equals(".xubc7.ascf.bin", StringComparison.OrdinalIgnoreCase)));
            }

            string? directory = Path.GetDirectoryName(path);
            return recognized && string.Equals(Path.GetFileName(directory), GetShard(name), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), DirectoryName, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasOnlyArtifacts(string folder)
        {
            foreach (string shard in Directory.EnumerateFileSystemEntries(folder))
            {
                FileAttributes attributes = File.GetAttributes(shard);
                string name = Path.GetFileName(shard);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory
                    || !(name.Equals(MiscShardName, StringComparison.OrdinalIgnoreCase)
                        || (name.Length == 2 && HasHexShardPrefix(name)))) return false;
                foreach (string path in Directory.EnumerateFileSystemEntries(shard))
                {
                    if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                        || !IsArtifactFile(path)) return false;
                }
            }
            return true;
        }

        private static bool HasHexShardPrefix(string name)
            => name.Length >= 2 && Uri.IsHexDigit(name[0]) && Uri.IsHexDigit(name[1]);

        private static bool IsArtifactId(ReadOnlySpan<char> value)
            => value.Length == 32 && Guid.TryParseExact(value, "N", out _);
    }
}
