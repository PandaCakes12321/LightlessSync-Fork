using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightlessSync.Services.Animation;

internal sealed class AnimationRuntimeCacheSnapshot
{
    public int Version { get; set; } = 1;
    public string GameDataVersion { get; set; } = string.Empty;
    public Dictionary<string, CachedPapMetadataCacheEntry> PapMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CachedSkeletonCapabilityCacheEntry> SkeletonCapabilities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class CachedPapMetadataCacheEntry
{
    internal const int CurrentRevision = 5;
    public int Revision { get; set; }
    public bool RequiresPayloadRepair { get; set; }
    public uint? SkeletonId { get; set; }
    public List<CachedPapBindingMetadataCacheEntry> Bindings { get; set; } = [];
    public int MaxTransformBoneIndex { get; set; } = -1;
    public bool HasCompressedBindings { get; set; }
    public bool HasAnnotationTracks { get; set; }
    public bool HasPartitionIndices { get; set; }
    public DateTime LastSeenUtc { get; set; }

    internal CachedPapMetadataCacheEntry Copy()
    {
        var copy = (CachedPapMetadataCacheEntry)MemberwiseClone();
        copy.Bindings = Bindings.Select(static binding => binding.Copy()).ToList();
        return copy;
    }

    internal static CachedPapMetadataCacheEntry FromMetadata(PapMetadata metadata)
        => new()
        {
            Revision = CurrentRevision,
            RequiresPayloadRepair = metadata.RequiresPayloadRepair,
            SkeletonId = metadata.SkeletonId,
            Bindings = metadata.Bindings.Select(CachedPapBindingMetadataCacheEntry.FromMetadata).ToList(),
            MaxTransformBoneIndex = metadata.MaxTransformBoneIndex,
            HasCompressedBindings = metadata.HasCompressedBindings,
            HasAnnotationTracks = metadata.HasAnnotationTracks,
            HasPartitionIndices = metadata.HasPartitionIndices,
        };

    internal PapMetadata ToMetadata()
        => new(Bindings.Select(static binding => binding.ToMetadata()).ToArray(), MaxTransformBoneIndex,
            HasCompressedBindings, HasAnnotationTracks, HasPartitionIndices)
        {
            RequiresPayloadRepair = RequiresPayloadRepair,
            SkeletonId = SkeletonId,
        };
}

internal sealed class CachedPapBindingMetadataCacheEntry
{
    public string RawSkeletonName { get; set; } = string.Empty;
    public string NormalizedSkeletonName { get; set; } = string.Empty;
    public int TransformTrackCount { get; set; }
    public int MaxTransformBoneIndex { get; set; } = -1;
    public List<short> TransformBoneIndices { get; set; } = [];
    public bool HasNegativeTransformBoneIndices { get; set; }
    public bool HasPartitionIndices { get; set; }
    public bool HasAnnotationTracks { get; set; }
    public string AnimationType { get; set; } = string.Empty;
    public bool IsCompressed { get; set; }

    internal CachedPapBindingMetadataCacheEntry Copy()
    {
        var copy = (CachedPapBindingMetadataCacheEntry)MemberwiseClone();
        copy.TransformBoneIndices = [.. TransformBoneIndices];
        return copy;
    }

    internal static CachedPapBindingMetadataCacheEntry FromMetadata(PapBindingMetadata metadata)
        => new()
        {
            RawSkeletonName = metadata.RawSkeletonName,
            NormalizedSkeletonName = metadata.NormalizedSkeletonName,
            TransformTrackCount = metadata.TransformTrackCount,
            MaxTransformBoneIndex = metadata.MaxTransformBoneIndex,
            TransformBoneIndices = [.. metadata.TransformBoneIndices],
            HasNegativeTransformBoneIndices = metadata.HasNegativeTransformBoneIndices,
            HasPartitionIndices = metadata.HasPartitionIndices,
            HasAnnotationTracks = metadata.HasAnnotationTracks,
            AnimationType = metadata.AnimationType,
            IsCompressed = metadata.IsCompressed,
        };

