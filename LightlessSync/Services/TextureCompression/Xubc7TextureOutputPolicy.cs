using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Utils;

namespace LightlessSync.Services.TextureCompression
{
    public readonly record struct Xubc7TextureOutputPolicy
    {
        private Xubc7TextureOutputPolicy(int maxDimension, bool preserveFormat = false)
            => (MaxDimension, PreserveFormat) = (maxDimension, preserveFormat);

        public int MaxDimension { get; }
        internal bool PreserveFormat { get; }
        public bool IsFull => MaxDimension == 0;
        public static Xubc7TextureOutputPolicy Full => default;

        internal bool CanSatisfy(Xubc7TextureOutputPolicy requested)
            => PreserveFormat == requested.PreserveFormat && (IsFull || this == requested);

        internal static Xubc7TextureOutputPolicy Partial(int maxDimension)
            => new(TextureOptimizationDefaults.ResolveMaxDimension(maxDimension));

        internal Xubc7TextureOutputPolicy FullSize => new(0, PreserveFormat);

        internal Xubc7TextureOutputPolicy Preserved => new(MaxDimension, true);

        internal string GetCacheKey(string hash)
            => Xubc7TextureCacheKey.GetConvertedKey(hash, this);

        internal static string GetVariantPrefix(string hash)
            => Xubc7TextureCacheKey.GetConvertedVariantPrefix(hash);
    }

    internal readonly record struct Xubc7TextureOutputSettings(bool AllowPartial, int MaxDimension)
    {
        internal static Xubc7TextureOutputSettings Capture(PlayerPerformanceConfig config, bool allowDownscale)
            => new(
                allowDownscale && config.EnableTextureDownscale
                    && !config.OnlyDownscaleUncompressedTextures && !config.KeepOriginalTextureFiles,
                TextureOptimizationDefaults.ResolveMaxDimension(config.TextureDownscaleMaxDimension));

        internal Xubc7TextureOutputPolicy Resolve(IReadOnlyList<string> gamePaths, Func<string, TextureMapKind> determineMapKind)
        {
            if (!AllowPartial || gamePaths.Count == 0)
                return Xubc7TextureOutputPolicy.Full;

            for (int i = 0; i < gamePaths.Count; i++)
            {
                if (gamePaths[i] is not { } gamePath || !AssetPathClassifier.IsTexturePath(gamePath))
                    return Xubc7TextureOutputPolicy.Full;
            }

            for (int i = 0; i < gamePaths.Count; i++)
                if (determineMapKind(gamePaths[i]) is TextureMapKind.Unknown or TextureMapKind.Index)
                    return Xubc7TextureOutputPolicy.Full;

            return Xubc7TextureOutputPolicy.Partial(MaxDimension);
        }
    }
}
