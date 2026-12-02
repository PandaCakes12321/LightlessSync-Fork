using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace LightlessSync.WebAPI.Files;

internal sealed class ProgressiveFileReadStream : Stream
{
    internal const int MaxRecentByteCapacity = 2 * 1024 * 1024;
    private readonly string _path;
    private readonly RecentSpoolBytes? _recent;
    private FileStream? _stream;
    private IAsyncDisposable? _readContext;
    private volatile Channel<byte>? _dataAvailable;
    private long _availableLength;
    private long _waitingForLength;
    private long _position;
    private ExceptionDispatchInfo? _failure;
    private int _completed;
    private int _inputClosed;
    private bool _disposed;

    public ProgressiveFileReadStream(string path, long availableLength, int recentByteCapacity = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(availableLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(recentByteCapacity, MaxRecentByteCapacity);

        _path = path;
        _availableLength = availableLength;
        _recent = recentByteCapacity > 0 ? RecentSpoolBytes.TryCreate(availableLength, recentByteCapacity) : null;
    }

    private FileStream OpenStream()
    {
        var stream = _stream ??= new FileStream(
            _path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (_recent is not null && stream.Position != _position)
            stream.Position = _position;
        return stream;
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

    private bool IsDisposed => Volatile.Read(ref _disposed);

    internal bool WouldUnblockReader(long availableLength)
    {
        long waitingFor = Volatile.Read(ref _waitingForLength);
        return !IsDisposed && waitingFor > Volatile.Read(ref _availableLength) && waitingFor <= availableLength;
    }

    public void AdvanceTo(long availableLength, ReadOnlySpan<byte> appended = default)
    {
        if (IsDisposed || Volatile.Read(ref _completed) != 0 || availableLength <= Volatile.Read(ref _availableLength))
            return;
        _recent?.Remember(availableLength, appended);
        Interlocked.Exchange(ref _availableLength, availableLength);
        long waitingFor = Volatile.Read(ref _waitingForLength);
        if (waitingFor > 0 && availableLength >= waitingFor
            && Interlocked.CompareExchange(ref _waitingForLength, 0, waitingFor) == waitingFor)
            SignalReader();
    }

    public void Complete(Exception? failure = null)
    {
        if (failure is not null)
            Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(failure), null);

        if (Interlocked.Exchange(ref _completed, 1) == 0)
            SignalReader();
    }

    internal void OwnReadContext(IAsyncDisposable context) => _readContext = context;

    internal ProgressiveFileReadStream OpenReplay()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (Volatile.Read(ref _completed) == 0)
            throw new InvalidOperationException("The progressive spool is still receiving data.");
        _failure?.Throw();
        ProgressiveFileReadStream replay = new(_path, Volatile.Read(ref _availableLength));
        replay.Complete();
        return replay;
    }

    public async ValueTask WaitForAvailableLengthAsync(long requiredLength, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requiredLength);
        while (true)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            token.ThrowIfCancellationRequested();
            _failure?.Throw();
            if (Volatile.Read(ref _availableLength) >= requiredLength)
                return;
            if (Volatile.Read(ref _completed) != 0)
            {
                if (Volatile.Read(ref _availableLength) >= requiredLength)
                    return;
                _failure?.Throw();
                throw new EndOfStreamException("Download ended before the requested bytes arrived.");
            }
            await WaitForPublicationAsync(requiredLength, token).ConfigureAwait(false);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        if (count == 0)
            return 0;

        while (true)
        {
            var readable = GetReadableCount(count);
            if (readable > 0)
            {
                int read = _recent?.Read(_position, buffer.AsSpan(offset, readable)) ?? 0;
                if (read == 0)
                    read = OpenStream().Read(buffer, offset, readable);
                return AdvanceReadPosition(read);
            }

            if (TryFinishRead())
            {
                CloseInputAsync().AsTask().GetAwaiter().GetResult();
                return 0;
            }

            WaitForPublicationAsync(_position + 1, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return 0;

        while (true)
        {
            var readable = GetReadableCount(buffer.Length);
            if (readable > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = _recent?.Read(_position, buffer.Span[..readable]) ?? 0;
                if (read == 0)
                    read = await OpenStream().ReadAsync(buffer[..readable], cancellationToken).ConfigureAwait(false);
                return AdvanceReadPosition(read);
            }

            if (TryFinishRead())
            {
                await CloseInputAsync().ConfigureAwait(false);
                return 0;
            }

            await WaitForPublicationAsync(_position + 1, cancellationToken).ConfigureAwait(false);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private int AdvanceReadPosition(int read)
    {
        if (read <= 0)
            throw new EndOfStreamException("Download spool ended before its published length.");
        _position += read;
        return read;
    }

    private int GetReadableCount(int requested)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var remaining = Volatile.Read(ref _availableLength) - _position;
        return remaining <= 0 ? 0 : (int)Math.Min(requested, remaining);
    }

    private bool TryFinishRead()
    {
        if (Volatile.Read(ref _completed) == 0)
            return false;

        _failure?.Throw();
        return _position >= Volatile.Read(ref _availableLength);
    }

    private ValueTask<byte> WaitForPublicationAsync(long requiredLength, CancellationToken token)
    {
        var signal = _dataAvailable ??= Channel.CreateBounded<byte>(
            new BoundedChannelOptions(1)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropWrite,
            });

        Interlocked.Exchange(ref _waitingForLength, requiredLength);
        return Volatile.Read(ref _availableLength) < requiredLength && Volatile.Read(ref _completed) == 0 && !IsDisposed
            ? signal.Reader.ReadAsync(token)
            : default;
    }

    private void SignalReader()
        => _dataAvailable?.Writer.TryWrite(0);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, true))
            return ValueTask.CompletedTask;

