using LightlessSync.API.Data.Enum;
using LightlessSync.Utils;
using System.Collections.Immutable;

namespace LightlessSync.FileCache;

/// <summary> defines supported replacement formats and their late resource tracking behavior </summary>
internal static class FileReplacementFormatPolicy
{
    internal enum TransientTracking
    {
        Unsupported,
        StaticCaptureOnly,
        Managed,
        RecordingOnly,
    }

    public static ImmutableArray<string> AllowedExtensions { get; } =
        [".mdl", ".tex", ".mtrl", ".tmb", ".pap", ".avfx", ".atex", ".sklb", ".eid", ".phyb", ".pbd", ".scd", ".skp", ".shpk", ".kdb"];

    public static bool IsSupportedPath(string path)
    {
        ReadOnlySpan<char> extension = Path.GetExtension(path.AsSpan());
        return ContainsExtension(extension);
    }

    public static bool IsSupportedCharacterDataPath(string gamePath)
    {
        return !gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) &&
               !gamePath.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase) &&
               !AssetPathClassifier.IsSoundPath(gamePath) &&
               (!AssetPathClassifier.IsVfxPath(gamePath) ||
                gamePath.Contains("/weapon/", StringComparison.OrdinalIgnoreCase) ||
                gamePath.Contains("/equipment/", StringComparison.OrdinalIgnoreCase));
    }

    public static TransientTracking GetTransientTracking(string path)
    {
        ReadOnlySpan<char> extension = Path.GetExtension(path.AsSpan());
        if (extension.Equals(".pbd", StringComparison.OrdinalIgnoreCase))
        {
            return TransientTracking.StaticCaptureOnly;
        }

        if (extension.Equals(".mdl", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".tex", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mtrl", StringComparison.OrdinalIgnoreCase))
        {
            return TransientTracking.RecordingOnly;
        }

        return ContainsExtension(extension)
            ? TransientTracking.Managed
            : TransientTracking.Unsupported;
    }

    public static TransientTracking GetTransientTracking(ObjectKind objectKind, string path)
    {
        ReadOnlySpan<char> extension = Path.GetExtension(path.AsSpan());
        return objectKind == ObjectKind.Pet && extension.Equals(".sklb", StringComparison.OrdinalIgnoreCase)
            ? TransientTracking.StaticCaptureOnly
            : GetTransientTracking(path);
    }

    private static bool ContainsExtension(ReadOnlySpan<char> extension)
    {
        foreach (string allowed in AllowedExtensions)
        {
            if (extension.Equals(allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
