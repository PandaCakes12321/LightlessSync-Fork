namespace LightlessSync.Utils;

internal enum DownloadAssetKind
{
    Original,
    Texture,
    EffectTexture,
    Mixed,
    Model,
}

public static class AssetPathClassifier
{
    public static bool IsSoundPath(string path)
        => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);

    public static bool IsAnimationPath(string path)
        => path.EndsWith("tmb", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("pap", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("sklb", StringComparison.OrdinalIgnoreCase);

    public static bool IsVfxPath(string path)
        => IsEffectTexturePath(path)
            || path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase);

    internal static bool IsEffectTexturePath(string? path)
        => path?.EndsWith(".atex", StringComparison.OrdinalIgnoreCase) == true;

    public static bool IsPapPath(string path)
        => path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase);

    public static bool IsSklbPath(string path)
        => path.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase);

    public static bool IsTexturePath(string path)
        => path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase);

    internal static DownloadAssetKind GetDownloadKind(ReadOnlySpan<string> paths, out string? representative)
    {
        representative = null;
        DownloadAssetKind? kind = null;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            if (IsEffectTexturePath(path))
            {
                representative = path;
                return DownloadAssetKind.EffectTexture;
            }
            representative ??= path;
            var next = IsTexturePath(path) ? DownloadAssetKind.Texture
                : IsModelPath(path) ? DownloadAssetKind.Model : DownloadAssetKind.Original;
            kind = kind is null ? next : Combine(kind.Value, next);
        }
        return kind ?? DownloadAssetKind.Original;
    }

    internal static DownloadAssetKind Combine(DownloadAssetKind left, DownloadAssetKind right)
        => left == right ? left
            : left == DownloadAssetKind.EffectTexture || right == DownloadAssetKind.EffectTexture
                ? DownloadAssetKind.EffectTexture : DownloadAssetKind.Mixed;

    internal static DownloadAssetKind SourceKind(this DownloadAssetKind kind, bool requireOriginal)
        => kind == DownloadAssetKind.Mixed || (requireOriginal && kind != DownloadAssetKind.EffectTexture) ? DownloadAssetKind.Original : kind;

    internal static string? FixedStorageExtension(this DownloadAssetKind kind, bool requireOriginal)
        => kind switch
        {
            DownloadAssetKind.EffectTexture => "atex",
            DownloadAssetKind.Texture => requireOriginal ? "bin" : "tex",
            DownloadAssetKind.Model => requireOriginal ? "bin" : "mdl",
            DownloadAssetKind.Mixed => "bin",
            _ => null,
        };

    internal static bool IsNeutralOriginal(string path, string requiredExtension)
        => path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
            && (requiredExtension.Equals(".tex", StringComparison.OrdinalIgnoreCase) || requiredExtension.Equals(".mdl", StringComparison.OrdinalIgnoreCase));

    public static bool IsModelPath(string path)
        => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);
}
