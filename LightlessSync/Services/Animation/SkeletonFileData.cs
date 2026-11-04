using System.Buffers.Binary;

namespace LightlessSync.Services.Animation;

internal sealed record SkeletonFileData(byte[] HavokBytes, uint? SkeletonId, uint[] MapperSkeletonIds)
{
    internal int MappersPerSource { get; init; } = 2;

    internal static bool TryRead(string path, out SkeletonFileData? file, out string reason)
    {
        file = null;
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            reason = "SKLB file missing on disk";
            return false;
        }
        try
        {
            using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > AnimationGuardPolicy.MaximumPapBytes)
            {
                reason = "SKLB exceeds the validation byte budget";
                return false;
            }
            byte[] bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return TryParse(bytes, out file, out reason);
        }
        catch (Exception ex)
        {
            reason = $"Could not read SKLB file: {ex.GetType().Name}";
            return false;
        }
    }

    internal static bool TryParse(byte[] bytes, out SkeletonFileData? file, out string reason)
    {
        file = null;
        reason = string.Empty;
        if (bytes.Length < 12)
        {
            reason = $"SKLB header is truncated ({bytes.Length} bytes)";
            return false;
        }
        if (bytes.Length > AnimationGuardPolicy.MaximumPapBytes)
        {
            reason = "SKLB exceeds the validation byte budget";
            return false;
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x736B6C62)
        {
            reason = "Invalid SKLB header";
            return false;
        }

        int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        bool modern = version is 0x31333030 or 0x31333031;
        int headerSize = modern ? 16 : 12;
        if (bytes.Length < headerSize)
        {
            reason = $"SKLB header is truncated ({bytes.Length} bytes)";
            return false;
        }
        if (!modern && version is not (0x31323030 or 0x31313130 or 0x31313030))
        {
            reason = $"Unsupported SKLB version 0x{version:X8}";
            return false;
        }
        uint offset = modern ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12))
            : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(10));
        if (offset < headerSize || offset >= bytes.Length)
        {
            reason = $"Invalid SKLB HKX offset {offset}";
            return false;
        }
        if (bytes.Length - offset <= 8)
        {
            reason = "SKLB HKX payload is empty";
            return false;
        }

        uint? skeletonId = null;
        uint[] mapperIds = [];
        int identityOffset = modern ? 0x14 : 0x0C;
        if (offset >= identityOffset + 5 * sizeof(uint))
        {
            skeletonId = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(identityOffset));
            mapperIds = new uint[4];
            for (int i = 0; i < mapperIds.Length; ++i)
                mapperIds[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(identityOffset + (i + 1) * sizeof(uint)));
        }
        file = new(bytes.AsSpan((int)offset).ToArray(), skeletonId, mapperIds)
        {
            MappersPerSource = version >= 0x31323030 ? 2 : 1,
        };
        return true;
    }
}
