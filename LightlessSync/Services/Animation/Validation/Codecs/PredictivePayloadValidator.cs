using System.Buffers.Binary;

namespace LightlessSync.Services.Animation;

internal static class PredictivePayloadValidator
{
    internal readonly record struct Result(AnimationRejection? Rejection, int RequiredIntegerPadding = 0);

    internal static Result Inspect(int frames, ReadOnlySpan<byte> data, ReadOnlySpan<long> integers,
        ReadOnlySpan<long> offsets, int bones, ReadOnlySpan<byte> floats, ReadOnlySpan<long> floatOffsets,
        int floatSlots, int firstFloatQuantization, ref long remainingValues)
    {
        if (floats.Length % 4 != 0) return new(Bad("Predictive float element is truncated"));

        int floatCount = floats.Length / 4;

        if (bones < 0 || floatSlots < 0
            || ((48L * ((bones + 3L) & ~3L) + 127) & ~127L) > int.MaxValue
            || ((4L * ((floatSlots + 3L) & ~3L) + 127) & ~127L) > int.MaxValue)
            return new(Bad("Predictive scratch allocation size overflows native arithmetic"));

        AnimationRejection? rejection = CheckEnvelope(frames, data.Length, integers, offsets, floatCount, floatOffsets,
            ref remainingValues, out int padding);
        rejection ??= CheckStatic(integers, offsets, bones, floats, floatOffsets, floatSlots, ref remainingValues);
        rejection ??= CheckReads(frames, data, integers, offsets, bones, floats, floatOffsets,
            floatSlots, firstFloatQuantization, ref remainingValues);

        if (rejection != null) return new(rejection);
        if (padding == 0) return new(null);
        return new(Bad("Predictive float block offset table is truncated"),
            CanExtendRotationTail(integers, offsets[8], bones) ? padding : 0);
    }

    private static bool CanExtendRotationTail(ReadOnlySpan<long> integers, long offset, int bones)
    {
        if (bones == 0) return true;
        if (12L * bones > ushort.MaxValue || integers.Length - offset < 8) return false;

        foreach (long value in integers[^8..])
            if (unchecked((ushort)value) != ushort.MaxValue) return false;
        return true;
    }

    private static AnimationRejection? CheckStatic(ReadOnlySpan<long> integers, ReadOnlySpan<long> offsets, int bones,
        ReadOnlySpan<byte> floats, ReadOnlySpan<long> floatOffsets, int floatSlots, ref long remainingValues)
    {
        long masks = (bones + 15L) / 16 + (floatSlots + 15L) / 16;

        if (offsets[2] + masks > integers.Length)
            return Bad("Predictive presence masks leave the integer array");

        long value = floatOffsets[0];

        if (bones > 0)
        {
            AnimationRejection? rejection = StaticValues(integers, (int)offsets[6], (int)offsets[7], 12L * bones,
                floats, value, ref remainingValues);

            if (rejection != null) return rejection;

            value += Math.Max(0, offsets[7] - offsets[6]);
        }

        return StaticValues(integers, (int)offsets[7], (int)offsets[8], floatSlots, floats, value, ref remainingValues);
    }

    private static AnimationRejection? StaticValues(ReadOnlySpan<long> integers, int start, int end, long limit,
        ReadOnlySpan<byte> floats, long value, ref long remainingValues)
    {
        for (int i = start; i < end; ++i, ++value)
        {
            if (unchecked((ushort)integers[i]) >= limit) break;

            if (!Charge(ref remainingValues, 1)) return Limit();

            if (value < 0 || value >= floats.Length / 4)
                return Bad("Predictive static values leave the float array");

            if (!float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(floats[((int)value * 4)..])))
                return Bad("Predictive static track copies a nonfinite value");
        }

