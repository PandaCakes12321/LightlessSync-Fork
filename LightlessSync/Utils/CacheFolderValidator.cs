using LightlessSync.FileCache;
using LightlessSync.Platform;
using LightlessSync.Services.TextureCompression;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.IO.Enumeration;

namespace LightlessSync.Utils
{
    /// <summary> validates cache directory selection for setup and storage settings </summary>
    public sealed class CacheFolderValidator(IPlatformPaths paths, IUnixCommandRunner commands, ILogger<CacheFolderValidator> logger)
    {
        internal string? Validate(string folder, string penumbra, string game, bool requireEmpty = true)
        {
            string checkedPath = folder;
            string checkedFolder = "cache";
            try
            {
                if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
                    return "Choose an absolute folder path.";
                if (folder.Any(char.IsControl))
                    return "Choose a folder path without control characters.";
                if (!Directory.Exists(folder)) return "Choose an existing folder.";
                string resolved = Resolve(folder, "cache");
                if (Conflicts(penumbra, "Penumbra mod"))
                    return "Keep the cache and Penumbra mod folders separate. Neither can be inside the other.";
                if (Conflicts(game, "game installation"))
                    return "Choose a folder outside your game installation.";
                checkedPath = folder;
                checkedFolder = "cache";
                if (IsCloudPath(folder) || IsCloudPath(resolved))
                    return "Choose a folder outside OneDrive.";
                if (requireEmpty && Directory.EnumerateFileSystemEntries(folder).Any())
                    return "Choose a new, empty folder for the cache.";
                if (!requireEmpty && !HasOnlyCacheFiles(folder))
                    return "Choose an empty folder or an existing Lightless cache. This folder contains other files or linked directories.";
                return CachePathUtils.IsDirectoryWritable(folder) ? null : "Lightless cannot write to this folder. Choose another location.";

                bool Conflicts(string other, string kind)
                    => !string.IsNullOrWhiteSpace(other)
                        && CachePathUtils.AreCanonicalPathsOverlapping(resolved, Resolve(other, kind), paths.SupportsUnix);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or Win32Exception or TimeoutException or DllNotFoundException or EntryPointNotFoundException)
            {
                logger.LogWarning(exception,
                    "Could not validate {FolderKind} directory {Path} while selecting cache directory {CacheFolder} on {HostPlatform} (Wine: {IsWine})",
                    checkedFolder, checkedPath, folder, paths.HostPlatform, paths.IsWine);
                return $"Lightless could not check the {checkedFolder} folder. See /xllog for the cause.";
            }

            string Resolve(string path, string kind)
            {
                checkedPath = path;
                checkedFolder = kind;
                return CachePathUtils.ResolveDirectory(path, paths, commands);
            }
        }

        private static bool HasOnlyCacheFiles(string folder, string? outputFolder = null)
        {
            var entries = new FileSystemEnumerable<bool>(folder, IsAllowed, new EnumerationOptions
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = false,
            });
            return entries.All(static allowed => allowed);

            bool IsAllowed(ref FileSystemEntry entry)
            {
                FileAttributes attributes = entry.Attributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                var name = entry.FileName;
                if ((attributes & FileAttributes.Directory) == 0)
                    return IsCacheFile(name, outputFolder);
                if (outputFolder is not null) return false;
                if (name.Equals(DownloadArtifactPaths.DirectoryName, StringComparison.OrdinalIgnoreCase))
                    return DownloadArtifactPaths.HasOnlyArtifacts(entry.ToFullPath());
                if (name.Equals(CacheUsagePaths.DirectoryName, StringComparison.OrdinalIgnoreCase))
                    return CacheUsagePaths.HasOnlyUsageFiles(entry.ToFullPath());
                return ManagedAssetPathUtils.IsDerivedDirectory(name) && HasOnlyCacheFiles(entry.ToFullPath(), name.ToString());
            }
        }

        private static bool IsCacheFile(ReadOnlySpan<char> name, string? outputFolder)
        {
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                || FileCacheKey.IsValidHash(Path.GetFileNameWithoutExtension(name).Trim())) return true;
            int separator = name.IndexOf('.');
            if (separator <= 0) return false;
            var hash = name[..separator].Trim();
            if (!FileCacheKey.IsValidHash(hash)) return false;
            if (string.Equals(outputFolder, TextureDerivedCacheService.Xubc7FolderName, StringComparison.OrdinalIgnoreCase))
                return Xubc7TextureCacheKey.TryParseConvertedFileName(hash, name, out _);
            return string.Equals(outputFolder, TextureDownscaleService.FolderName, StringComparison.OrdinalIgnoreCase)
                && Xubc7TextureCacheKey.IsOptimizedFileName(hash, name);
        }

        private static bool IsCloudPath(string path)
            => path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.Equals("OneDrive", StringComparison.OrdinalIgnoreCase)
                    || part.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase));
    }
}
