using System.Collections.Frozen;
using OtterTex;
using Penumbra.Api.Enums;

namespace LightlessSync.Services.TextureCompression;

internal static class TextureCompressionCapabilities
{
    private const int BlockSize = 4;

    private static readonly FrozenDictionary<TextureCompressionTarget, (TextureType Tex, TextureType Dds)> Targets =
        new Dictionary<TextureCompressionTarget, (TextureType, TextureType)>
        {
            [TextureCompressionTarget.BC1] = (TextureType.Bc1Tex, TextureType.Bc1Dds),
            [TextureCompressionTarget.BC3] = (TextureType.Bc3Tex, TextureType.Bc3Dds),
            [TextureCompressionTarget.BC4] = (TextureType.Bc4Tex, TextureType.Bc4Dds),
            [TextureCompressionTarget.BC5] = (TextureType.Bc5Tex, TextureType.Bc5Dds),
            [TextureCompressionTarget.BC7] = (TextureType.Bc7Tex, TextureType.Bc7Dds),
        }.ToFrozenDictionary();

    public static IReadOnlyList<TextureCompressionTarget> SelectableTargets { get; } = Targets.Keys.Order().ToArray();

    public static TextureCompressionTarget DefaultTarget => TextureCompressionTarget.BC7;

    public static bool IsSelectable(TextureCompressionTarget target) => Targets.ContainsKey(target);

    public static bool IsSingleTexture2D(in TexMeta meta)
        => meta.Dimension == TexDimension.Tex2D
            && !meta.IsCubeMap
            && meta.ArraySize == 1
            && meta.Depth <= 1;

    public static bool SupportsBlockCompressedDimensions(int width, int height)
        => width > 0
            && height > 0
            && width % BlockSize == 0
            && height % BlockSize == 0;

    public static TextureCompressionTarget Normalize(TextureCompressionTarget? desired)
    {
        if (desired.HasValue && IsSelectable(desired.Value))
        {
            return desired.Value;
        }

        return DefaultTarget;
    }

    public static bool TryGetPenumbraTarget(TextureCompressionTarget target, string? outputPath, out TextureType textureType)
    {
        if (!Targets.TryGetValue(target, out var formats))
        {
            textureType = default;
            return false;
        }

        textureType = Path.GetExtension(outputPath.AsSpan()).Equals(".dds", StringComparison.OrdinalIgnoreCase)
            ? formats.Dds : formats.Tex;
        return true;
    }
}
