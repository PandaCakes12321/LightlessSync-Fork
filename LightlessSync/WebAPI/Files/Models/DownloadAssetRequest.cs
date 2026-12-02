using LightlessSync.API.Data;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;

namespace LightlessSync.WebAPI.Files.Models;

/// <summary> The representation that can satisfy every reference to one download hash. </summary>
internal readonly record struct DownloadAssetRequest
{
    private readonly bool _restrictedModel;
    private readonly string? _gamePath;

    private DownloadAssetRequest(DownloadAssetKind kind, string? path, bool restrictedModel, bool managedOnly,
        bool original, Xubc7TextureOutputPolicy outputPolicy)
    {
        Kind = kind;
        _gamePath = path;
        _restrictedModel = restrictedModel;
        ManagedOnly = managedOnly;
        RequiresOriginal = original;
        OutputPolicy = CanUseXubc7 ? outputPolicy : Xubc7TextureOutputPolicy.Full;
        Extension = kind.FixedStorageExtension(original) ?? GetPathExtension(path);
    }

    private DownloadAssetKind Kind { get; }
    public bool ManagedOnly { get; }
    private bool RequiresOriginal { get; }
    public DownloadAssetKind SourceKind => Kind.SourceKind(RequiresOriginal);
    public bool CanUseXubc7 => SourceKind == DownloadAssetKind.Texture;
    public bool PreferXubc7 { get; init; }
    public Xubc7TextureOutputPolicy OutputPolicy { get; }
    public string Extension { get; }
    public string GamePath => _gamePath ?? string.Empty;

    private static string GetPathExtension(string? path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        return extension.Length > 1 ? extension[1..].ToString() : "bin";
    }

    public static DownloadAssetRequest Create(FileReplacementData file, Func<string, bool> allowModel,
        Func<IEnumerable<string>, Xubc7TextureOutputPolicy> texturePolicy, bool original = false)
    {
        var paths = file.GamePaths ?? [];
        var kind = AssetPathClassifier.GetDownloadKind(paths, out var selected);
        if (kind == DownloadAssetKind.Model)
        {
            foreach (var path in paths)
                if (!string.IsNullOrWhiteSpace(path) && !allowModel(path))
                    return new(kind, path, true, false, original, default);
        }
        return new(kind, selected, false, selected is null, original,
            kind == DownloadAssetKind.Texture && !original ? texturePolicy(paths) : default);
    }

    public static Dictionary<string, DownloadAssetRequest> Build(IReadOnlyList<FileReplacementData> files,
        Func<string, bool> allowModel, Func<IEnumerable<string>, Xubc7TextureOutputPolicy> texturePolicy,
        Func<string, bool>? requiresOriginal = null, CancellationToken token = default, bool preferXubc7 = false)
    {
        Dictionary<string, DownloadAssetRequest> result = new(files.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file is null || string.IsNullOrWhiteSpace(file.Hash))
                continue;
            var request = Create(file, allowModel, texturePolicy, requiresOriginal?.Invoke(file.Hash) == true);
            if (result.TryGetValue(file.Hash, out var existing))
                request = existing.Merge(request);
            result[file.Hash] = request with { PreferXubc7 = preferXubc7 && request.CanUseXubc7 };
        }
        return result;
    }

    private DownloadAssetRequest Merge(DownloadAssetRequest other)
    {
        var kind = AssetPathClassifier.Combine(Kind, other.Kind);
        bool takeOther = _gamePath is null || (kind == DownloadAssetKind.EffectTexture && Kind != kind)
            || (kind == DownloadAssetKind.Model && !_restrictedModel && other._restrictedModel);
        return new(kind, takeOther ? other._gamePath : _gamePath, _restrictedModel || other._restrictedModel,
            ManagedOnly || other.ManagedOnly, RequiresOriginal || other.RequiresOriginal,
            OutputPolicy == other.OutputPolicy ? OutputPolicy : Xubc7TextureOutputPolicy.Full);
    }

    public string GetClaimKey(string hash, bool derived)
        => derived && CanUseXubc7 ? FormattableString.Invariant($"{hash}.xubc7-{OutputPolicy.MaxDimension}")
            : DownloadArtifactPaths.HasSeparateRawOutput(Extension) ? $"{hash}.{Extension.ToLowerInvariant()}" : hash;
}
