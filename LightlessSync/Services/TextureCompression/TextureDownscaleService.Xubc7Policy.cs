using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Utils;
using Lumina.Data.Files;

namespace LightlessSync.Services.TextureCompression
{
    public sealed partial class TextureDownscaleService
    {
        internal string GetPreferredPath(string hash, string sourcePath, IReadOnlyList<string> gamePaths, bool allowDownscale)
        {
            if (!allowDownscale || gamePaths.Count == 0)
                return sourcePath;

            for (int i = 0; i < gamePaths.Count; i++)
                if (!AssetPathClassifier.IsTexturePath(gamePaths[i]))
                    return sourcePath;

            var (_, kind) = SelectTextureMap(gamePaths, sourcePath);
            return GetPreferredPath(hash, sourcePath, kind, allowDownscale);
        }

        internal (string GamePath, TextureMapKind MapKind) SelectTextureMap(IReadOnlyList<string> paths, string sourcePath)
        {
            if (paths.Count == 0)
                return (string.Empty, TextureMapKind.Unknown);

            var kind = _textureMetadataHelper.DetermineMapKind(paths[0], sourcePath);
            for (int i = 1; i < paths.Count; i++)
                if (kind == TextureMapKind.Unknown || _textureMetadataHelper.DetermineMapKind(paths[i], sourcePath) != kind)
                    return (sourcePath, TextureMapKind.Unknown);

            return (paths[0], kind);
        }

        internal string GetPreferredPath(string hash, string sourcePath, TextureMapKind kind, bool allowDownscale)
        {
            if (!allowDownscale)
                return sourcePath;

            Xubc7DownscaleOutput? output = null;
            if (TextureDerivedCacheService.IsXubc7Path(sourcePath, _configService.Current.CacheFolder))
            {
                if (kind == TextureMapKind.Unknown)
                    return sourcePath;
                output = CaptureXubc7DownscaleOutput(hash, sourcePath, kind);
                if (!output.HasValue)
                    return sourcePath;
            }

            string candidate = output.HasValue
                ? _downscaledPaths.GetPreferredPath(output.Value.CacheKey, sourcePath,
                    () => Path.Combine(GetCacheRoot(), FolderName, output.Value.CacheKey + ".tex"))
                : GetPreferredPath(hash, sourcePath);
            return CachePathUtils.LocalPathComparer.Equals(candidate, sourcePath)
                || !IsCurrentDownscaledTexture(sourcePath, candidate, kind, allowDownscale, output)
                    ? sourcePath
                    : candidate;
        }

        internal bool IsCurrentDownscaledTexture(
            string sourcePath, string candidate, TextureMapKind mapKind, bool allowDownscale = true,
            Xubc7DownscaleOutput? capturedOutput = null)
        {
            using var outputStream = TryOpenValidTexFile(candidate, out TexHeaderInfo output);
            if (outputStream == null)
                return false;

            if (CachePathUtils.LocalPathComparer.Equals(sourcePath, candidate))
                return IsCurrentDownscaledTexture(output, output, mapKind, allowDownscale, capturedOutput);

            return TryReadTexHeader(sourcePath, out TexHeaderInfo source)
                && IsCurrentDownscaledTexture(source, output, mapKind, allowDownscale, capturedOutput);
        }

        private bool IsCurrentDownscaledTexture(
            in TexHeaderInfo source, in TexHeaderInfo output, TextureMapKind mapKind, bool allowDownscale = true,
            Xubc7DownscaleOutput? capturedOutput = null)
        {
            if (!source.IsSupported2D || !output.IsSupported2D)
                return false;

            PlayerPerformanceConfig config = _playerPerformanceConfigService.Current;
            int width = source.Width;
            int height = source.Height;
            bool isCompressed = IsBlockCompressedFormat(source.Format);
            bool enabled = capturedOutput?.EnableDownscale ?? config.EnableTextureDownscale;
            bool uncompressedOnly = capturedOutput?.UncompressedOnly ?? config.OnlyDownscaleUncompressedTextures;
            if (allowDownscale && enabled && mapKind != TextureMapKind.Unknown
                && (!uncompressedOnly || !isCompressed))
            {
                int maxDimension = capturedOutput?.MaxDimension ?? ResolveTargetMaxDimension();
                if (mapKind == TextureMapKind.Index)
                {
                    (width, height) = CalculateTargetSize(width, height, maxDimension);
                }
                else
                {
                    int firstMip = TextureMipSelection.SelectFirstMip(width, height, source.MipLevels, maxDimension);
                    int selectedWidth = Math.Max(1, width >> firstMip);
                    int selectedHeight = Math.Max(1, height >> firstMip);
                    if (!isCompressed || TextureCompressionCapabilities.SupportsBlockCompressedDimensions(selectedWidth, selectedHeight))
                    {
                        width = selectedWidth;
                        height = selectedHeight;
                    }
                }
            }

            return output.Width == width && output.Height == height
                && (mapKind != TextureMapKind.Unknown || output.Format == TexFile.TextureFormat.BC7);
        }

        internal Xubc7DownscaleOutput? CaptureXubc7DownscaleOutput(string hash, string sourcePath, TextureMapKind kind)
        {
            if (!TextureDerivedCacheService.TryGetOutputPolicy(hash, sourcePath, _configService.Current.CacheFolder, out var sourcePolicy))
                return null;

            PlayerPerformanceConfig config = _playerPerformanceConfigService.Current;
            int maxDimension = TextureOptimizationDefaults.ResolveMaxDimension(config.TextureDownscaleMaxDimension);
            bool enabled = config.EnableTextureDownscale;
            bool uncompressedOnly = config.OnlyDownscaleUncompressedTextures;
            string cacheKey = Xubc7DownscaleOutput.GetCacheKey(hash, sourcePolicy, kind, enabled && !uncompressedOnly ? maxDimension : 0);
            return new Xubc7DownscaleOutput(cacheKey, sourcePolicy, kind, enabled, uncompressedOnly, maxDimension);
        }

        internal static IEnumerable<string> EnumerateDownscaledCachePaths(string cacheFolder, string hash)
            => ManagedAssetPathUtils.EnumerateTextureCachePaths(Path.Combine(cacheFolder, FolderName),
                FileCacheKey.NormalizeHash(hash), Xubc7TextureCacheKey.GetOptimizedVariantPrefix(hash));

        internal Xubc7TextureOutputSettings CaptureXubc7OutputSettings(bool allowDownscale = true)
            => Xubc7TextureOutputSettings.Capture(_playerPerformanceConfigService.Current, allowDownscale);

        internal Xubc7TextureOutputPolicy ResolveXubc7OutputPolicy(
            Xubc7TextureOutputSettings settings, IEnumerable<string> gamePaths)
            => settings.Resolve(gamePaths, gamePath => _textureMetadataHelper.DetermineMapKind(gamePath));
    }

    internal readonly record struct Xubc7DownscaleOutput(
        string CacheKey, Xubc7TextureOutputPolicy SourcePolicy, TextureMapKind MapKind,
        bool EnableDownscale, bool UncompressedOnly, int MaxDimension)
    {
        internal static string GetCacheKey(string hash, Xubc7TextureOutputPolicy sourcePolicy, TextureMapKind kind, int targetDimension)
            => Xubc7TextureCacheKey.GetOptimizedKey(hash, sourcePolicy, kind, targetDimension);
    }
}
