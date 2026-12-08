using ASCF;
using LightlessSync.Utils;
using System.Buffers;

namespace LightlessSync.FileFormats.Ascf;

internal sealed class AscfDownloadBufferPool(int minimumSize, int maximumSize, int retainedBuffers) : ArrayPool<byte>
{
    private const int MinimumScratchSize = 128 * 1024;
    private const int SizeIncrement = 64 * 1024;

    internal const int MaximumXubc7PrefixBytes = 6 * 1024 * 1024;

    private static readonly AscfDownloadBufferPool _scratch = new(MinimumScratchSize, AscfFileFormat.DefaultRawChunkBytes, 8);
    internal static readonly AscfDownloadBufferPool Xubc7Prefixes = new(1, MaximumXubc7PrefixBytes, 3);

    private readonly Lock _lock = new();
    private readonly DownloadBufferSlot[] _idle = new DownloadBufferSlot[retainedBuffers];

    public static ArrayPool<byte> ForSize(int minimumLength)
        => minimumLength is >= MinimumScratchSize and <= AscfFileFormat.DefaultRawChunkBytes ? _scratch : ArrayPool<byte>.Shared;

    public override byte[] Rent(int minimumLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumLength, minimumSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimumLength, maximumSize);

        lock (_lock)
        {
            int best = -1;
            for (int i = 0; i < _idle.Length; i++)
            {
                if (_idle[i].Buffer is { } buffer && buffer.Length >= minimumLength
                    && (best < 0 || buffer.Length < _idle[best].Buffer!.Length))
                    best = i;
            }

            if (best >= 0)
            {
                byte[] buffer = _idle[best].Buffer!;
                _idle[best] = default;
                return buffer;
            }
        }

        int capacity = (minimumLength + SizeIncrement - 1) & ~(SizeIncrement - 1);
        return GC.AllocateUninitializedArray<byte>(capacity);
    }

    public override void Return(byte[] array, bool clearArray = false)
    {
        if (clearArray)
            Array.Clear(array);

        lock (_lock)
        {
            int smallest = 0;
            for (int i = 0; i < _idle.Length; i++)
            {
                if (_idle[i].Buffer is not { } buffer)
                {
                    _idle[i] = new(array, Environment.TickCount64);
                    return;
                }

                if (buffer.Length < _idle[smallest].Buffer!.Length)
                    smallest = i;
            }

            // Keep larger buffers because they can also satisfy smaller requests.
            if (array.Length > _idle[smallest].Buffer!.Length)
                _idle[smallest] = new(array, Environment.TickCount64);
        }
    }

    internal static void TrimIdleBuffers(long expiredCutoff, long scratchCutoff, long prefixCutoff)
    {
        _scratch.TrimIdle(expiredCutoff, scratchCutoff);
        Xubc7Prefixes.TrimIdle(expiredCutoff, prefixCutoff);
    }

    internal void TrimIdle(long expiredCutoff, long surplusCutoff)
    {
        lock (_lock)
            DownloadBufferSlot.TrimIdle(_idle, expiredCutoff, surplusCutoff, keepSecond: true);
    }
}
