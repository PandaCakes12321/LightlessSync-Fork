using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;

namespace LightlessSync.Services.Animation;

internal static unsafe partial class SkeletonMappingValidator
{
    private enum TrackKind { Transform, Float }

    // Uncorrected control getters scan raw maps using the animation's declared counts.
    private static bool TryValidateUncorrectedTrackMaps(hkaAnimationBinding* binding, bool mapped,
        out SkeletonMappingValidationFailure failure)
    {
        hkaAnimation* animation = binding->Animation.ptr;
        if (!mapped && binding->TransformTrackToBoneIndices.Data != null
            && binding->TransformTrackToBoneIndices.Length < animation->NumberOfTransformTracks)
            return Fail("transform track map count", -1, binding->TransformTrackToBoneIndices.Length,
                animation->NumberOfTransformTracks, out failure);
        if (binding->FloatTrackToFloatSlotIndices.Data != null
            && binding->FloatTrackToFloatSlotIndices.Length < animation->NumberOfFloatTracks)
            return Fail("float track map count", -1, binding->FloatTrackToFloatSlotIndices.Length,
                animation->NumberOfFloatTracks, out failure);
        failure = default;
        return true;
    }

    private readonly record struct PartitionSampling(bool IsPresent, int TrackCount);

    private static bool TryValidateTransformSkeleton(
        hkaSkeleton* skeleton,
        out int boneCount,
        out SkeletonMappingValidationFailure failure)
    {
        boneCount = skeleton->Bones.Length;
        failure = default;
        if (!HasValidArrayShape(skeleton->Bones)
         || boneCount is <= 0 or > MaxNativeShortCount)
        {
            return Fail("invalid animation skeleton bones", -1, boneCount, MaxNativeShortCount, out failure);
        }

        if (!HasValidArrayShape(skeleton->ReferencePose)
         || skeleton->ReferencePose.Length < boneCount)
        {
            return Fail("invalid animation reference pose", -1, skeleton->ReferencePose.Length, boneCount, out failure);
        }

        return true;
    }

    private static bool TryValidateFloatSkeleton(
        hkaSkeleton* skeleton,
        out int floatSlotCount,
        out SkeletonMappingValidationFailure failure)
    {
        floatSlotCount = skeleton->FloatSlots.Length;
        failure = default;
        if (!HasValidArrayShape(skeleton->FloatSlots)
         || floatSlotCount > 0
         && (!HasValidArrayShape(skeleton->ReferenceFloats)
          || skeleton->ReferenceFloats.Length < floatSlotCount))
        {
            return Fail("invalid animation reference floats", -1, skeleton->ReferenceFloats.Length, floatSlotCount, out failure);
        }

        if (floatSlotCount > 0 && SkeletonMappingValidationUtility.GetFloatScratchWriteCapacity(floatSlotCount) == 0)
            return Fail("animation float scratch allocation overflow", -1, floatSlotCount, 0, out failure);

        return true;
    }

    private static bool TryValidateTrackSampling(
        hkaAnimationControl* control,
        SamplingContract sampling,
        TrackKind track,
        int outputCapacity,
        int referenceCount,
        bool mapped,
        PartitionSampling partitions,
        out int requestedSampleCount,
        out SkeletonMappingValidationFailure failure)
    {
        requestedSampleCount = 0;
        failure = default;
        bool transforms = track == TrackKind.Transform;
        string trackKind = transforms ? "transform" : "float";
        hkaAnimationBinding* binding = control->Binding.ptr;
        hkaAnimation* animation = binding->Animation.ptr;
        int bindingTrackCount = transforms ? animation->NumberOfTransformTracks : animation->NumberOfFloatTracks;
        hkArray<short> trackMap = transforms ? binding->TransformTrackToBoneIndices : binding->FloatTrackToFloatSlotIndices;
        hkArray<byte> trackWeights = transforms ? control->TransformTrackWeights : control->FloatTrackWeights;
        if (bindingTrackCount is < 0 or > MaxNativeShortCount)
            return Fail($"{trackKind} track count", -1, bindingTrackCount, MaxNativeShortCount, out failure);
        if (!TryGetSpan(trackMap, out var mappedDestinations))
            return Fail($"invalid {trackKind} track map", -1, trackMap.Length, trackMap.Capacity, out failure);
        if (!TryGetSpan(trackWeights, out var weights))
            return Fail($"invalid {trackKind} track weights", -1, trackWeights.Length, trackWeights.Capacity, out failure);

        bool hasMap = (!transforms || !partitions.IsPresent) && !mappedDestinations.IsEmpty;
        if (hasMap && mappedDestinations.Length > bindingTrackCount)
        {
            return Fail(
                $"{trackKind} track map count",
                -1,
                mappedDestinations.Length,
                bindingTrackCount,
                out failure);
        }

        if (!sampling.IsMirrored
         && sampling.Path is AnimationSamplingPath.QuantizedPacked or AnimationSamplingPath.PredictiveReferencePose)
        {
            requestedSampleCount = outputCapacity;
            if (weights.IsEmpty)
                return true;
            if (partitions.IsPresent)
                return TryValidateMinimumWeightCount(weights, partitions.TrackCount, trackKind, out failure);
            if (!hasMap)
                return TryValidateMinimumWeightCount(weights, outputCapacity, trackKind, out failure);

            if (weights.Length > mappedDestinations.Length)
                return Fail($"{trackKind} track weight count", -1, weights.Length, mappedDestinations.Length, out failure);

            for (int i = 0; i < weights.Length; i++)
            {
                if (mappedDestinations[i] < 0)
                    return Fail($"{trackKind} weighted destination", i, mappedDestinations[i], outputCapacity, out failure);
            }
            return true;
        }

        requestedSampleCount = transforms && !mapped && partitions.IsPresent ? partitions.TrackCount : outputCapacity;
        if (hasMap)
        {
            int mappedWriteCapacity = transforms
                ? SkeletonMappingValidationUtility.GetTransformScratchWriteCapacity(outputCapacity)
                : SkeletonMappingValidationUtility.GetFloatScratchWriteCapacity(outputCapacity);
            if (!SkeletonMappingValidationUtility.TryGetMappedSourceSampleCount(
                    mappedDestinations,
                    weights,
                    outputCapacity,
                    mappedWriteCapacity,
                    out requestedSampleCount,
                    out var invalidIndex))
            {
                if (!weights.IsEmpty && invalidIndex >= weights.Length)
                    return Fail($"{trackKind} track weight count", -1, weights.Length, invalidIndex + 1, out failure);

                return Fail(
                    $"{trackKind} mapped destination",
                    invalidIndex,
                    mappedDestinations[invalidIndex],
                    mappedWriteCapacity,
                    out failure);
            }
        }

        int encodedTrackCount = transforms ? sampling.TransformCapacity : sampling.FloatCapacity;
        var availableSourceCount = sampling.Path is AnimationSamplingPath.ReferencePose
            or AnimationSamplingPath.PredictiveReferencePose
                ? referenceCount
                : encodedTrackCount;
        if (sampling.Path != AnimationSamplingPath.QuantizedPacked
         && !SkeletonMappingValidationUtility.IsSourceSampleCountSafe(
                requestedSampleCount,
                availableSourceCount))
        {
            return Fail(
                $"{trackKind} source sample count",
                -1,
                requestedSampleCount,
                availableSourceCount,
                out failure);
        }

        var requiredWeightCount = partitions.IsPresent
            ? partitions.TrackCount
            : requestedSampleCount;
        return TryValidateMinimumWeightCount(weights, requiredWeightCount, trackKind, out failure);
    }

