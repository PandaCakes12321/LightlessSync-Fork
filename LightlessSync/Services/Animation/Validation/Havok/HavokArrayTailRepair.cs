namespace LightlessSync.Services.Animation;

internal static class HavokArrayTailRepair
{
    internal readonly record struct Edit(int CountOffset, int CountEndOffset, int DataEndOffset, int Count, int Padding);

    internal static AnimationRejection? Apply(ReadOnlySpan<byte> source, IReadOnlyList<Edit> edits, out byte[]? result)
    {
        result = null;
        int end = 0;
        long length = source.Length;
        Span<byte> encoded = stackalloc byte[5];
        foreach (Edit edit in edits)
        {
            if (edit.CountOffset < end || edit.CountEndOffset <= edit.CountOffset || edit.DataEndOffset > source.Length
                || edit.CountEndOffset - edit.CountOffset > 5 || edit.DataEndOffset < edit.CountEndOffset
                || edit.Count < 0 || edit.Count > edit.DataEndOffset - edit.CountEndOffset || edit.Padding < 1)
                throw new InvalidDataException("Invalid serialized array repair span");
            int width = EncodeCount(checked(edit.Count + edit.Padding), encoded);
            length += width - (edit.CountEndOffset - edit.CountOffset) + edit.Padding;
            end = edit.DataEndOffset;
        }
        if (length is < 0 or > AnimationGuardPolicy.MaximumPapBytes)
            return new(AnimationRejectionKind.LimitExceeded, "Repaired tagfile exceeds the byte budget");

        result = new byte[(int)length];
        int read = 0, write = 0;
        foreach (Edit edit in edits)
        {
            int prefix = edit.CountOffset - read;
            source.Slice(read, prefix).CopyTo(result.AsSpan(write));
            write += prefix;
            int width = EncodeCount(edit.Count + edit.Padding, encoded);
            encoded[..width].CopyTo(result.AsSpan(write));
            write += width;
            int body = edit.DataEndOffset - edit.CountEndOffset;
            source.Slice(edit.CountEndOffset, body).CopyTo(result.AsSpan(write));
            write += body + edit.Padding;
            read = edit.DataEndOffset;
        }
        source[read..].CopyTo(result.AsSpan(write));
        return null;
    }

    private static int EncodeCount(int count, Span<byte> output)
    {
        uint remaining = (uint)count;
        output[0] = (byte)((remaining & 63) << 1);
        remaining >>= 6;
        int at = 1;
        while (remaining != 0)
        {
            output[at - 1] |= 128;
            output[at++] = (byte)(remaining & 127);
            remaining >>= 7;
        }
        return at;
    }

}

