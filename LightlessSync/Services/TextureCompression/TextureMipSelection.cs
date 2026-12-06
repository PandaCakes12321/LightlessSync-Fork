namespace LightlessSync.Services.TextureCompression
{

    internal static class TextureMipSelection
    {
        internal static int SelectFirstMip(int width, int height, int mipLevels, int maxDimension)
        {
            if (maxDimension == 0)
                return 0;

            (int targetWidth, int targetHeight) = CalculateTargetSize(width, height, maxDimension);
            return CalculateDropCount(width, height, mipLevels, targetWidth, targetHeight);
        }

        internal static (int width, int height) CalculateTargetSize(int width, int height, int targetMaxDimension)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(targetMaxDimension, 4);
            while (Math.Max(width, height) > targetMaxDimension)
            {
                width = Math.Max(4, width / 2);
                height = Math.Max(4, height / 2);
            }

            return (width, height);
        }

        internal static int CalculateDropCount(int width, int height, int mipLevels, int targetWidth, int targetHeight)
        {
            int drop = 0;
            while ((width > targetWidth || height > targetHeight) && drop + 1 < mipLevels)
            {
                ++drop;
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }

            return drop;
        }

        internal static int ReduceDimension(int dimension, int mipLevels)
            => mipLevels <= 0 ? dimension : Math.Max(1, dimension >> Math.Min(mipLevels, 31));
    }
}
