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

            var candidate = FindCanonicalDownscaleCandidate(hash, sourcePath);
            if (CachePathUtils.LocalPathComparer.Equals(candidate, sourcePath))
                return sourcePath;

            var (_, kind) = SelectTextureMap(gamePaths, sourcePath);
            return ResolveDownscaleCandidate(hash, sourcePath, candidate, kind);
        }

        internal (string GamePath, TextureMapKind MapKind) SelectTextureMap(IReadOnlyList<string> paths, string sourcePath)
        {
            if (paths.Count == 0)
                return (string.Empty, TextureMapKind.Unknown);

            var lookup = _textureMetadataHelper.ForTexture(sourcePath);
            var kind = lookup.DetermineMapKind(paths[0]);
            for (int i = 1; i < paths.Count; i++)
                if (kind == TextureMapKind.Unknown || lookup.DetermineMapKind(paths[i]) != kind)
                    return (sourcePath, TextureMapKind.Unknown);

            return (paths[0], kind);
        }

        internal string GetPreferredPath(string hash, string sourcePath, TextureMapKind kind, bool allowDownscale)
            => allowDownscale
                ? ResolveDownscaleCandidate(hash, sourcePath, FindCanonicalDownscaleCandidate(hash, sourcePath), kind)
                : sourcePath;

        private string? FindCanonicalDownscaleCandidate(string hash, string sourcePath)
            => TextureDerivedCacheService.IsXubc7Path(sourcePath, _configService.Current.CacheFolder)
                ? null : GetPreferredPath(hash, sourcePath);

        private string ResolveDownscaleCandidate(string hash, string sourcePath, string? candidate, TextureMapKind kind)
        {
            Xubc7DownscaleOutput? output = null;
            if (candidate is null)
            {
                if (kind == TextureMapKind.Unknown || CaptureManagedXubc7DownscaleOutput(hash, sourcePath, kind) is not { } variant)
                    return sourcePath;
                output = variant;
                candidate = _downscaledPaths.GetPreferredPath(variant.CacheKey, sourcePath,
                    () => Path.Combine(GetCacheRoot(), FolderName, variant.CacheKey + ".tex"));
            }

            return CachePathUtils.LocalPathComparer.Equals(candidate, sourcePath)
                || !IsCurrentDownscaledTexture(sourcePath, candidate, kind, capturedOutput: output)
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
            if (capturedOutput is { SourcePolicy.PreserveFormat: true } preserved)
            {
                int firstMip = SelectAuthoredMip(preserved, source);
                return firstMip > 0 && source.Format == output.Format && output.MipLevels == source.MipLevels - firstMip
                    && output.Width == Math.Max(1, source.Width >> firstMip) && output.Height == Math.Max(1, source.Height >> firstMip);
            }
            if (mapKind == TextureMapKind.Index && source.Format != TexFile.TextureFormat.BC7 && output.Format == TexFile.TextureFormat.BC7)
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
                    (width, height) = TextureMipSelection.CalculateTargetSize(width, height, maxDimension);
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
            => TextureDerivedCacheService.IsXubc7Path(sourcePath, _configService.Current.CacheFolder)
                ? CaptureManagedXubc7DownscaleOutput(hash, sourcePath, kind) : null;

        private Xubc7DownscaleOutput? CaptureManagedXubc7DownscaleOutput(string hash, string sourcePath, TextureMapKind kind)
        {
            if (!Xubc7TextureCacheKey.TryParseConvertedFileName(hash, Path.GetFileName(sourcePath.AsSpan()), out var sourcePolicy))
                return null;

            PlayerPerformanceConfig config = _playerPerformanceConfigService.Current;
            int maxDimension = TextureOptimizationDefaults.ResolveMaxDimension(config.TextureDownscaleMaxDimension);
            bool enabled = config.EnableTextureDownscale;
            bool uncompressedOnly = config.OnlyDownscaleUncompressedTextures;
            string cacheKey = Xubc7DownscaleOutput.GetCacheKey(hash, sourcePolicy, kind, enabled && !uncompressedOnly ? maxDimension : 0);
            return new Xubc7DownscaleOutput(cacheKey, sourcePolicy, kind, enabled, uncompressedOnly, maxDimension);
        }

        private static int SelectAuthoredMip(in Xubc7DownscaleOutput output, in TexHeaderInfo header)
            => output.EnableDownscale && (!output.UncompressedOnly || !IsBlockCompressedFormat(header.Format))
                ? Xubc7TextureDecodePipeline.SelectFirstMip(header.Width, header.Height, header.MipLevels, output.MaxDimension)
                : 0;

        internal static IEnumerable<string> EnumerateDownscaledCachePaths(string cacheFolder, string hash)
            => ManagedAssetPathUtils.EnumerateTextureCachePaths(Path.Combine(cacheFolder, FolderName),
                FileCacheKey.NormalizeHash(hash), Xubc7TextureCacheKey.GetOptimizedVariantPrefix(hash));

        internal Func<IReadOnlyList<string>, Xubc7TextureOutputPolicy?> CaptureXubc7OutputPolicy(bool allowDownscale = true)
        {
            var settings = Xubc7TextureOutputSettings.Capture(_playerPerformanceConfigService.Current, allowDownscale);
            Func<string, TextureMapKind> determineMapKind = _textureMetadataHelper.DetermineMapKind;
            return paths => settings.Resolve(paths, determineMapKind);
        }
    }

    internal readonly record struct Xubc7DownscaleOutput(
        string CacheKey, Xubc7TextureOutputPolicy SourcePolicy, TextureMapKind MapKind,
        bool EnableDownscale, bool UncompressedOnly, int MaxDimension)
    {
        internal static string GetCacheKey(string hash, Xubc7TextureOutputPolicy sourcePolicy, TextureMapKind kind, int targetDimension)
            => Xubc7TextureCacheKey.GetOptimizedKey(hash, sourcePolicy, kind, targetDimension);
    }
}
