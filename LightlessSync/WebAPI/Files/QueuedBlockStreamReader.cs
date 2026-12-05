using System.Buffers;

namespace LightlessSync.WebAPI.Files;

internal readonly record struct QueuedBlockEntryHeader(string Hash, long Length);

internal sealed class QueuedBlockStreamReader : Stream
{
    public const byte XorMask = 42;
    private const int MaxHashLength = 64;
    private const int MaxLengthDigits = 20;
    private const int BufferSize = 128;

    private readonly Stream _source;
    private readonly byte _xorMask;
    private readonly byte[] _buffer = new byte[BufferSize];
    private readonly char[] _hash = new char[MaxHashLength];
    private int _bufferOffset;
    private int _bufferLength;
    private long _position;

    public QueuedBlockStreamReader(Stream source, byte xorMask)
    {
        _source = source;
        _xorMask = xorMask;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public async ValueTask<QueuedBlockEntryHeader?> ReadNextAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var hashLength = 0;
        var length = 0L;
        var lengthDigits = 0;
        var started = false;
        var readingLength = false;

        while (true)
        {
            if (_bufferOffset == _bufferLength)
            {
                _bufferLength = await _source.ReadAsync(_buffer, token).ConfigureAwait(false);
                _bufferOffset = 0;
                if (_bufferLength == 0)
                {
                    if (!started)
                        return null;
                    throw new EndOfStreamException();
                }
            }

            if (!started)
            {
                _position++;
                if ((_buffer[_bufferOffset++] ^ _xorMask) != '#')
                    throw new InvalidDataException("Queued block entry does not start with '#'.");
                started = true;
            }

            while (_bufferOffset < _bufferLength)
            {
                _position++;
                char readChar = (char)(_buffer[_bufferOffset++] ^ _xorMask);
                if (readChar == '#')
                {
                    if (lengthDigits == 0)
                        throw new InvalidDataException("Queued block entry length is invalid.");

                    return new QueuedBlockEntryHeader(new string(_hash, 0, hashLength), length);
                }

                if (readChar == ':')
                {
                    if (readingLength || hashLength == 0)
                        throw new InvalidDataException("Queued block entry header is invalid.");

                    readingLength = true;
                }
                else if (!readingLength)
                {
                    if (hashLength == _hash.Length)
                        throw new InvalidDataException("Queued block entry hash is too long.");

                    _hash[hashLength++] = readChar;
                }
                else
                {
                    int digit = readChar - '0';
                    if ((uint)digit > 9 || lengthDigits++ == MaxLengthDigits)
                        throw new InvalidDataException("Queued block entry length is invalid.");

                    try
                    {
                        length = checked(length * 10 + digit);
                    }
                    catch (OverflowException ex)
                    {
                        throw new InvalidDataException("Queued block entry length is invalid.", ex);
                    }
                }
            }
        }
    }

    public async Task DrainEntryAsync(long payloadStart, long payloadLength, CancellationToken token)
    {
        var payloadEnd = checked(payloadStart + payloadLength);
        var remaining = payloadEnd - Position;
        if (remaining < 0)
            throw new InvalidDataException("Queued block decoder read beyond its entry.");
        if (remaining == 0)
            return;

        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(64 * 1024, remaining));
        try
        {
            while (remaining > 0)
            {
                var read = await ReadAsync(
                        buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                        token)
                    .ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException();

                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);

        var buffered = ReadBuffered(buffer.AsSpan(offset, count));
        if (buffered > 0)
            return buffered;

        var read = _source.Read(buffer, offset, count);
        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var buffered = ReadBuffered(buffer.Span);
        if (buffered > 0)
            return buffered;

        var read = await _source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private int ReadBuffered(Span<byte> destination)
    {
        var length = Math.Min(destination.Length, _bufferLength - _bufferOffset);
        if (length == 0)
            return 0;

        _buffer.AsSpan(_bufferOffset, length).CopyTo(destination);
        _bufferOffset += length;
        _position += length;
        return length;
    }

    public override void Flush()
        => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();
}