    private static bool TryValidateMinimumWeightCount(
        ReadOnlySpan<byte> weights,
        int requiredCount,
        string trackKind,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        return weights.IsEmpty || weights.Length >= requiredCount
            || Fail($"{trackKind} track weight count", -1, weights.Length, requiredCount, out failure);
    }

    private static bool TryValidatePartitions(
        hkaAnimationControl* control,
        hkaSkeleton* skeleton,
        int boneCount,
        int sampleCapacity,
        out PartitionSampling sampling,
        out SkeletonMappingValidationFailure failure)
    {
        sampling = default;
        failure = default;
        var binding = control->Binding.ptr;
        if (!TryGetSpan(binding->PartitionIndices, out var partitionIndices))
            return Fail("invalid binding partition array", out failure);
        if (partitionIndices.IsEmpty)
            return true;
        if (!TryGetSpan(skeleton->Partitions, out var partitions))
            return Fail("invalid skeleton partition array", out failure);

        bool packedWeights = control->TransformTrackWeights.Length > 0
            && binding->Animation.ptr->Type is hkaAnimation.AnimationType.QuantizedCompressedAnimation
                or hkaAnimation.AnimationType.PredictiveCompressedAnimation;
        if (!TryValidatePartitionRanges(partitionIndices, partitions, boneCount, sampleCapacity, packedWeights,
                out int sampledTrackCount, out failure))
            return false;
        sampling = new PartitionSampling(true, sampledTrackCount);
        return true;
    }

    internal static bool TryValidatePartitionRanges(ReadOnlySpan<short> partitionIndices,
        ReadOnlySpan<hkaSkeleton.Partition> partitions, int boneCount, int sampleCapacity, bool packedWeights,
        out int sampledTrackCount, out SkeletonMappingValidationFailure failure)
    {
        sampledTrackCount = 0;
        failure = default;
        if (sampleCapacity is < 0 or > MaxNativeShortCount)
            return Fail("transform track count", -1, sampleCapacity, MaxNativeShortCount, out failure);
        if (partitionIndices.Length > MaxNativeShortCount)
            return Fail("binding partition count", -1, partitionIndices.Length, MaxNativeShortCount, out failure);
        for (var i = 0; i < partitionIndices.Length; i++)
        {
            var partitionIndex = partitionIndices[i];
            if (!SkeletonMappingValidationUtility.IsValidBoneIndex(partitionIndex, partitions.Length))
                return Fail("binding partition", i, partitionIndex, partitions.Length, out failure);

            ref readonly var partition = ref partitions[partitionIndex];
            var startBone = partition.StartBoneIndex;
            var partitionBoneCount = partition.NumBones;
            if (partitionBoneCount < 0)
                return Fail("negative skeleton partition bone count", partitionIndex, partitionBoneCount, 0, out failure);

            // Packed weight scatter narrows start + count - 1 to a signed short.
            if (packedWeights && partitionBoneCount == 0 && startBone == short.MinValue)
                return Fail("empty partition weight range", partitionIndex, startBone, 0, out failure);

            if (partitionBoneCount > 0
             && (startBone < 0
              || startBone > boneCount - partitionBoneCount
              || startBone > sampleCapacity - partitionBoneCount))
            {
                return Fail("skeleton partition range", partitionIndex, startBone, sampleCapacity, out failure);
            }

            if (partitionBoneCount > sampleCapacity - sampledTrackCount)
            {
                return Fail(
                    "partition sample count",
                    i,
                    sampledTrackCount + partitionBoneCount,
                    sampleCapacity,
                    out failure);
            }

            if (partitionBoneCount > 0)
                sampledTrackCount += partitionBoneCount;
        }

        return true;
    }
}
