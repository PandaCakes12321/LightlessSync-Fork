using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.TextureCompression;
using System.Globalization;

namespace LightlessSync.Utils
{
    /// <summary> owns converted and optimized XUBC7 cache filename formats </summary>
    internal static class Xubc7TextureCacheKey
    {
        private const string TextureExtension = ".tex";
        private const string ConvertedVariantSuffix = ".mip-v";
        private const string ConvertedCurrentSuffix = ConvertedVariantSuffix + "2-";
        private const string PreservedCurrentSuffix = ConvertedVariantSuffix + "3-preserved-";
        private const string OptimizedVariantSuffix = ".xubc7-opt-v";
        private const string OptimizedCurrentSuffix = OptimizedVariantSuffix + "2-";

        internal static string GetConvertedKey(string hash, Xubc7TextureOutputPolicy policy)
        {
            string normalizedHash = FileCacheKey.NormalizeHash(hash);
            if (policy.PreserveFormat)
                return normalizedHash + PreservedCurrentSuffix + policy.MaxDimension.ToString(CultureInfo.InvariantCulture);
            return policy.IsFull ? normalizedHash
                : normalizedHash + ConvertedCurrentSuffix + policy.MaxDimension.ToString(CultureInfo.InvariantCulture);
        }

        internal static string GetConvertedVariantPrefix(string hash)
            => FileCacheKey.NormalizeHash(hash) + ConvertedVariantSuffix;

        internal static string GetOptimizedKey(string hash, Xubc7TextureOutputPolicy sourcePolicy,
            TextureMapKind kind, int targetDimension)
        {
            string source = sourcePolicy.IsFull ? "full" : sourcePolicy.MaxDimension.ToString(CultureInfo.InvariantCulture);
            if (sourcePolicy.PreserveFormat)
                source = "p" + source;
            return GetOptimizedPrefix(hash)
                + $"{source}-{kind.ToString().ToLowerInvariant()}-{targetDimension.ToString(CultureInfo.InvariantCulture)}";
        }

        internal static string GetOptimizedPrefix(string hash)
            => FileCacheKey.NormalizeHash(hash) + OptimizedCurrentSuffix;

        internal static string GetOptimizedVariantPrefix(string hash)
            => FileCacheKey.NormalizeHash(hash) + OptimizedVariantSuffix;

        internal static bool TryParseConvertedFileName(ReadOnlySpan<char> hash, ReadOnlySpan<char> fileName, out Xubc7TextureOutputPolicy policy)
        {
            policy = Xubc7TextureOutputPolicy.Full;
            if (!TryStripTextureFileName(hash, fileName, out var variant))
                return false;
            if (variant.IsEmpty)
                return true;

            bool preserved = variant.StartsWith(PreservedCurrentSuffix, StringComparison.OrdinalIgnoreCase);
            string suffix = preserved ? PreservedCurrentSuffix : ConvertedCurrentSuffix;
            if (!variant.StartsWith(suffix, StringComparison.OrdinalIgnoreCase)
                || !TryParseCanonicalDimension(variant[suffix.Length..], out int cap, allowZero: preserved))
                return false;

            policy = cap == 0 ? Xubc7TextureOutputPolicy.Full : Xubc7TextureOutputPolicy.Partial(cap);
            if (preserved)
                policy = policy.Preserved;
            return true;
        }

        internal static bool IsOptimizedFileName(ReadOnlySpan<char> hash, ReadOnlySpan<char> fileName)
        {
            if (!TryStripTextureFileName(hash, fileName, out var variant)
                || !variant.StartsWith(OptimizedCurrentSuffix, StringComparison.OrdinalIgnoreCase))
                return false;

            var value = variant[OptimizedCurrentSuffix.Length..];
            Span<Range> parts = stackalloc Range[3];
            if (value.Split(parts, '-') != 3 || !TryParseCanonicalDimension(value[parts[2]], out _, allowZero: true))
                return false;

            var kindName = value[parts[1]];
            if (!Enum.TryParse(kindName, ignoreCase: true, out TextureMapKind kind)
                || Enum.GetName(kind) is not { } expectedKind || !kindName.Equals(expectedKind, StringComparison.OrdinalIgnoreCase))
                return false;

            var source = value[parts[0]];
            if (source.StartsWith("p", StringComparison.OrdinalIgnoreCase))
                source = source[1..];
            return source.Equals("full", StringComparison.OrdinalIgnoreCase) || TryParseCanonicalDimension(source, out _);
        }

        private static bool TryStripTextureFileName(ReadOnlySpan<char> hash, ReadOnlySpan<char> fileName, out ReadOnlySpan<char> variant)
        {
            hash = hash.Trim();
            if (fileName.Length >= hash.Length + TextureExtension.Length
                && fileName.StartsWith(hash, StringComparison.OrdinalIgnoreCase)
                && fileName.EndsWith(TextureExtension, StringComparison.OrdinalIgnoreCase))
            {
                variant = fileName[hash.Length..^TextureExtension.Length];
                return true;
            }

            variant = default;
            return false;
        }

        private static bool TryParseCanonicalDimension(ReadOnlySpan<char> value, out int dimension, bool allowZero = false)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out dimension)
                || (!(allowZero && dimension == 0) && dimension != TextureOptimizationDefaults.ResolveMaxDimension(dimension)))
                return false;

            Span<char> digits = stackalloc char[10];
            return dimension.TryFormat(digits, out int written, provider: CultureInfo.InvariantCulture)
                && value.SequenceEqual(digits[..written]);
        }
    }
}
