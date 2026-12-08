using LightlessSync.Utils;

namespace LightlessSync.WebAPI.Files;

internal sealed class RecentSpoolBytes : IDisposable
{
    internal const int MaxCapacity = 2 * 1024 * 1024;
    private const int MaxBuffers = 4;
    private const int BufferAlignment = 64 * 1024;
    private static readonly Lock BufferLock = new();
    private static readonly DownloadBufferSlot[] Buffers = new DownloadBufferSlot[MaxBuffers];

    private readonly Lock _sync = new();
    private readonly int _slot;
    private readonly long _initialLength;
    private byte[]? _buffer;
    private long _start;
    private long _end;

    private RecentSpoolBytes(int slot, byte[] buffer, long initialLength)
    {
        _slot = slot;
        _buffer = buffer;
        _initialLength = initialLength;
        _start = initialLength;
        _end = initialLength;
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
            Buffers[index] = DownloadBufferSlot.Reserved;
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
            ref readonly DownloadBufferSlot entry = ref Buffers[i];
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
            Buffers[index] = new(data, Environment.TickCount64);
    }

    internal static void TrimIdleBuffers(long expiredCutoff, long surplusCutoff)
    {
        lock (BufferLock)
            DownloadBufferSlot.TrimIdle(Buffers, expiredCutoff, surplusCutoff, keepSecond: false);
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
        if (position < _initialLength)
            return 0;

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
            ReturnBuffer(_slot, data);
        }
    }
}
