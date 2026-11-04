using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Playback;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using System.Buffers;
using System.Runtime.InteropServices;
using HkaQuantizedCompressedAnimation = LightlessSync.Services.Animation.PapHavokRuntimeService.HkaQuantizedCompressedAnimation;

namespace LightlessSync.Services.Animation;

internal readonly record struct SkeletonMappingValidationFailure(string Reason, int Index = -1, int Value = 0, int Limit = 0);
internal readonly record struct SkeletonMappingOutputShape(
    int SourceBoneCount,
    int SourceCapacity,
    int DestinationBoneCount,
    int DestinationTrackCount);

internal static unsafe partial class SkeletonMappingValidator
{
    [StructLayout(LayoutKind.Explicit, Size = 0x40)]
    private struct NativeSimpleMapping
    {
        [FieldOffset(0x00)] public short BoneA;
        [FieldOffset(0x02)] public short BoneB;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x70)]
    private struct NativeChainMapping
    {
        [FieldOffset(0x00)] public short StartBoneA;
        [FieldOffset(0x02)] public short EndBoneA;
        [FieldOffset(0x04)] public short StartBoneB;
        [FieldOffset(0x06)] public short EndBoneB;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x40)]
    private struct NativeMirroredAnimation
    {
        [FieldOffset(0x00)] public hkaAnimation Animation;
        [FieldOffset(0x38)] public hkaAnimation* Child;
    }

    private readonly record struct SamplingContract(
        AnimationSamplingPath Path,
        int TransformCapacity,
        int FloatCapacity,
        bool IsMirrored);

    private const int MaxNativeShortCount = short.MaxValue;
    private const int StackBoneMapLimit = 512;

    public static bool TryValidateMapper(
        hkaDefaultAnimationControl* control,
        hkaSkeletonMapper* mapper,
        out SkeletonMappingOutputShape outputShape,
        out SkeletonMappingValidationFailure failure)
    {
        outputShape = default;
        failure = default;
        if (control == null)
            return Fail("missing animation control", out failure);

        var binding = ((hkaAnimationControl*)control)->Binding.ptr;
        if (binding == null)
            return Fail("missing animation binding", out failure);

        return TryValidateMapping(binding, mapper, out outputShape, out failure);
    }

    public static bool TryValidateControl(
        hkaAnimatedSkeleton* animatedSkeleton,
        hkaAnimationControl* control,
        hkaSkeletonMapper* mapper,
        out SkeletonMappingValidationFailure failure,
        bool samplingCorrectionsEnabled = false)
    {
        failure = default;
        if (animatedSkeleton == null)
            return Fail("missing animated skeleton", out failure);
        if (control == null)
            return Fail("missing animation control", out failure);

        var binding = control->Binding.ptr;
        if (binding == null)
            return true;

        var animation = binding->Animation.ptr;
        if (animation == null)
            return Fail("missing animation", out failure);

        var skeleton = animatedSkeleton->Skeleton;
        if (skeleton == null)
            return Fail("missing animation skeleton", out failure);

        if (mapper != null && !TryValidateMapping(binding, mapper, out _, out failure, skeleton))
            return false;

        // havok samples direct controls into the active skeleton and mapped controls into mapper SkeletonA before retargeting
        var transformSkeleton = mapper == null ? skeleton : mapper->Mapping.SkeletonA.ptr;
        if (transformSkeleton == null
         || !TryValidateTransformSkeleton(transformSkeleton, out var boneCount, out failure)
         || !TryValidateFloatSkeleton(skeleton, out var floatSlotCount, out failure)
         || !TryGetSamplingContract(animation, out var sampledAnimation, out var sampling, out failure))
        {
            return false;
        }

        var activeBoneCount = boneCount;
        if (mapper != null && !TryValidateTransformSkeleton(skeleton, out activeBoneCount, out failure))
            return false;
        var referenceBoneCount = mapper != null && samplingCorrectionsEnabled ? boneCount : activeBoneCount;

        PartitionSampling partitions = default;
        if (binding->PartitionIndices.Length != 0 && !TryValidatePartitions(
                control,
                skeleton,
                activeBoneCount,
                boneCount,
                out partitions,
                out failure))
        {
            return false;
        }

        if (!TryValidateTrackSampling(
                control, sampling, TrackKind.Transform,
                outputCapacity: boneCount,
                referenceCount: referenceBoneCount,
                mapped: mapper != null,
                partitions: partitions,
                out var transformRequest,
                out failure)
         || !TryValidateTrackSampling(
                control, sampling, TrackKind.Float,
                outputCapacity: floatSlotCount,
                referenceCount: floatSlotCount,
                mapped: mapper != null,
                partitions: default,
                out var floatRequest,
                out failure))
        {
            return false;
        }

        if (!samplingCorrectionsEnabled && !TryValidateUncorrectedTrackMaps(binding, mapper != null, out failure))
            return false;

        if (!sampling.IsMirrored
         && sampling.Path is AnimationSamplingPath.PredictiveReferencePose or AnimationSamplingPath.QuantizedPacked
         && transformRequest > referenceBoneCount)
        {
            return Fail("packed animation reference transforms", -1, transformRequest, referenceBoneCount, out failure);
        }

        if (sampling.Path == AnimationSamplingPath.PredictiveReferencePose)
        {
            var predictive = (PapHavokRuntimeService.HkaPredictiveCompressedAnimation*)sampledAnimation;

            if (sampling.IsMirrored)
            {
                if (!TryValidatePredictivePartialReferences(predictive->NumBones, predictive->NumFloatSlots,
                        referenceBoneCount, floatSlotCount, out failure))
                    return false;

                transformRequest = predictive->NumBones;
            }

            if (transformRequest == 0)
                return true;

            if (!TryGetSpan(predictive->IntData, out var indices))
                return Fail("invalid predictive integer data", out failure);

            return TryValidatePredictiveRotationTable(indices, predictive->RotationIndicesOffset,
                transformRequest, sampling.IsMirrored, out failure);
        }

        return sampling.Path != AnimationSamplingPath.QuantizedPacked
            || TryValidateQuantizedData(
                (HkaQuantizedCompressedAnimation*)sampledAnimation,
                transformRequest,
                floatRequest,
                sampling.IsMirrored,
                referenceBoneCount,
                floatSlotCount,
                out failure);
    }

    internal static bool TryValidatePredictivePartialReferences(int encodedTransformCount, int encodedFloatCount,
        int referenceTransformCount, int referenceFloatCount, out SkeletonMappingValidationFailure failure)
    {
        failure = default;

        if (encodedTransformCount < 0 || encodedTransformCount > referenceTransformCount)
            return Fail("predictive partial reference transforms", -1, encodedTransformCount, referenceTransformCount, out failure);

        if (encodedFloatCount < 0 || encodedFloatCount > referenceFloatCount)
            return Fail("predictive partial reference floats", -1, encodedFloatCount, referenceFloatCount, out failure);

        return true;
    }

    internal static bool TryValidatePredictiveRotationTable(ReadOnlySpan<ushort> data, int offset,
        int transformRequest, bool partialSampling, out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (transformRequest < 0)
            return Fail("invalid predictive transform request", -1, transformRequest, 0, out failure);

        if (transformRequest == 0)
            return true;

        if (offset < 0)
            return Fail("invalid predictive rotation offset", -1, offset, data.Length, out failure);

        long count = (long)data.Length - offset - 8;

        if (count < int.MinValue)
            return Fail("invalid predictive rotation offset", -1, offset, data.Length, out failure);

        if (count <= 0)
            return true;

        long allocatedTransforms = partialSampling ? ((long)transformRequest + 3) & ~3L : transformRequest;
        long bytes = (48 * allocatedTransforms + 127) & ~127L;
        long capacity = (bytes + 16) / 48;
        long nativeLimit = 12L * transformRequest;
        ReadOnlySpan<ushort> indices = data.Slice(offset, (int)count);
        int i = 0;

        for (; i < (indices.Length & ~3) - 4; i += 4)
        {
            if (indices[i + 3] >= nativeLimit)
                break;

            for (int lane = 0; lane < 4; ++lane)
                if (indices[i + lane] >= capacity)
                    return Fail("predictive rotation destination", i + lane, indices[i + lane], (int)capacity, out failure);
        }

        for (; i < indices.Length; ++i)
        {
            if (indices[i] >= nativeLimit)
                break;

            if (indices[i] >= capacity)
                return Fail("predictive rotation destination", i, indices[i], (int)capacity, out failure);
        }

        return true;
    }

    private static bool TryGetSamplingContract(
        hkaAnimation* animation,
        out hkaAnimation* sampledAnimation,
        out SamplingContract contract,
        out SkeletonMappingValidationFailure failure)
    {
        sampledAnimation = animation;
        contract = default;
        failure = default;
        if (!SkeletonMappingValidationUtility.TryGetSamplingPath(animation->Type, out var path))
            return Fail("unsupported animation type", -1, (int)animation->Type, 0, out failure);

        var isMirrored = path == AnimationSamplingPath.Mirrored;
        if (isMirrored)
        {
            sampledAnimation = ((NativeMirroredAnimation*)animation)->Child;
            if (sampledAnimation == null
             || !SkeletonMappingValidationUtility.TryGetSamplingPath(sampledAnimation->Type, out path)
             || path is AnimationSamplingPath.Mirrored or AnimationSamplingPath.Unsupported)
            {
                return Fail(
                    "invalid mirrored animation child",
                    -1,
                    sampledAnimation == null ? -1 : (int)sampledAnimation->Type,
                    0,
                    out failure);
            }
        }

        contract = new SamplingContract(
            path,
            sampledAnimation->NumberOfTransformTracks,
            sampledAnimation->NumberOfFloatTracks,
            isMirrored);
        return true;
    }

    private static bool TryValidateQuantizedData(
        HkaQuantizedCompressedAnimation* animation,
        int transformRequest,
        int floatRequest,
        bool partialSampling,
        int referenceTransformCount,
        int referenceFloatCount,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (!TryGetSpan(animation->Data, out var data))
        {
            return Fail(
                "invalid quantized data",
                -1,
                animation->Data.Length,
                sizeof(QuantizedAnimationHeader),
                out failure);
        }

        return partialSampling
            ? TryValidateQuantizedPartialData(data, referenceTransformCount, referenceFloatCount, out failure)
            : TryValidateQuantizedData(data, transformRequest, floatRequest, out failure);
    }

    internal static bool TryValidateQuantizedPartialData(ReadOnlySpan<byte> data, int referenceTransformCount,
        int referenceFloatCount, out SkeletonMappingValidationFailure failure)
    {
        if (data.Length < sizeof(QuantizedAnimationHeader))
            return Fail("invalid quantized data", -1, data.Length, sizeof(QuantizedAnimationHeader), out failure);

        var header = MemoryMarshal.Read<QuantizedAnimationHeader>(data);

        if (header.SerializedTransformMaskCount > referenceTransformCount)
            return Fail("quantized partial reference transforms", -1, header.SerializedTransformMaskCount, referenceTransformCount, out failure);

        if (header.SerializedFloatMaskCount > referenceFloatCount)
            return Fail("quantized partial reference floats", -1, header.SerializedFloatMaskCount, referenceFloatCount, out failure);

        return TryValidateQuantizedData(data, header.SerializedTransformMaskCount, header.SerializedFloatMaskCount, out failure);
    }

    internal static bool TryValidateQuantizedData(
        ReadOnlySpan<byte> data,
        int transformRequest,
        int floatRequest,
        out SkeletonMappingValidationFailure failure)
        => QuantizedPayloadValidator.TryValidateLayout(data, transformRequest, floatRequest, out _, out failure);

    private readonly ref struct MappingView(ReadOnlySpan<short> parentsA, ReadOnlySpan<short> parentsB,
        ReadOnlySpan<NativeSimpleMapping> simple, ReadOnlySpan<NativeChainMapping> chains)
    {
        public readonly ReadOnlySpan<short> ParentsA = parentsA;
        public readonly ReadOnlySpan<short> ParentsB = parentsB;
        public readonly ReadOnlySpan<NativeSimpleMapping> Simple = simple;
        public readonly ReadOnlySpan<NativeChainMapping> Chains = chains;
    }

    internal static bool TryValidateRetargetSource(hkaSkeletonMapper* mapper, hkaSkeleton* destination)
        => mapper != null && mapper->Mapping.SkeletonB.ptr == destination
        && TryReadMapping(mapper, true, out var view, out _)
        && TryValidateMappings(view.Simple, view.Chains, view.ParentsA, view.ParentsB, [], out _, out _);

    internal static bool TryValidateMapping(hkaAnimationBinding* binding, hkaSkeletonMapper* mapper,
        out SkeletonMappingOutputShape outputShape, out SkeletonMappingValidationFailure failure,
        hkaSkeleton* samplingDestination = null)
    {
        outputShape = default;
        failure = default;
        if (binding == null)
            return Fail("missing animation binding", out failure);
        var animation = binding->Animation.ptr;
        if (animation == null)
            return Fail("missing animation", out failure);
        if (!TryReadMapping(mapper, binding->BlendHint.Storage is 1 or 2, out var view, out failure)
         || !TryValidateBinding(binding, animation, view.ParentsA.Length, out var tracks, out var capacity, out failure)
         || !TryValidateMappings(view.Simple, view.Chains, view.ParentsA, view.ParentsB, tracks, out var destinations, out failure))
            return false;

        // The sampling worker rebuilds SkeletonB from the owner, retaining the original mapping indices.
        if (samplingDestination != null && samplingDestination != mapper->Mapping.SkeletonB.ptr
         && (!TryValidateSkeleton(samplingDestination, "sampling destination", true, out var parents, out failure)
          || !TryValidateMappings(view.Simple, view.Chains, view.ParentsA, parents, tracks, out _, out failure)))
            return false;

        outputShape = new(view.ParentsA.Length, capacity, view.ParentsB.Length, destinations);
        return true;
    }

    private static bool TryReadMapping(hkaSkeletonMapper* mapper, bool requireSourcePose,
        out MappingView view, out SkeletonMappingValidationFailure failure)
    {
        view = default;
        failure = default;
        if (mapper == null)
            return Fail("missing skeleton mapper", out failure);
        var mapping = &mapper->Mapping;
        var skeletonA = mapping->SkeletonA.ptr;
        var skeletonB = mapping->SkeletonB.ptr;
        if (skeletonA == null)
            return Fail("missing source skeleton", out failure);
        if (skeletonB == null)
            return Fail("missing destination skeleton", out failure);
        if (!TryValidateSkeleton(skeletonA, "source", requireSourcePose, out var parentsA, out failure)
         || !TryValidateSkeleton(skeletonB, "destination", true, out var parentsB, out failure))
            return false;
        if (!TryGetPaddedNativeSpan<hkaSkeletonMapperData.SimpleMapping, NativeSimpleMapping>(mapping->SimpleMappings, out var simple)
         || !TryGetPaddedNativeSpan<hkaSkeletonMapperData.ChainMapping, NativeChainMapping>(mapping->ChainMappings, out var chains))
            return Fail("invalid mapper array", out failure);
        if (simple.Length > MaxNativeShortCount)
            return Fail("simple mapping count", -1, simple.Length, MaxNativeShortCount, out failure);
        if (chains.Length > MaxNativeShortCount)
            return Fail("chain mapping count", -1, chains.Length, MaxNativeShortCount, out failure);
        // Animation mapping carries this array but does not use its bone indices.
        if (mapping->KeepUnmappedLocal != 0 && !HasValidArrayShape(mapping->UnmappedBones))
            return Fail("invalid unmapped bone array", out failure);
        view = new(parentsA, parentsB, simple, chains);
        return true;
    }

    private static bool TryValidateBinding(
        hkaAnimationBinding* binding,
        hkaAnimation* animation,
        int sourceBoneCount,
        out ReadOnlySpan<short> transformTracks,
        out int sourceCapacity,
        out SkeletonMappingValidationFailure failure)
    {
        transformTracks = default;
        sourceCapacity = 0;
        failure = default;
        if (!TryGetTransformTracks(binding, animation, out transformTracks, out failure))
            return false;

        if (!SkeletonMappingValidationUtility.TryGetRequiredBoneIndexCapacity(
                transformTracks,
                sourceBoneCount,
                out sourceCapacity,
                out var invalidIndex))
        {
            return Fail(
                "negative transform track bone",
                invalidIndex,
                transformTracks[invalidIndex],
                0,
                out failure);
        }

        return true;
    }

    private static bool TryGetTransformTracks(
        hkaAnimationBinding* binding,
        hkaAnimation* animation,
        out ReadOnlySpan<short> transformTracks,
        out SkeletonMappingValidationFailure failure)
    {
        transformTracks = default;
        failure = default;
        if (!TryGetSpan(binding->TransformTrackToBoneIndices, out transformTracks))
            return Fail("invalid binding array", out failure);

        var trackCount = animation->NumberOfTransformTracks;
        if (trackCount is >= 0 and <= MaxNativeShortCount
         && transformTracks.Length <= trackCount)
        {
            return true;
        }

        return Fail(
            "transform track count",
            -1,
            transformTracks.Length,
            trackCount,
            out failure);
    }

    private static bool TryValidateMappings(
        ReadOnlySpan<NativeSimpleMapping> simpleMappings,
        ReadOnlySpan<NativeChainMapping> chainMappings,
        ReadOnlySpan<short> parentsA,
        ReadOnlySpan<short> parentsB,
        ReadOnlySpan<short> transformTracks,
        out int destinationTrackCount,
        out SkeletonMappingValidationFailure failure)
    {
        if (parentsA.Length <= StackBoneMapLimit)
        {
            Span<byte> mappedSourceBones = stackalloc byte[parentsA.Length];
            return TryValidateMappingsCore(
                simpleMappings,
                chainMappings,
                parentsA,
                parentsB,
                transformTracks,
                mappedSourceBones,
                out destinationTrackCount,
                out failure);
        }

        var rented = ArrayPool<byte>.Shared.Rent(parentsA.Length);
        try
        {
            return TryValidateMappingsCore(
                simpleMappings,
                chainMappings,
                parentsA,
                parentsB,
                transformTracks,
                rented.AsSpan(0, parentsA.Length),
                out destinationTrackCount,
                out failure);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryValidateMappingsCore(
        ReadOnlySpan<NativeSimpleMapping> simpleMappings,
        ReadOnlySpan<NativeChainMapping> chainMappings,
        ReadOnlySpan<short> parentsA,
        ReadOnlySpan<short> parentsB,
        ReadOnlySpan<short> transformTracks,
        Span<byte> mappedSourceBones,
        out int destinationTrackCount,
        out SkeletonMappingValidationFailure failure)
    {
        destinationTrackCount = 0;
        // the game only emits mappings whose full source path has tracks
        mappedSourceBones.Clear();
        foreach (var boneIndex in transformTracks)
        {
            if (SkeletonMappingValidationUtility.IsValidBoneIndex(boneIndex, mappedSourceBones.Length))
                mappedSourceBones[boneIndex] = 1;
        }

        for (var i = 0; i < simpleMappings.Length; i++)
        {
            ref readonly var simple = ref simpleMappings[i];
            if (!SkeletonMappingValidationUtility.IsValidBoneIndex(simple.BoneA, parentsA.Length))
                return Fail("source simple mapping bone", i, simple.BoneA, parentsA.Length, out failure);
            if (!SkeletonMappingValidationUtility.IsValidBoneIndex(simple.BoneB, parentsB.Length))
                return Fail("destination simple mapping bone", i, simple.BoneB, parentsB.Length, out failure);

            if (mappedSourceBones[simple.BoneA] != 0
             && ++destinationTrackCount > MaxNativeShortCount)
            {
                return Fail("mapped track count", i, destinationTrackCount, MaxNativeShortCount, out failure);
            }
        }

        for (var i = 0; i < chainMappings.Length; i++)
        {
            ref readonly var chain = ref chainMappings[i];
            if (!IsValidChain(chain, parentsA.Length, parentsB.Length, i, out failure))
                return false;

            if (!SkeletonMappingValidationUtility.TryGetAncestorPathLength(
                    parentsA,
                    chain.StartBoneA,
                    chain.EndBoneA,
                    out _))
            {
                return Fail("source chain hierarchy", i, chain.StartBoneA, chain.EndBoneA, out failure);
            }

            if (!SkeletonMappingValidationUtility.TryGetAncestorPathLength(
                    parentsB,
                    chain.StartBoneB,
                    chain.EndBoneB,
                    out var destinationPathLength))
            {
                return Fail("destination chain hierarchy", i, chain.StartBoneB, chain.EndBoneB, out failure);
            }

            if (!SkeletonMappingValidationUtility.IsAncestorPathMapped(
                    parentsA,
                    mappedSourceBones,
                    chain.StartBoneA,
                    chain.EndBoneA))
            {
                // missing tracks are valid here, the game skips the whole chain
                continue;
            }

            destinationTrackCount += destinationPathLength;
            if (destinationTrackCount > MaxNativeShortCount)
                return Fail("mapped track count", i, destinationTrackCount, MaxNativeShortCount, out failure);
        }

        failure = default;
        return true;
    }

    private static bool TryValidateSkeleton(
        hkaSkeleton* skeleton,
        string role,
        bool requireReferencePose,
        out ReadOnlySpan<short> parents,
        out SkeletonMappingValidationFailure failure)
    {
        parents = default;
        failure = default;
        if (!TryGetSpan(skeleton->Bones, out var bones)
         || !TryGetSpan(skeleton->ParentIndices, out parents)
         || bones.Length is <= 0 or > MaxNativeShortCount
         || parents.Length < bones.Length)
        {
            return Fail($"invalid {role} skeleton arrays", -1, parents.Length, bones.Length, out failure);
        }

        parents = parents[..bones.Length];
        if (!SkeletonMappingValidationUtility.TryValidateHierarchy(parents, out var invalidIndex, out var invalidValue))
            return Fail($"invalid {role} skeleton hierarchy", invalidIndex, invalidValue, parents.Length, out failure);

        if (requireReferencePose
         && (!TryGetSpan(skeleton->ReferencePose, out var referencePose)
          || referencePose.Length < bones.Length))
        {
            // evaluation uses these bone ids to index ReferencePose
            return Fail($"invalid {role} reference pose", -1, skeleton->ReferencePose.Length, bones.Length, out failure);
        }

        return true;
    }

    private static bool IsValidChain(
        NativeChainMapping chain,
        int sourceBoneCount,
        int destinationBoneCount,
        int index,
        out SkeletonMappingValidationFailure failure)
    {
        if (!SkeletonMappingValidationUtility.IsValidBoneIndex(chain.StartBoneA, sourceBoneCount))
            return Fail("source chain start bone", index, chain.StartBoneA, sourceBoneCount, out failure);
        if (!SkeletonMappingValidationUtility.IsValidBoneIndex(chain.EndBoneA, sourceBoneCount))
            return Fail("source chain end bone", index, chain.EndBoneA, sourceBoneCount, out failure);
        if (!SkeletonMappingValidationUtility.IsValidBoneIndex(chain.StartBoneB, destinationBoneCount))
            return Fail("destination chain start bone", index, chain.StartBoneB, destinationBoneCount, out failure);
        if (!SkeletonMappingValidationUtility.IsValidBoneIndex(chain.EndBoneB, destinationBoneCount))
            return Fail("destination chain end bone", index, chain.EndBoneB, destinationBoneCount, out failure);

        failure = default;
        return true;
    }

    private static bool TryGetPaddedNativeSpan<TSource, TNative>(
        hkArray<TSource> array,
        out ReadOnlySpan<TNative> span)
        where TSource : unmanaged
        where TNative : unmanaged
    {
        span = default;
        if (sizeof(TNative) < sizeof(TSource) || !HasValidArrayShape(array))
            return false;

        // the game spaces these structs 0x40 and 0x70 bytes apart, but actually I guess CS is not using the correct sizes
        span = array.Length == 0 ? [] : new ReadOnlySpan<TNative>(array.Data, array.Length);
        return true;
    }

    private static bool TryGetSpan<T>(hkArray<T> array, out ReadOnlySpan<T> span) where T : unmanaged
    {
        span = default;
        if (!HasValidArrayShape(array))
            return false;

        span = array.Length == 0 ? [] : new ReadOnlySpan<T>(array.Data, array.Length);
        return true;
    }

    internal static bool HasValidArrayShape<T>(hkArray<T> array) where T : unmanaged
        => array.Length >= 0
        && array.Capacity >= array.Length
        && (array.Capacity == 0 || array.Data != null);

    private static bool Fail(string reason, out SkeletonMappingValidationFailure failure)
        => Fail(reason, -1, 0, 0, out failure);

    private static bool Fail(
        string reason,
        int index,
        int value,
        int limit,
        out SkeletonMappingValidationFailure failure)
    {
        failure = new SkeletonMappingValidationFailure(reason, index, value, limit);
        return false;
    }
}
