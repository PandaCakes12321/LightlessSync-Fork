using ASCF;
using System.Buffers;

namespace LightlessSync.FileFormats.Ascf;

internal sealed class AscfDownloadBufferPool : ArrayPool<byte>
{
    private const int MinimumSize = 128 * 1024;
    private const int MaximumSize = AscfFileFormat.DefaultRawChunkBytes;
    private const int SizeIncrement = 64 * 1024;
    private const int RetainedBuffers = 8;
    private static readonly AscfDownloadBufferPool _pool = new();

    private readonly Lock _lock = new();
    private readonly byte[]?[] _idle = new byte[]?[RetainedBuffers];

    public static ArrayPool<byte> ForSize(int minimumLength)
        => minimumLength is >= MinimumSize and <= MaximumSize ? _pool : ArrayPool<byte>.Shared;

    public override byte[] Rent(int minimumLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumLength, MinimumSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimumLength, MaximumSize);

        lock (_lock)
        {
            int best = -1;
            for (int i = 0; i < _idle.Length; i++)
            {
                if (_idle[i] is { } buffer && buffer.Length >= minimumLength
                    && (best < 0 || buffer.Length < _idle[best]!.Length))
                    best = i;
            }

            if (best >= 0)
            {
                byte[] buffer = _idle[best]!;
                _idle[best] = null;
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
                if (_idle[i] is not { } buffer)
                {
                    _idle[i] = array;
                    return;
                }

                if (buffer.Length < _idle[smallest]!.Length)
                    smallest = i;
            }

            // Keep larger buffers because they can also satisfy smaller requests.
            if (array.Length > _idle[smallest]!.Length)
                _idle[smallest] = array;
        }
    }
}
