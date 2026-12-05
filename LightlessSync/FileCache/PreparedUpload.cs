using System.Buffers;

namespace LightlessSync.FileCache;

internal enum UploadWireFormat
{
    WrappedLz4,
    Ascf,
}

internal sealed class PreparedUpload : IDisposable
{
    private const int ReadBufferSize = 81920;
    private readonly string? _path;
    private readonly byte[] _buffer = [];
    private Action? _release;

    public PreparedUpload(string hash, string path, long length, Action release, UploadWireFormat format)
        : this(hash, length, release, format)
        => _path = path;

    public PreparedUpload(string hash, byte[] buffer, int length, SemaphoreSlim slots)
        : this(hash, length, () => ReturnBuffer(buffer, slots), UploadWireFormat.Ascf)
        => _buffer = buffer;

    private PreparedUpload(string hash, long length, Action release, UploadWireFormat format)
    {
        Hash = hash;
        Length = length;
        Format = format;
        _release = release;
    }

    public string Hash { get; }
    public long Length { get; }
    public UploadWireFormat Format { get; }

    public Stream OpenRead(long offset = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _release) is null, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, Length);
        Stream stream = _path is { } path
            ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan)
            : new MemoryStream(_buffer, 0, (int)Length, writable: false);
        try
        {
            if (offset != 0)
                stream.Position = offset;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Dispose()
        => Interlocked.Exchange(ref _release, null)?.Invoke();

    internal static void ReturnBuffer(byte[]? buffer, SemaphoreSlim slots)
    {
        if (buffer is not null)
            ArrayPool<byte>.Shared.Return(buffer);
        slots.Release();
    }
}
