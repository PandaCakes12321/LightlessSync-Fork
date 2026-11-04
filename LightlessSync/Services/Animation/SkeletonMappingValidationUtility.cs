using FFXIVClientStructs.Havok.Animation.Animation;
using System.Buffers;

namespace LightlessSync.Services.Animation;

internal enum AnimationSamplingPath
{
    Unsupported,
    SourceTracks,
    Mirrored,
    QuantizedPacked,
    PredictiveReferencePose,
    ReferencePose,
}

internal static class SkeletonMappingValidationUtility
{
    private const int NativeScratchAlignment = 128;
    private const int TransformSize = 48;
    private const int FloatSize = sizeof(float);
    private const int StackStateLimit = 512;

    public static bool TryGetRequiredBoneIndexCapacity(
        ReadOnlySpan<short> boneIndices,
        int minimumCapacity,
        out int requiredCapacity,
        out int invalidIndex)
    {
        requiredCapacity = minimumCapacity;
        invalidIndex = -1;

        for (var i = 0; i < boneIndices.Length; i++)
        {
            var boneIndex = boneIndices[i];
            if (boneIndex < 0)
            {
                invalidIndex = i;
                return false;
            }

            requiredCapacity = Math.Max(requiredCapacity, boneIndex + 1);
        }

        return true;
    }

    public static bool TryGetSamplingPath(
        hkaAnimation.AnimationType animationType,
        out AnimationSamplingPath samplingPath)
    {
        samplingPath = animationType switch
        {
            hkaAnimation.AnimationType.InterleavedAnimation or
            hkaAnimation.AnimationType.SplineCompressedAnimation => AnimationSamplingPath.SourceTracks,
            hkaAnimation.AnimationType.MirroredAnimation => AnimationSamplingPath.Mirrored,
            hkaAnimation.AnimationType.QuantizedCompressedAnimation => AnimationSamplingPath.QuantizedPacked,
            hkaAnimation.AnimationType.PredictiveCompressedAnimation => AnimationSamplingPath.PredictiveReferencePose,
            hkaAnimation.AnimationType.ReferencePoseAnimation => AnimationSamplingPath.ReferencePose,
            _ => AnimationSamplingPath.Unsupported,
        };
        return samplingPath != AnimationSamplingPath.Unsupported;
    }

    public static bool IsSourceSampleCountSafe(int requestedSampleCount, int availableSourceCount)
        => requestedSampleCount >= 0 && requestedSampleCount <= availableSourceCount;

    public static int GetTransformScratchWriteCapacity(int logicalCount)
        => GetScratchWriteCapacity(logicalCount, TransformSize);

    public static int GetFloatScratchWriteCapacity(int logicalCount)
        => GetScratchWriteCapacity(logicalCount, FloatSize);

    public static bool TryGetMappedSourceSampleCount(
        ReadOnlySpan<short> trackMap,
        ReadOnlySpan<byte> trackWeights,
        int destinationCount,
        int writableDestinationCount,
        out int requestedSampleCount,
        out int invalidIndex)
    {
        requestedSampleCount = 0;
        invalidIndex = -1;
        for (var i = trackMap.Length - 1; i >= 0; i--)
        {
            if (!IsValidBoneIndex(trackMap[i], destinationCount))
                continue;
            if (!trackWeights.IsEmpty && i >= trackWeights.Length)
            {
                invalidIndex = i;
                return false;
            }
            if (trackWeights.IsEmpty || trackWeights[i] != 0)
            {
                requestedSampleCount = i + 1;
                break;
            }
        }

        for (var i = 0; i < requestedSampleCount; i++)
        {
            if (IsValidBoneIndex(trackMap[i], writableDestinationCount))
                continue;

            invalidIndex = i;
            return false;
        }

        return true;
    }

    private static int GetScratchWriteCapacity(int logicalCount, int elementSize)
    {
        if (logicalCount <= 0)
            return 0;

        long byteCount = ((long)logicalCount * elementSize + NativeScratchAlignment - 1) & -NativeScratchAlignment;
        return byteCount <= int.MaxValue ? (int)(byteCount / elementSize) : 0;
    }

    public static bool IsValidBoneIndex(int boneIndex, int boneCount)
        => (uint)boneIndex < (uint)boneCount;

    public static bool TryValidateHierarchy(ReadOnlySpan<short> parents, out int invalidIndex, out int invalidValue)
    {
        invalidIndex = -1;
        invalidValue = 0;

        for (var i = 0; i < parents.Length; i++)
        {
            var parent = parents[i];
            if (parent < -1 || parent >= parents.Length)
            {
                invalidIndex = i;
                invalidValue = parent;
                return false;
            }
        }

        if (parents.Length <= StackStateLimit)
        {
            Span<byte> states = stackalloc byte[parents.Length];
            return TryFindCycle(parents, states, out invalidIndex, out invalidValue);
        }

        var rented = ArrayPool<byte>.Shared.Rent(parents.Length);
        try
        {
            return TryFindCycle(parents, rented.AsSpan(0, parents.Length), out invalidIndex, out invalidValue);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryFindCycle(
        ReadOnlySpan<short> parents,
        Span<byte> states,
        out int invalidIndex,
        out int invalidValue)
    {
        invalidIndex = -1;
        invalidValue = 0;
        // 0 = unseen, 1 = visiting, 2 = done
        states.Clear();

        for (var start = 0; start < parents.Length; start++)
        {
            if (states[start] != 0)
                continue;

            var current = start;
            while (current >= 0 && states[current] == 0)
            {
                states[current] = 1;
                current = parents[current];
            }

            if (current >= 0 && states[current] == 1)
            {
                invalidIndex = current;
                invalidValue = parents[current];
                return false;
            }

            current = start;
            while (current >= 0 && states[current] == 1)
            {
                states[current] = 2;
                current = parents[current];
            }
        }

        return true;
    }

    public static bool TryGetAncestorPathLength(ReadOnlySpan<short> parents, short start, short end, out int length)
    {
        length = 0;
        if (start > end || !IsValidBoneIndex(start, parents.Length) || !IsValidBoneIndex(end, parents.Length))
            return false;

        var current = (int)end;
        while (current >= 0)
        {
            length++;
            if (current == start)
                return true;

            current = parents[current];
        }

        length = 0;
        return false;
    }

    public static bool IsAncestorPathMapped(
        ReadOnlySpan<short> parents,
        ReadOnlySpan<byte> mappedBones,
        short start,
        short end)
    {
        if (parents.Length != mappedBones.Length
         || start > end
         || !IsValidBoneIndex(start, parents.Length)
         || !IsValidBoneIndex(end, parents.Length))
        {
            return false;
        }

        var current = (int)end;
        while (current >= 0)
        {
            if (mappedBones[current] == 0)
                return false;
            if (current == start)
                return true;

            current = parents[current];
        }

        return false;
    }
}