        SignalReader();
        return CloseInputAsync();
    }

    private async ValueTask CloseInputAsync()
    {
        if (Interlocked.Exchange(ref _inputClosed, 1) != 0)
            return;

        var stream = _stream;
        _stream = null;
        var context = _readContext;
        _readContext = null;
        try
        {
            _recent?.Dispose();
            if (stream is not null)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (context is not null)
                await context.DisposeAsync().ConfigureAwait(false);
        }
    }

    public override void Flush()
        => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();

    private sealed class RecentSpoolBytes(int slot, byte[] buffer, long initialLength) : IDisposable
    {
        private const int MaxBuffers = 4;
        private const int BufferAlignment = 64 * 1024;
        private static readonly Lock BufferLock = new();
        private static readonly BufferSlot[] Buffers = new BufferSlot[MaxBuffers];

        private readonly Lock _sync = new();
        private readonly long _initialLength = initialLength;
        private byte[]? _buffer = buffer;
        private long _start = initialLength;
        private long _end = initialLength;

        private struct BufferSlot
        {
            internal byte[]? Buffer;
            internal bool InUse;
        }

        internal static RecentSpoolBytes? TryCreate(long initialLength, int capacity)
        {
            int index;
            byte[]? retained;
            lock (BufferLock)
            {
                index = FindBuffer(capacity);
                if (index < 0) return null;
                retained = Buffers[index].Buffer;
                Buffers[index] = new BufferSlot { InUse = true };
            }

            try
            {
                int size = (capacity + BufferAlignment - 1) & ~(BufferAlignment - 1);
                byte[] data = retained is not null && retained.Length >= capacity
                    ? retained : GC.AllocateUninitializedArray<byte>(size);
                return new RecentSpoolBytes(index, data, initialLength);
            }
            catch
            {
                ReturnBuffer(index, retained);
                throw;
            }
        }

        private static int FindBuffer(int capacity)
        {
            int smallest = -1;
            int bestFit = -1;
            for (int i = 0; i < Buffers.Length; ++i)
            {
                ref BufferSlot entry = ref Buffers[i];
                if (entry.InUse) continue;
                int length = entry.Buffer?.Length ?? 0;
                if (length >= capacity)
                {
                    if (bestFit < 0 || length < Buffers[bestFit].Buffer!.Length)
                        bestFit = i;
                }
                else if (smallest < 0 || length < (Buffers[smallest].Buffer?.Length ?? 0))
                {
                    smallest = i;
                }
            }
            return bestFit >= 0 ? bestFit : smallest;
        }

        private static void ReturnBuffer(int index, byte[]? data)
        {
            lock (BufferLock)
                Buffers[index] = new BufferSlot { Buffer = data };
        }

        internal void Remember(long end, ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty) return;
            lock (_sync)
            {
                if (_buffer is not { } data) return;
                long start = end - bytes.Length;
                bytes.CopyTo(data.AsSpan(checked((int)(start - _initialLength))));
                if (_end != start)
                    _start = start;
                _end = end;
            }
        }

        internal int Read(long position, Span<byte> destination)
        {
            lock (_sync)
            {
                if (_buffer is not { } data || position < _start || position >= _end) return 0;
                int count = (int)Math.Min(destination.Length, _end - position);
                data.AsSpan((int)(position - _initialLength), count).CopyTo(destination);
                return count;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_buffer is not { } data) return;
                _buffer = null;
                ReturnBuffer(slot, data);
            }
        }
    }
}
