namespace LightlessSync.Services.Animation;

public sealed record PapFileLayout(string SourcePath, int HavokPosition, int FooterPosition, int MaxHavokBindingIndex)
{
    public uint? SkeletonId { get; init; }
}

public sealed record PapBindingMetadata(
    string RawSkeletonName,
    string NormalizedSkeletonName,
    int TransformTrackCount,
    int MaxTransformBoneIndex,
    short[] TransformBoneIndices,
    bool HasNegativeTransformBoneIndices,
    bool HasPartitionIndices,
    bool HasAnnotationTracks,
    string AnimationType,
    bool IsCompressed);

public sealed record PapMetadata(
    IReadOnlyList<PapBindingMetadata> Bindings,
    int MaxTransformBoneIndex,
    bool HasCompressedBindings,
    bool HasAnnotationTracks,
    bool HasPartitionIndices)
{
    public bool RequiresPayloadRepair { get; init; }
    public uint? SkeletonId { get; init; }
}

internal sealed record PapMetadataLoadResult(
    PapMetadata Metadata,
    PreparedPapHavok? Payload,
    PapFileLayout? Layout);

internal sealed record PapMetadataLoadOutcome(
    PapMetadataLoadResult? Result,
    AnimationRejection? Rejection = null,
    string? Error = null)
{
    public string? FailureReason => Rejection?.Reason ?? Error;
}

public sealed record PapHavokParseResult(
    bool Success,
    PapMetadata? Metadata,
    string Reason);

public sealed record AnimationSkeletonSourceFile(string GamePath, string ResolvedPath, string? Hash);

[Flags]
public enum AnimationSkeletonTarget
{
    None = 0,
    Body = 1,
    Face = 2,
}

public sealed record SkeletonDefinition(
    string RawName,
    string NormalizedName,
    string BucketKey,
    int BoneCount,
    string Identity,
    string? GamePath,
    string? ResolvedPath,
    Dictionary<string, ushort> BoneNameToIndex,
    Dictionary<ushort, string> IndexToBoneName)
{
    public uint? SkeletonId { get; init; }
    public IReadOnlyList<SkeletonDefinition> RetargetSources { get; init; } = [];
    public AnimationSkeletonTarget? AnimationTargets { get; init; }
}

internal sealed record TargetSkeletonDefinitionSet(
    string Signature,
    IReadOnlyDictionary<string, SkeletonDefinition> Exact,
    IReadOnlyDictionary<string, List<SkeletonDefinition>> ByBucket,
    IReadOnlyList<SkeletonDefinition> Ordered,
    SkeletonDefinition? Primary);

public sealed record PapHavokRebuildResult(bool Success, bool Changed, byte[]? HavokBytes, string Reason);

public sealed record PapValidationResult(bool Success, string Reason);

public sealed record PapTargetFitResult(bool Fits, string Reason)
{
    public bool CanKeepOriginal(PapMetadata metadata) => Fits && !metadata.RequiresPayloadRepair;
}
