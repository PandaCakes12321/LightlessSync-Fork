using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace LightlessSync.FileCache;

internal static class FileCacheBinaryCodec
{
    public const int CurrentEntryVersion = 2;
    public const int MaxPathBytes = 1024 * 1024;
    public const int MinimumEntryBytes = 1 + 20 + 1 + (sizeof(long) * 3) + sizeof(int);

    private const int StackBufferSize = 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static void WriteEntry(BinaryWriter writer, FileCacheEntity entry)
        => WriteEntry(writer, FileCacheSnapshotEntry.From(entry), CurrentEntryVersion);

    public static void WriteEntry(BinaryWriter writer, FileCacheEntity entry, int version)
        => WriteEntry(writer, FileCacheSnapshotEntry.From(entry), version);

    public static void WriteEntry(BinaryWriter writer, FileCacheSnapshotEntry entry, int version = CurrentEntryVersion)
    {
        if (!IsSupportedEntryVersion(version))
        {
            throw new InvalidDataException($"Unsupported file cache entry version {version}.");
        }

        Span<byte> prefix = stackalloc byte[(2 * (1 + 32)) + (sizeof(long) * 3) + sizeof(int)];
        int prefixLength = EncodeHash(prefix, entry.Hash);
        if (string.Equals(entry.ContentHash, entry.Hash, StringComparison.OrdinalIgnoreCase))
        {
            prefix[prefixLength++] = 0;
        }
        else
        {
            prefixLength += EncodeHash(prefix[prefixLength..], entry.ContentHash);
        }

        BinaryPrimitives.WriteInt64LittleEndian(prefix[prefixLength..], entry.LastModifiedTicks);
        prefixLength += sizeof(long);
        BinaryPrimitives.WriteInt64LittleEndian(prefix[prefixLength..], entry.Size);
        prefixLength += sizeof(long);
        BinaryPrimitives.WriteInt64LittleEndian(prefix[prefixLength..], entry.CompressedSize);
        prefixLength += sizeof(long);
        int pathBytes = Utf8.GetByteCount(entry.PrefixedFilePath);
        if (pathBytes > MaxPathBytes)
        {
            throw new InvalidDataException($"File cache path exceeds {MaxPathBytes} UTF-8 bytes.");
        }

        BinaryPrimitives.WriteInt32LittleEndian(prefix[prefixLength..], pathBytes);
        prefixLength += sizeof(int);
        Span<byte> suffix = stackalloc byte[1 + (sizeof(ulong) * 3) + sizeof(long)];
        int suffixLength = version >= 2 ? EncodeGeneration(suffix, entry.Generation) : 0;
        int recordBytes = prefixLength + pathBytes + suffixLength;

        if (recordBytes <= StackBufferSize)
        {
            Span<byte> record = stackalloc byte[recordBytes];
            prefix[..prefixLength].CopyTo(record);
            Utf8.GetBytes(entry.PrefixedFilePath, record.Slice(prefixLength, pathBytes));
            suffix[..suffixLength].CopyTo(record[(prefixLength + pathBytes)..]);
            writer.Write(record);
            return;
        }

        writer.Write(prefix[..prefixLength]);
        WriteUtf8Payload(writer, entry.PrefixedFilePath, pathBytes);
        writer.Write(suffix[..suffixLength]);
    }

    public static FileCacheEntity ReadEntry(BinaryReader reader, long endPosition, int version = CurrentEntryVersion)
    {
        if (!IsSupportedEntryVersion(version))
        {
            throw new InvalidDataException($"Unsupported file cache entry version {version}.");
        }

        var hash = ReadHash(reader, endPosition);
        EnsureAvailable(reader.BaseStream, endPosition, 1);
        var contentHashLength = reader.ReadByte();
        var contentHash = contentHashLength == 0
            ? hash
            : ReadHash(reader, endPosition, contentHashLength);
        EnsureAvailable(reader.BaseStream, endPosition, sizeof(long) * 3);
        var ticks = reader.ReadInt64();
        var size = ReadNullableInt64(reader);
        var compressedSize = ReadNullableInt64(reader);
        var path = ReadUtf8(reader, endPosition);
        var generation = version >= 2 ? ReadGeneration(reader, endPosition) : null;
        return new FileCacheEntity(hash, path, ticks, size, compressedSize, contentHash, generation);
    }

    public static bool IsSupportedEntryVersion(int version)
        => version is >= 1 and <= CurrentEntryVersion;

    public static void WriteHash(BinaryWriter writer, string hash)
    {
        Span<byte> bytes = stackalloc byte[1 + 32];
        writer.Write(bytes[..EncodeHash(bytes, hash)]);
    }

