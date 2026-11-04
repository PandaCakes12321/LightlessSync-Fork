using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Playback;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace LightlessSync.Services.Animation;

internal sealed unsafe partial class SkeletonMappingGuardService
{
    internal static string? CapturePredictiveRejection(
        hkaAnimatedSkeleton* owner, hkaAnimationControl* control, hkaSkeletonMapper* mapper)
    {
        var binding = control != null ? control->Binding.ptr : null;
        var animation = binding != null ? binding->Animation.ptr : null;
        if (animation == null || animation->Type != hkaAnimation.AnimationType.PredictiveCompressedAnimation)
            return null;

        var predictive = (PapHavokRuntimeService.HkaPredictiveCompressedAnimation*)animation;
        var data = predictive->IntData;
        var validData = data.Length <= short.MaxValue && SkeletonMappingValidator.HasValidArrayShape(data);
        ReadOnlySpan<ushort> words = validData ? new(data.Data, data.Length) : [];
        var rotationCount = (long)words.Length - predictive->RotationIndicesOffset - 8;
        var rotations = validData && predictive->RotationIndicesOffset >= 0 && rotationCount is >= 0 and <= 1024
            ? words.Slice(predictive->RotationIndicesOffset, (int)rotationCount).ToArray()
            : null;

        return JsonSerializer.Serialize(new
        {
            Owner = (ulong)owner,
            Control = (ulong)control,
            LocalTime = float.IsFinite(control->LocalTime) ? (float?)control->LocalTime : null,
            Binding = (ulong)binding,
            Animation = (ulong)animation,
            NumberOfTransformTracks = animation->NumberOfTransformTracks,
            NumberOfFloatTracks = animation->NumberOfFloatTracks,
            BlendHint = binding->BlendHint.Storage,
            TransformMap = CaptureArray(binding->TransformTrackToBoneIndices),
            FloatMap = CaptureArray(binding->FloatTrackToFloatSlotIndices),
            PartitionIndices = CaptureArray(binding->PartitionIndices),
            TransformWeights = CaptureArray(control->TransformTrackWeights),
            FloatWeights = CaptureArray(control->FloatTrackWeights),
            ActiveSkeleton = CaptureSkeleton(owner != null ? owner->Skeleton : null),
            Mapper = (ulong)mapper,
            SourceSkeleton = CaptureSkeleton(mapper != null ? mapper->Mapping.SkeletonA.ptr : null),
            DestinationSkeleton = CaptureSkeleton(mapper != null ? mapper->Mapping.SkeletonB.ptr : null),
            Predictive = new
            {
                NumBones = predictive->NumBones,
                NumFloatSlots = predictive->NumFloatSlots,
                NumFrames = predictive->NumFrames,
                RotationIndicesOffset = predictive->RotationIndicesOffset,
                IntData = CaptureShape(data),
                IntDataSha256 = validData ? Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(words))) : null,
                RotationIndices = rotations,
            },
        });
    }

    private static object? CaptureSkeleton(hkaSkeleton* skeleton)
    {
        if (skeleton == null)
            return null;

        var partitions = CopyDiagnosticArray(skeleton->Partitions);
        return new
        {
            Address = (ulong)skeleton,
            Bones = CaptureShape(skeleton->Bones),
            ReferencePose = CaptureShape(skeleton->ReferencePose),
            ParentIndices = CaptureArray(skeleton->ParentIndices),
            FloatSlots = CaptureShape(skeleton->FloatSlots),
            ReferenceFloats = CaptureShape(skeleton->ReferenceFloats),
            Partitions = new
            {
                Shape = CaptureShape(skeleton->Partitions),
                Values = partitions?.Select(partition => new { partition.StartBoneIndex, partition.NumBones }).ToArray(),
            },
        };
    }

    private static object CaptureArray<T>(hkArray<T> array) where T : unmanaged
        => new { Shape = CaptureShape(array), Values = CopyDiagnosticArray(array) };

    private static object CaptureShape<T>(hkArray<T> array) where T : unmanaged
        => new { Data = (ulong)array.Data, array.Length, array.Capacity };

    private static T[]? CopyDiagnosticArray<T>(hkArray<T> array) where T : unmanaged
        => array.Length <= 1024 && SkeletonMappingValidator.HasValidArrayShape(array)
            ? new ReadOnlySpan<T>(array.Data, array.Length).ToArray()
            : null;
}
