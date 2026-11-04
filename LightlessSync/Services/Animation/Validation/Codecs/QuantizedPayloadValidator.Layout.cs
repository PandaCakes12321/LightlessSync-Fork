using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal static partial class QuantizedPayloadValidator
{
    internal static bool CanTrimTransformPrefix(ReadOnlySpan<byte> data, int count)
    {
        if (data.Length < QuantizedAnimationHeader.Size)
            return false;
        QuantizedAnimationHeader header = MemoryMarshal.Read<QuantizedAnimationHeader>(data);
        int bones = header.SerializedTransformMaskCount, floats = header.SerializedFloatMaskCount;
        if (count <= 0 || count >= bones
            || !TryValidateLayout(data, bones, floats, out _, out _)
            || !TryValidateLayout(data, count, floats, out _, out _))
            return false;
        foreach (byte mask in data.Slice(QuantizedAnimationHeader.Size, bones))
            if (mask == 0)
                return false;

        int end = QuantizedAnimationHeader.Size + bones + floats;
        if (header.HeaderSize < end
            || header.StaticTransformCount + header.StaticRotationCount + header.StaticFloatCount > 0 && header.StaticIndicesOffset < end
            || header.StaticTransformCount > 0 && header.StaticValuesOffset < end
            || header.StaticRotationCount > 0 && header.StaticRotationValuesOffset < end
            || header.StaticFloatCount > 0 && header.StaticFloatValuesOffset < end
            || header.DynamicTransformCount + header.DynamicRotationCount + header.DynamicFloatCount > 0 && header.DynamicIndicesOffset < end
            || header.DynamicTransformCount > 0 && (header.DynamicOffsetsOffset < end || header.DynamicScalesOffset < end)
            || header.DynamicFloatCount > 0 && (header.DynamicFloatOffsetsOffset < end || header.DynamicFloatScalesOffset < end))
            return false;

        return KeepsTablePrefix(data, header.StaticIndicesOffset, header.StaticTransformCount, bones * 12, count * 12, false)
            && KeepsTablePrefix(data, header.StaticRotationIndicesOffset, header.StaticRotationCount, bones * 3, count * 3, true)
            && KeepsTablePrefix(data, header.DynamicRotationIndicesOffset, header.DynamicRotationCount, bones * 3, count * 3, true);
    }

    private static bool KeepsTablePrefix(ReadOnlySpan<byte> data, int offset, int count, int oldLimit, int limit, bool rotations)
    {
        bool removed = false;
        for (int i = 0; i < count; ++i)
        {
            int index = Word(data, offset + 2 * i);
            if (index >= oldLimit)
                break;
            if (index >= limit)
                removed = true;
            else if (removed)
                return false;

            if (rotations && i % 4 == 0 && i < (count & ~3) - 4
                && index < limit && Word(data, offset + 2 * (i + 3)) >= limit)
                return false;
        }
        return true;
    }

    internal static bool TryValidateLayout(ReadOnlySpan<byte> data, int transforms, int floats,
        out int dynamicRotationBytes, out SkeletonMappingValidationFailure failure)
    {
        dynamicRotationBytes = 0;
        failure = default;
        if (data.Length < QuantizedAnimationHeader.Size)
            return Reject(new("invalid quantized data", -1, data.Length, QuantizedAnimationHeader.Size), out failure);
        if (transforms < 0)
            return Reject(new("invalid quantized transform request", -1, transforms), out failure);
        if (floats < 0)
            return Reject(new("invalid quantized float request", -1, floats), out failure);

        QuantizedAnimationHeader header = MemoryMarshal.Read<QuantizedAnimationHeader>(data);
        if (header.HeaderSize < QuantizedAnimationHeader.Size || header.HeaderSize > data.Length)
            return Reject(new("invalid quantized data range", -1, header.HeaderSize, data.Length), out failure);

        int minimumFrames = header.HasDynamicFrames ? 2 : 1;
        if (header.FrameCount < minimumFrames)
            return Reject(new("invalid quantized frame count", -1, header.FrameCount, minimumFrames), out failure);

        long requiredLength = (long)header.HeaderSize + (long)header.FrameCount * header.FrameSize;
        if (requiredLength > data.Length)
            return Reject(new("invalid quantized data range", -1, (int)Math.Min(requiredLength, int.MaxValue), data.Length), out failure);

        if (!MaskFits(data.Length, QuantizedAnimationHeader.Size, transforms, "transform", out failure)
            || !MaskFits(data.Length, QuantizedAnimationHeader.Size + (long)transforms, floats, "float", out failure)
            || !RotationExtent(data, header.StaticRotationIndicesOffset, header.StaticRotationCount,
                3L * transforms, out int staticRotationBytes, out failure)
            || !RotationExtent(data, header.DynamicRotationIndicesOffset, header.DynamicRotationCount,
                3L * transforms, out dynamicRotationBytes, out failure))
            return false;

        // Table offsets are relative to the byte array, independently of the frame data offset.
        if (!SpanFits(data, header.StaticRotationValuesOffset, staticRotationBytes)
            || !StaticScalarsFit(data, header.StaticIndicesOffset, header.StaticValuesOffset, header.StaticTransformCount, 12L * transforms)
            || !StaticScalarsFit(data, header.StaticFloatIndicesOffset, header.StaticFloatValuesOffset, header.StaticFloatCount, floats))
            return Reject(new("invalid quantized table range"), out failure);

        if (!DynamicScalarsFit(data, header, false, transforms, out failure)
            || !DynamicScalarsFit(data, header, true, floats, out failure))
            return false;

        int lastFrame = header.HeaderSize + (header.FrameCount - 1) * header.FrameSize;
        if (!SpanFits(data, lastFrame, 2L * header.DynamicTransformCount)
            || !SpanFits(data, lastFrame + 2 * header.DynamicTransformCount + 6 * header.DynamicRotationCount, 2L * header.DynamicFloatCount)
            || !SpanFits(data, lastFrame + 2 * header.DynamicTransformCount, dynamicRotationBytes))
            return Reject(new("invalid quantized frame range"), out failure);

        return true;
    }

    private static bool MaskFits(int dataLength, long offset, int count, string kind, out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        long readLength = Math.Max(sizeof(uint), (count + 3L) & ~3L);
        return offset <= dataLength - (long)count
            && offset + readLength <= (long)dataLength + AnimationGuardPolicy.NativeByteArrayReadableTail
            || Reject(new($"invalid quantized {kind} mask range", -1,
                (int)Math.Min(offset + readLength, int.MaxValue), dataLength), out failure);
    }

    private static bool DynamicScalarsFit(ReadOnlySpan<byte> data, QuantizedAnimationHeader header, bool floatTracks,
        int request, out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        int count = floatTracks ? header.DynamicFloatCount : header.DynamicTransformCount;
        int indices = floatTracks ? header.DynamicFloatIndicesOffset : header.DynamicIndicesOffset;
        int scales = floatTracks ? header.DynamicFloatScalesOffset : header.DynamicScalesOffset;
        int offsets = floatTracks ? header.DynamicFloatOffsetsOffset : header.DynamicOffsetsOffset;
        long limit = floatTracks ? request : 12L * request;
        if (!SpanFits(data, indices, 2L * count) || !SpanFits(data, scales, 4L * count) || !SpanFits(data, offsets, 4L * count))
            return Reject(new("invalid quantized table range"), out failure);

        // Native groups of four use aligned SSE memory operands, the scalar tail does not.
        if (count >= 4 && ((scales | offsets) & 15) != 0)
            return Reject(new(floatTracks ? "unaligned quantized float coefficients" : "unaligned quantized transform coefficients",
                -1, (scales & 15) != 0 ? scales : offsets, 16), out failure);

        for (int i = 0; i < count; ++i)
        {
            int value = Word(data, indices + 2 * i);
            if (value >= limit)
                return Reject(new(floatTracks ? "quantized float component" : "quantized transform component",
                    i, value, (int)Math.Min(limit, int.MaxValue)), out failure);
        }

        return true;
    }

    private static bool StaticScalarsFit(ReadOnlySpan<byte> data, int indices, int values, int count, long limit)
    {
        if (SpanFits(data, indices, 2L * count) && SpanFits(data, values, 4L * count)) return true;

        for (int i = 0; i < count; ++i)
        {
            if (!SpanFits(data, indices + 2 * i, 2)) return false;
            if (Word(data, indices + 2 * i) >= limit) return true;
            if (!SpanFits(data, values + 4 * i, 4)) return false;
        }

        return true;
    }

    private static bool SpanFits(ReadOnlySpan<byte> data, int offset, long length)
        => length == 0 || (offset >= 0 && offset <= data.Length && length <= data.Length - offset);

    private static bool RotationExtent(ReadOnlySpan<byte> data, int offset, int count, long limit,
        out int bytes, out SkeletonMappingValidationFailure failure)
    {
        bytes = 0;
        failure = default;
        if (count == 0) return true;
        if (!SpanFits(data, offset, 2L * count))
            return Reject(new("invalid quantized table range"), out failure);

        int i = 0;
        for (; i < (count & ~3) - 4; i += 4)
        {
            if (Word(data, offset + 2 * (i + 3)) >= limit) break;
            for (int lane = 0; lane < 3; ++lane)
            {
                int value = Word(data, offset + 2 * (i + lane));
                if (value >= limit)
                    return Reject(new("quantized rotation destination", i + lane, value,
                        (int)Math.Min(limit, int.MaxValue)), out failure);
            }
            // The final four bytes of the native 28 byte load are discarded.
            bytes = 6 * i + 24;
        }

        for (; i < count; ++i)
        {
            if (Word(data, offset + 2 * i) >= limit) break;
            bytes = Math.Max(bytes, 6 * i + 6);
        }

        return true;
    }

    private static bool Reject(SkeletonMappingValidationFailure rejection, out SkeletonMappingValidationFailure failure)
    {
        failure = rejection;
        return false;
    }
}
