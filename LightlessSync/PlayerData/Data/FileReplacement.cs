using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Data;

public class FileReplacement
{
    public FileReplacement(string[] gamePaths, string filePath)
    {
        GamePaths = gamePaths.Select(NormalizeGamePath).ToHashSet(StringComparer.Ordinal);
        ResolvedPath = NormalizeResolvedPath(filePath);
    }

    public HashSet<string> GamePaths { get; init; }

    public bool HasFileReplacement => GamePaths.Count >= 1
        && GamePaths.Any(p => !string.Equals(p, ResolvedPath, StringComparison.OrdinalIgnoreCase));

    public string Hash { get; set; } = string.Empty;
    public bool IsFileSwap => IsSwapPath(ResolvedPath, GamePaths);
    public string ResolvedPath { get; init; }

    internal static bool IsSwapPath(string resolvedPath, IEnumerable<string> gamePaths)
        => !Path.IsPathRooted(resolvedPath) && !gamePaths.Any(Path.IsPathRooted);

    internal static string NormalizeGamePath(string path)
        => path.Replace('\\', '/').ToLowerInvariant();

    public FileReplacementData ToFileReplacementDto()
    {
        var gamePaths = GamePaths.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        return new FileReplacementData
        {
            GamePaths = gamePaths,
            Hash = Hash,
            FileSwapPath = IsFileSwap ? ResolvedPath : string.Empty,
        };
    }

    public override string ToString()
    {
        return $"HasReplacement:{HasFileReplacement},IsFileSwap:{IsFileSwap} - {string.Join(",", GamePaths)} => {ResolvedPath}";
    }

    internal static string NormalizeResolvedPath(string path)
    {
        string normalized = path.Replace('\\', '/');
        return Path.IsPathRooted(normalized) ? normalized : normalized.ToLowerInvariant();
    }
}