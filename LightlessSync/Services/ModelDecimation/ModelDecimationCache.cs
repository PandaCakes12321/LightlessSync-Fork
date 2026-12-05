using LightlessSync.FileCache;
using LightlessSync.Utils;

namespace LightlessSync.Services.ModelDecimation;

internal static class ModelDecimationCache
{
    public const string FolderName = "decimated";

    public static string GetPath(string cacheFolder, string hash)
        => Path.Combine(cacheFolder, FolderName, $"{hash}.mdl")
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    public static bool IsCachedOutput(FileCacheEntity entry)
        => entry.IsCacheEntry && ManagedAssetPathUtils.IsDerivedAssetPath(entry.PrefixedFilePath, FolderName);

    public static bool IsCachedOutput(string path, string cacheFolder)
        => ManagedAssetPathUtils.IsDerivedCachePath(path, cacheFolder, FolderName);
}
