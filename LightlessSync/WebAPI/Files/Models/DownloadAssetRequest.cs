using LightlessSync.API.Data;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;

namespace LightlessSync.WebAPI.Files.Models;

/// <summary>Source requirements already resolved for a hash and its appearance references.</summary>
internal readonly record struct DownloadAssetSource(bool Original, Xubc7TextureOutputPolicy? Xubc7);

/// <summary> The representation that can satisfy every reference to one download hash. </summary>
internal readonly record struct DownloadAssetRequest
{
    private readonly bool _restrictedModel;
    private readonly string? _gamePath;

    private DownloadAssetRequest(DownloadAssetKind kind, string? path, bool restrictedModel, bool managedOnly, DownloadAssetSource source)
    {
        Kind = kind;
        _gamePath = path;
        _restrictedModel = restrictedModel;
        ManagedOnly = managedOnly;
        RequiresOriginal = source.Original;
        OutputPolicy = CanOptimizeTexture ? source.Xubc7 : null;
        Extension = kind.FixedStorageExtension(NeedsCanonicalSource) ?? GetPathExtension(path);
    }

    private DownloadAssetKind Kind { get; }
    public bool ManagedOnly { get; }
    private bool RequiresOriginal { get; }
    private bool NeedsCanonicalSource => RequiresOriginal
        || (Kind == DownloadAssetKind.Texture && OutputPolicy is null or { PreserveFormat: true });
    public bool CanOptimizeTexture => Kind == DownloadAssetKind.Texture && !RequiresOriginal;
    public DownloadAssetKind SourceKind => Kind.SourceKind(NeedsCanonicalSource);
    public bool PreferXubc7 { get; init; }
    public Xubc7TextureOutputPolicy? OutputPolicy { get; }
    public string Extension { get; }
    public string GamePath => _gamePath ?? string.Empty;

    private static string GetPathExtension(string? path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        return extension.Length > 1 ? extension[1..].ToString() : "bin";
    }

    public static DownloadAssetRequest Create(FileReplacementData file, Func<string, bool> allowModel,
        Func<IReadOnlyList<string>, Xubc7TextureOutputPolicy?> texturePolicy)
    {
        var paths = file.GamePaths ?? [];
        var kind = AssetPathClassifier.GetDownloadKind(paths, out var selected);
        return CreateForPaths(paths, kind, selected, allowModel,
            new(false, kind == DownloadAssetKind.Texture ? texturePolicy(paths) : null));
    }

    internal static DownloadAssetRequest CreateForPaths(ReadOnlySpan<string> paths, DownloadAssetKind kind,
        string? selected, Func<string, bool> allowModel, DownloadAssetSource source)
    {
        if (kind == DownloadAssetKind.Model)
        {
            foreach (var path in paths)
                if (!string.IsNullOrWhiteSpace(path) && !allowModel(path))
                    return new(kind, path, true, false, source);
        }
        return new(kind, selected, false, selected is null, source);
    }

    public static Dictionary<string, DownloadAssetRequest> Build(IReadOnlyList<FileReplacementData> files,
        Func<string, bool> allowModel, Func<IReadOnlyList<string>, Xubc7TextureOutputPolicy?> texturePolicy,
        CancellationToken token = default)
    {
        Dictionary<string, DownloadAssetRequest> result = new(files.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file is null || string.IsNullOrWhiteSpace(file.Hash))
                continue;
            var request = Create(file, allowModel, texturePolicy);
            if (result.TryGetValue(file.Hash, out var existing))
                request = existing.Merge(request);
            result[file.Hash] = request;
        }
        return result;
    }

    private DownloadAssetRequest Merge(DownloadAssetRequest other)
    {
        var kind = AssetPathClassifier.Combine(Kind, other.Kind);
        bool takeOther = _gamePath is null || (kind == DownloadAssetKind.EffectTexture && Kind != kind)
            || (kind == DownloadAssetKind.Model && !_restrictedModel && other._restrictedModel);
        Xubc7TextureOutputPolicy? policy = (OutputPolicy, other.OutputPolicy) switch
        {
            ({ } left, { } right) when left.MaxDimension == right.MaxDimension => right.PreserveFormat ? left.Preserved : left,
            ({ } left, { } right) when left.PreserveFormat || right.PreserveFormat => Xubc7TextureOutputPolicy.Full.Preserved,
            ({ }, { }) => Xubc7TextureOutputPolicy.Full,
            _ => null,
        };
        return new(kind, takeOther ? other._gamePath : _gamePath, _restrictedModel || other._restrictedModel,
            ManagedOnly || other.ManagedOnly, new(RequiresOriginal || other.RequiresOriginal, policy));
    }

    public string GetClaimKey(string hash, bool derived)
        => derived && OutputPolicy is { } policy
            ? FormattableString.Invariant($"{hash}.xubc7-{policy.MaxDimension}{(policy.PreserveFormat ? "-preserved" : string.Empty)}")
            : DownloadArtifactPaths.HasSeparateRawOutput(Extension) ? $"{hash}.{Extension.ToLowerInvariant()}" : hash;
}
