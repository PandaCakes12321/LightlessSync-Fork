using System.Buffers.Binary;

namespace LightlessSync.Services.Animation;

internal readonly record struct PapFileHeader(int AnimationCount, int HavokOffset, int FooterOffset)
{
    internal uint SkeletonId { get; init; }
    internal const int Size = 26;
    // each entry is 40 bytes: name[32], type[2], binding index[2], face[4]
    internal const int EntrySize = 40;
    internal const int BindingIndexOffset = 34;

    internal static AnimationRejection? Read(ReadOnlySpan<byte> data, long fileLength, out PapFileHeader header)
    {
        header = default;

        if (fileLength < Size || data.Length < Size || !data[..4].SequenceEqual("pap "u8))
            return new(AnimationRejectionKind.Malformed, "Invalid PAP header");

        // serialized PAP version
        if (BinaryPrimitives.ReadInt32LittleEndian(data[4..]) != 0x00020001)
            return new(AnimationRejectionKind.Unsupported, "Unsupported PAP version");

        int count = BinaryPrimitives.ReadInt16LittleEndian(data[8..]);
        // bytes 10..13 contain model id[2], skeleton type[1] and variant[1]
        int info = BinaryPrimitives.ReadInt32LittleEndian(data[14..]);
        int havok = BinaryPrimitives.ReadInt32LittleEndian(data[18..]);
        int footer = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);

        // the native loader reads the entry table directly after the header
        if (info != Size)
            return new(AnimationRejectionKind.Malformed, "PAP animation table offset does not match the native header layout");

        if (count < 0 || havok < Size + (count * EntrySize) || footer <= havok || footer > fileLength)
            return new(AnimationRejectionKind.Malformed, "Invalid PAP animation table or payload boundaries");

        header = new(count, havok, footer) { SkeletonId = BinaryPrimitives.ReadUInt32LittleEndian(data[10..]) };

        return null;
    }
}
