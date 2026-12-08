using LightlessSync.Services.Diagnostics.Profiling;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace LightlessSync.FileCache;

internal readonly record struct FileCacheSnapshotEntry(
    string Hash,
    string ContentHash,
    string PrefixedFilePath,
    long LastModifiedTicks,
    long Size,
    long CompressedSize,
    FileGenerationIdentity? Generation)
{
    public static FileCacheSnapshotEntry From(FileCacheEntity entry)
        => new(
            entry.Hash,
            entry.EffectiveContentHash,
            entry.PrefixedFilePath,
            entry.LastModifiedTicks,
            entry.Size ?? long.MinValue,
            entry.CompressedSize ?? long.MinValue,
            entry.Generation);
}

internal static class FileCacheSnapshot
{
    private const int ChecksumLength = 32;
    private const int ChecksumBufferSize = 64 * 1024;
    private const int HeaderLength = 16;
    private const int Version = FileCacheBinaryCodec.CurrentEntryVersion;

    private static ReadOnlySpan<byte> Magic => "LLFCACHE"u8;

    public static void Write(FileStream stream, IReadOnlyList<FileCacheSnapshotEntry> entries, CancellationToken cancellationToken)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheSnapshotWrite);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(entries);
        if (!stream.CanWrite || !stream.CanSeek)
        {
            throw new ArgumentException("The snapshot stream must support writing and seeking.", nameof(stream));
        }

        stream.SetLength(0);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (LightlessProfiler.Measure(ProfileZone.FileCacheSnapshotEncode))
        {
            var bufferedStream = new BufferedStream(new SnapshotHashingStream(stream, hash), ChecksumBufferSize);
            using var writer = new BinaryWriter(bufferedStream, Encoding.UTF8);
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(entries.Count);

            for (var index = 0; index < entries.Count; index++)
            {
                if ((index & 1023) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                FileCacheBinaryCodec.WriteEntry(writer, entries[index]);
            }
        }

        Span<byte> checksum = stackalloc byte[ChecksumLength];
        hash.GetHashAndReset(checksum);
        stream.Write(checksum);
        using (LightlessProfiler.Measure(ProfileZone.FileCacheSnapshotFlush))
        {
            stream.Flush(flushToDisk: true);
        }
    }

    public static int Read(
        FileStream stream,
        Action<int> prepare,
        Action<FileCacheEntity> add,
        CancellationToken cancellationToken)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheSnapshotRead);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(add);
        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException("The snapshot stream must support reading and seeking.", nameof(stream));
        }

        var payloadLength = stream.Length - ChecksumLength;
        if (payloadLength < HeaderLength)
        {
            throw new InvalidDataException($"Invalid file cache snapshot length: {stream.Length}");
        }

        VerifyChecksum(stream, payloadLength, cancellationToken);
        stream.Position = 0;
        Span<byte> magic = stackalloc byte[8];
        stream.ReadExactly(magic);
        if (!magic.SequenceEqual(Magic))
        {
            throw new InvalidDataException("File cache snapshot has an invalid signature.");
        }

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var version = reader.ReadInt32();
        if (!FileCacheBinaryCodec.IsSupportedEntryVersion(version))
        {
            throw new InvalidDataException($"Unsupported file cache snapshot version {version}.");
        }

        var count = reader.ReadInt32();
        var maximumEntryCount = (payloadLength - HeaderLength) / FileCacheBinaryCodec.MinimumEntryBytes;
        if (count < 0 || count > maximumEntryCount)
        {
            throw new InvalidDataException(
                $"File cache snapshot entry count {count} cannot fit in its {payloadLength} byte payload.");
        }

        prepare(count);
        for (var index = 0; index < count; index++)
        {
            if ((index & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            add(FileCacheBinaryCodec.ReadEntry(reader, payloadLength, version));
        }

        var trailingBytes = payloadLength - stream.Position;
        if (trailingBytes != 0)
        {
            throw new InvalidDataException($"File cache snapshot contains {trailingBytes} trailing payload bytes.");
        }

        return count;
    }

    private static void VerifyChecksum(FileStream stream, long payloadLength, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(ChecksumBufferSize);
        try
        {
            var remaining = payloadLength;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var requested = (int)Math.Min(remaining, buffer.Length);
                var read = stream.Read(buffer, 0, requested);
                if (read == 0)
                {
                    throw new EndOfStreamException("File cache snapshot ended before its checksum.");
                }

                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        Span<byte> computed = stackalloc byte[ChecksumLength];
        if (!hash.TryGetHashAndReset(computed, out var written) || written != ChecksumLength)
        {
            throw new CryptographicException("Could not compute the file cache snapshot checksum.");
        }

        Span<byte> persisted = stackalloc byte[ChecksumLength];
        stream.ReadExactly(persisted);
        if (!CryptographicOperations.FixedTimeEquals(persisted, computed))
        {
            throw new InvalidDataException("File cache snapshot checksum does not match.");
        }
    }

    private sealed class SnapshotHashingStream(Stream destination, IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => destination.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
            => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            hash.AppendData(buffer);
            destination.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Span<byte> buffer = stackalloc byte[1];
            buffer[0] = value;
            Write(buffer);
        }

        public override void Flush() => destination.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
