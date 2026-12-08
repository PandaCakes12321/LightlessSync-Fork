namespace LightlessSync.Services.TextureCompression;

public sealed class TextureProcessingMemory
{
    internal const long BudgetBytes = 512L * 1024 * 1024;
    private readonly ByteBudgetLimiter _limiter = new(BudgetBytes);

    internal ValueTask<ByteBudgetLimiter.Lease> AcquireAsync(long bytes, CancellationToken token)
        => _limiter.AcquireAsync(bytes, token);

    internal bool TryAcquire(long bytes, out IAsyncDisposable? lease)
        => _limiter.TryAcquire(bytes, out lease);

    internal static long EstimateWorkingSetBytes(int width, int height, int depth, long sourceBytes)
    {
        if (width <= 0 || height <= 0 || depth <= 0)
        {
            return Math.Clamp(sourceBytes, 1, BudgetBytes);
        }

        try
        {
            var topMipRgbaBytes = checked((long)width * height * depth * 4);
            var rgbaMipChainBytes = checked(topMipRgbaBytes + ((topMipRgbaBytes + 2) / 3));
            var workingSetBytes = checked(
                Math.Max(0, sourceBytes)
                + (rgbaMipChainBytes * 2)
                + (topMipRgbaBytes / 2));
            return Math.Clamp(workingSetBytes, 1, BudgetBytes);
        }
        catch (OverflowException)
        {
            return BudgetBytes;
        }
    }
}