    private static int EncodeHash(Span<byte> destination, string hash)
    {
        int byteLength = hash.Length switch
        {
            40 => 20,
            64 => 32,
            _ => throw new InvalidDataException($"Unsupported file cache hash length: {hash.Length}"),
        };

        destination[0] = (byte)byteLength;
        if (Convert.FromHexString(hash.AsSpan(), destination[1..], out _, out _) != OperationStatus.Done)
            throw new InvalidDataException("File cache hash contains invalid hexadecimal data.");

        return byteLength + 1;
    }

    public static string ReadHash(BinaryReader reader, long endPosition)
    {
        EnsureAvailable(reader.BaseStream, endPosition, 1);
        return ReadHash(reader, endPosition, reader.ReadByte());
    }

    public static void WriteUtf8(BinaryWriter writer, ReadOnlySpan<char> value)
    {
        var byteCount = Utf8.GetByteCount(value);
        if (byteCount > MaxPathBytes)
        {
            throw new InvalidDataException($"File cache path exceeds {MaxPathBytes} UTF-8 bytes.");
        }

        writer.Write(byteCount);
        WriteUtf8Payload(writer, value, byteCount);
    }

    private static void WriteUtf8Payload(BinaryWriter writer, ReadOnlySpan<char> value, int byteCount)
    {
        if (byteCount <= StackBufferSize)
        {
            Span<byte> buffer = stackalloc byte[byteCount];
            writer.Write(buffer[..Utf8.GetBytes(value, buffer)]);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            writer.Write(rented.AsSpan(0, Utf8.GetBytes(value, rented)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static string ReadUtf8(BinaryReader reader, long endPosition)
    {
        EnsureAvailable(reader.BaseStream, endPosition, sizeof(int));
        var length = reader.ReadInt32();
        if (length is < 0 or > MaxPathBytes)
        {
            throw new InvalidDataException($"Invalid file cache path byte length: {length}");
        }

        EnsureAvailable(reader.BaseStream, endPosition, length);
        if (length <= StackBufferSize)
        {
            Span<byte> bytes = stackalloc byte[length];
            reader.BaseStream.ReadExactly(bytes);
            return Utf8.GetString(bytes);
        }

        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            reader.BaseStream.ReadExactly(rented.AsSpan(0, length));
            return Utf8.GetString(rented, 0, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string ReadHash(BinaryReader reader, long endPosition, int byteLength)
    {
        if (byteLength is not (20 or 32))
        {
            throw new InvalidDataException($"Unsupported file cache binary hash length: {byteLength}");
        }

        EnsureAvailable(reader.BaseStream, endPosition, byteLength);
        Span<byte> bytes = stackalloc byte[32];
        reader.BaseStream.ReadExactly(bytes[..byteLength]);
        return Convert.ToHexString(bytes[..byteLength]);
    }

    private static long? ReadNullableInt64(BinaryReader reader)
    {
        var value = reader.ReadInt64();
        return value == long.MinValue ? null : value;
    }

    private static int EncodeGeneration(Span<byte> destination, FileGenerationIdentity? generation)
    {
        if (generation is not { IsValid: true } value)
        {
            destination[0] = 0;
            return 1;
        }

        destination[0] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(destination[1..], value.VolumeSerialNumber);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[(1 + sizeof(ulong))..], value.FileIdLow);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[(1 + (sizeof(ulong) * 2))..], value.FileIdHigh);
        BinaryPrimitives.WriteInt64LittleEndian(destination[(1 + (sizeof(ulong) * 3))..], value.ChangeTime);
        return 1 + (sizeof(ulong) * 3) + sizeof(long);
    }

    private static FileGenerationIdentity? ReadGeneration(BinaryReader reader, long endPosition)
    {
        EnsureAvailable(reader.BaseStream, endPosition, 1);
        var present = reader.ReadByte();
        if (present == 0)
        {
            return null;
        }

        if (present != 1)
        {
            throw new InvalidDataException($"Invalid file generation marker: {present}");
        }

        EnsureAvailable(reader.BaseStream, endPosition, sizeof(ulong) * 3 + sizeof(long));
        var generation = new FileGenerationIdentity(
            reader.ReadUInt64(),
            reader.ReadUInt64(),
            reader.ReadUInt64(),
            reader.ReadInt64());
        return generation.IsValid
            ? generation
            : throw new InvalidDataException("File cache entry contains an invalid file generation identity.");
    }

    private static void EnsureAvailable(Stream stream, long endPosition, int length)
    {
        if (length < 0 || endPosition - stream.Position < length)
        {
            throw new InvalidDataException("File cache record ended before all fields were read.");
        }
    }
}