        return null;
    }

    private static AnimationRejection? CheckReads(long frames, ReadOnlySpan<byte> data, ReadOnlySpan<long> integers, ReadOnlySpan<long> offsets,
        long bones, ReadOnlySpan<byte> floats, ReadOnlySpan<long> floatOffsets, long floatSlots, long firstFloatQuantization, ref long remainingValues)
    {
        if (bones is < 0 or > int.MaxValue / 12 || offsets[5] < offsets[4])
            return Bad("Predictive transform channel count is invalid");

        AnimationRejection? rotations = PredictiveRotations(integers, offsets[8], bones);

        if (rotations != null) return rotations;

        int active = 0;

        for (int i = (int)offsets[4]; i < offsets[5]; ++i)
        {
            if (unchecked((ushort)integers[i]) >= bones * 12) break;

            ++active;
        }

        int groups = (active + 15) / 16;

        if (offsets[6] < offsets[5] || floatSlots < 0)
            return Bad("Predictive float channel count is invalid");

        int totalTransformChannels = (int)(offsets[5] - offsets[4]);
        int totalFloatChannels = (int)(offsets[6] - offsets[5]);
        int start = 0;
        int floatCount = floats.Length / 4;
        long blocks = (frames - 2) / 15 + 1;

        for (int block = 0; block < blocks; ++block)
        {
            if (!Charge(ref remainingValues, 1)) return Limit();

            int end = (int)Pair(integers, (int)offsets[0] + 2 * block);
            int cursor = start;
            int lastGroupStart = start;
            int flags = (int)offsets[3];
            long scales = floatOffsets[1], values = floatOffsets[2];
            int groupFlags = flags;
            long groupScales = scales, groupValues = values;
            int samples = (int)Math.Min(16, frames - 15 * block);

            for (int group = 0; group < groups; ++group)
            {
                if (!Charge(ref remainingValues, 16)) return Limit();

                lastGroupStart = cursor;
                groupFlags = flags;
                groupScales = scales;
                groupValues = values;

                if (!PredictiveGroupFits(data[..end], ref cursor))
                    return Bad($"Predictive transform block {block}, group {group} has truncated compressed reads");

                if (!PredictiveQuantizationFits(integers, ref flags, ref scales, ref values, floatCount))
                    return Bad("Predictive transform quantization reads leave their arrays");

                uint used = (1u << Math.Min(16, active - 16 * group)) - 1;
                AnimationRejection? rejection = CheckValues(data, lastGroupStart, integers[groupFlags], floats,
                    groupScales, groupValues, used, samples, ref remainingValues);

                if (rejection != null) return rejection;
            }

            if (totalFloatChannels > 0)
            {
                int floatStart = checked(start + (int)Pair(integers, (int)offsets[1] + 2 * block));
                bool shared = floatStart == lastGroupStart;

                if (shared && groups == 0)
                    return Bad("Predictive float channels reuse a group that was not decoded");

                if (!shared)
                {
                    cursor = floatStart;
                    flags = (int)offsets[3] + totalTransformChannels / 16;
                    scales = floatOffsets[1] + firstFloatQuantization;
                    values = floatOffsets[2] + firstFloatQuantization;
                    groupFlags = flags;
                    groupScales = scales;
                    groupValues = values;
                    if (!Charge(ref remainingValues, 16)) return Limit();

                    if (!PredictiveGroupFits(data[..end], ref cursor)
                        || !PredictiveQuantizationFits(integers, ref flags, ref scales, ref values, floatCount))
                        return Bad("Predictive first float group reads leave their arrays");

                }

                int consumed = Math.Min(16 - totalTransformChannels % 16, totalFloatChannels);
                uint used = CopiedMask(integers, (int)offsets[5], consumed, floatSlots, totalTransformChannels % 16);
                AnimationRejection? rejection = CheckValues(data, floatStart, integers[groupFlags], floats,
                    groupScales, groupValues, used, samples, ref remainingValues);

                if (rejection != null) return rejection;

                while (consumed < totalFloatChannels)
                {
                    if (unchecked((ushort)integers[(int)offsets[5] + consumed]) >= floatSlots) break;

                    if (!Charge(ref remainingValues, 16)) return Limit();

                    int groupStart = cursor;
                    groupFlags = flags;
                    groupScales = scales;
                    groupValues = values;

                    if (!PredictiveGroupFits(data[..end], ref cursor)
                        || !PredictiveQuantizationFits(integers, ref flags, ref scales, ref values, floatCount))
                        return Bad("Predictive subsequent float group reads leave their arrays");

                    int stop = Math.Min(consumed + 16, totalFloatChannels);
                    used = CopiedMask(integers, (int)offsets[5] + consumed, stop - consumed, floatSlots, 0);
                    rejection = CheckValues(data, groupStart, integers[groupFlags], floats,
                        groupScales, groupValues, used, samples, ref remainingValues);

                    if (rejection != null) return rejection;

                    while (consumed < stop && unchecked((ushort)integers[(int)offsets[5] + consumed]) < floatSlots)
                        ++consumed;

                    if (consumed < stop) break;
                }
            }

            start = end;
        }

        return null;
    }

    private static uint CopiedMask(ReadOnlySpan<long> integers, int start, int count, long limit, int lane)
    {
        uint mask = 0;

        for (int i = 0; i < count && unchecked((ushort)integers[start + i]) < limit; ++i)
            mask |= 1u << (lane + i);

        return mask;
    }

    private static AnimationRejection? CheckValues(ReadOnlySpan<byte> data, int group, long flags, ReadOnlySpan<byte> floats,
        long scales, long offsets, uint used, int samples, ref long remainingValues)
    {
        if ((used & ~(uint)unchecked((ushort)flags)) == 0) return null;

        int cursor = group + 16;

        for (int lane = 0; lane < 16; ++lane)
        {
            int control = data[group + lane];
            int firstEnd = cursor + (control >> 4) + 1;
            cursor = firstEnd + (control & 15) + 1;

            if ((unchecked((ushort)flags) & (1 << lane)) != 0) continue;

            float scale = BinaryPrimitives.ReadSingleLittleEndian(floats[((int)scales++ * 4)..]);
            float offset = BinaryPrimitives.ReadSingleLittleEndian(floats[((int)offsets++ * 4)..]);

            if ((used & (1u << lane)) == 0 || PredictiveChannelValues.RangeIsFinite(scale, offset)) continue;

            if (!Charge(ref remainingValues, 16)) return Limit();

            if (!PredictiveChannelValues.IsFinite(data, firstEnd, cursor, samples, scale, offset))
                return Bad("Predictive dynamic track decodes to a nonfinite value");
        }

        return null;
    }

    private static bool PredictiveQuantizationFits(ReadOnlySpan<long> integers, ref int flags, ref long scales, ref long values, int floatCount)
    {
        if ((uint)flags >= integers.Length) return false;

        ushort mask = unchecked((ushort)integers[flags++]);
        int count = 16 - System.Numerics.BitOperations.PopCount((uint)mask);

        if (count == 0) return true;

        if (scales < 0 || values < 0 || scales + count > floatCount || values + count > floatCount) return false;

        scales += count;
        values += count;

        return true;
    }

    private static AnimationRejection? PredictiveRotations(ReadOnlySpan<long> integers, long offset, long bones)
    {
        if (bones == 0) return null;

        if (bones < 0 || bones > int.MaxValue / 48 || offset < 0 || offset > integers.Length)
            return Bad("Predictive rotation table shape is invalid");

        int count = integers.Length - (int)offset - 8;

        if (count <= 0) return null;

        long bytes = (48 * ((bones + 3) & ~3L) + 127) & ~127L;
        long capacity = (bytes + 16) / 48;
        long nativeLimit = 12 * bones;
        int i = 0;

        for (; i < (count & ~3) - 4; i += 4)
        {
            if (unchecked((ushort)integers[(int)offset + i + 3]) >= nativeLimit) break;

            for (int lane = 0; lane < 4; ++lane)
                if (unchecked((ushort)integers[(int)offset + i + lane]) >= capacity)
                    return Bad("Predictive quaternion batch leaves its internal scratch allocation");
        }

        for (; i < count; ++i)
        {
            ushort index = unchecked((ushort)integers[(int)offset + i]);

            if (index >= nativeLimit) break;

            if (index >= capacity)
                return Bad("Predictive quaternion scalar leaves its internal scratch allocation");
        }

        return null;
    }

    private static bool PredictiveGroupFits(ReadOnlySpan<byte> data, ref int cursor)
    {
        if (!SpanFits(data, cursor, 16)) return false;

        int header = cursor;
        cursor += 16;

        for (int channel = 0; channel < 16; ++channel)
        {
            int control = data[header + channel];
            int bytes = (control >> 4) + (control & 15) + 2;

            if (!SpanFits(data, cursor, bytes)) return false;

            cursor += bytes;
        }

        return true;
    }

    private static AnimationRejection? CheckEnvelope(long frames, int compressedBytes, ReadOnlySpan<long> integers, ReadOnlySpan<long> integerOffsets,
        int floatCount, ReadOnlySpan<long> floatOffsets, ref long remainingValues, out int padding)
    {
        padding = 0;
        if (frames is < 2 or > int.MaxValue) return Bad("Predictive adjacent-frame count is invalid");

        if (integerOffsets.Length != 9 || floatOffsets.Length != 3)
            return Bad("Predictive offset tuple has an unexpected size");

        foreach (long offset in integerOffsets)
            if (offset < 0 || offset > integers.Length) return Bad("Predictive integer offset leaves its array");

        foreach (long offset in floatOffsets)
            if (offset < 0 || offset > floatCount) return Bad("Predictive float offset leaves its array");

        long blocks = (frames - 2) / 15 + 1;

        if (integerOffsets[0] + 2 * blocks > integers.Length)
            return Bad("Predictive block end table is truncated");

        long start = 0;
        bool hasDynamicFloats = integerOffsets[6] != integerOffsets[5];
        long missing = integerOffsets[1] + 2 * blocks - integers.Length;
        if (missing > 0)
        {
            if (hasDynamicFloats)
                return Bad("Predictive float block offset table is truncated");
            padding = checked((int)missing);
        }

        for (int block = 0; block < blocks; ++block)
        {
            if (!Charge(ref remainingValues, 1)) return Limit();

            uint end = Pair(integers, (int)integerOffsets[0] + 2 * block);
            uint floatStart = hasDynamicFloats ? Pair(integers, (int)integerOffsets[1] + 2 * block) : 0;

            if (end < start || end > compressedBytes || (hasDynamicFloats && floatStart > end - start))
                return Bad($"Predictive block {block}: start={start}, end={end}, floatOffset={floatStart}, dataLength={compressedBytes}");

            start = end;
        }

        return null;
    }

    private static uint Pair(ReadOnlySpan<long> integers, int at)
        => unchecked((ushort)integers[at] | ((uint)(ushort)integers[at + 1] << 16));

    private static bool SpanFits(ReadOnlySpan<byte> data, int offset, long length)
        => length == 0 || (offset >= 0 && offset <= data.Length && length <= data.Length - offset);

    private static bool Charge(ref long remaining, int count)
    {
        if (count > remaining) return false;

        remaining -= count;

        return true;
    }

    private static AnimationRejection Limit()
        => new(AnimationRejectionKind.LimitExceeded, "Predictive decoding exceeds the validation work budget");

    private static AnimationRejection Bad(string reason) => new(AnimationRejectionKind.Malformed, reason);
}