    internal PapBindingMetadata ToMetadata()
        => new(RawSkeletonName, NormalizedSkeletonName, TransformTrackCount, MaxTransformBoneIndex,
            [.. TransformBoneIndices], HasNegativeTransformBoneIndices, HasPartitionIndices,
            HasAnnotationTracks, AnimationType, IsCompressed);
}

internal sealed class CachedSkeletonCapabilityCacheEntry
{
    internal const int CurrentRevision = 1;
    public int Revision { get; set; }
    public uint? SkeletonId { get; set; }
    public List<CachedSkeletonCapabilityCacheEntry> RetargetSources { get; set; } = [];
    public string RawName { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string BucketKey { get; set; } = string.Empty;
    public int BoneCount { get; set; }
    public string Identity { get; set; } = string.Empty;
    public string? GamePath { get; set; }
    public string? ResolvedPath { get; set; }
    public Dictionary<string, ushort> BoneNameToIndex { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<ushort, string> IndexToBoneName { get; set; } = [];
    public DateTime LastSeenUtc { get; set; }

    internal static CachedSkeletonCapabilityCacheEntry FromDefinition(SkeletonDefinition definition)
        => new()
        {
            Revision = CurrentRevision,
            SkeletonId = definition.SkeletonId,
            RetargetSources = definition.RetargetSources.Select(FromDefinition).ToList(),
            RawName = definition.RawName,
            NormalizedName = definition.NormalizedName,
            BucketKey = definition.BucketKey,
            BoneCount = definition.BoneCount,
            Identity = definition.Identity,
            GamePath = definition.GamePath,
            ResolvedPath = AnimationSkeletonUtility.NormalizeCacheResolvedPath(definition.Identity, definition.ResolvedPath),
            BoneNameToIndex = new(definition.BoneNameToIndex, StringComparer.OrdinalIgnoreCase),
            IndexToBoneName = new(definition.IndexToBoneName),
        };

    internal SkeletonDefinition ToDefinition()
        => new(RawName, NormalizedName, BucketKey, BoneCount, Identity, GamePath,
            AnimationSkeletonUtility.NormalizeCacheResolvedPath(Identity, ResolvedPath),
            new(BoneNameToIndex, StringComparer.OrdinalIgnoreCase), new(IndexToBoneName))
        {
            SkeletonId = SkeletonId,
            RetargetSources = RetargetSources.Select(static source => source.ToDefinition()).ToArray(),
        };

    internal CachedSkeletonCapabilityCacheEntry Copy()
    {
        var copy = (CachedSkeletonCapabilityCacheEntry)MemberwiseClone();
        copy.ResolvedPath = AnimationSkeletonUtility.NormalizeCacheResolvedPath(Identity, ResolvedPath);
        copy.BoneNameToIndex = new(BoneNameToIndex, StringComparer.OrdinalIgnoreCase);
        copy.IndexToBoneName = new(IndexToBoneName);
        copy.RetargetSources = RetargetSources.Select(static source => source.Copy()).ToList();
        return copy;
    }
}

internal sealed class CachedPapAnimationTypeJsonConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? string.Empty,
            JsonTokenType.Number when reader.TryGetInt32(out var code) => DecodeAnimationType(code),
            JsonTokenType.Null => string.Empty,
            _ => throw new JsonException($"Unexpected PAP animation type token {reader.TokenType}"),
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (TryEncodeAnimationType(value, out var code))
        {
            writer.WriteNumberValue(code);
            return;
        }

        writer.WriteStringValue(value);
    }

    private static bool TryEncodeAnimationType(string? value, out int code)
    {
        switch (value)
        {
            case "InterleavedAnimation":
                code = 1;
                return true;
            case "SplineCompressedAnimation":
                code = 2;
                return true;
            case "PredictiveCompressedAnimation":
                code = 3;
                return true;
            case "QuantizedCompressedAnimation":
                code = 4;
                return true;
            default:
                code = 0;
                return false;
        }
    }

    private static string DecodeAnimationType(int code)
        => code switch
        {
            1 => "InterleavedAnimation",
            2 => "SplineCompressedAnimation",
            3 => "PredictiveCompressedAnimation",
            4 => "QuantizedCompressedAnimation",
            _ => string.Empty,
        };
}
