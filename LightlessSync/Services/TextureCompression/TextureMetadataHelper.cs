using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;
using Penumbra.GameData.Files.Materials;
using System.Collections.Immutable;
using MaterialCandidate = LightlessSync.Services.TextureCompression.TextureMaterialLookupService.MaterialCandidate;
using MaterialMapEntry = LightlessSync.Services.TextureCompression.TextureMaterialLookupService.MaterialMapEntry;

namespace LightlessSync.Services.TextureCompression;

// ima lie, this isn't garbage

public sealed class TextureMetadataHelper
{
    private readonly LightlessConfigService _configService;
    private readonly TextureMaterialLookupService _materialLookup;

    private static readonly Dictionary<TextureCompressionTarget, (string Title, string Description)> RecommendationCatalog = new()
    {
        [TextureCompressionTarget.BC1] = (
            "BC1 (Simple Compression for Opaque RGB)",
            "This offers a 8:1 compression ratio and is quick with acceptable quality, but only supports RGB, without Alpha.\n\nCan be used for diffuse maps and equipment textures to save extra space."),
        [TextureCompressionTarget.BC3] = (
            "BC3 (Simple Compression for RGBA)",
            "This offers a 4:1 compression ratio and is quick with acceptable quality, and fully supports RGBA.\n\nGeneric format that can be used for most textures."),
        [TextureCompressionTarget.BC4] = (
            "BC4 (Simple Compression for Opaque Grayscale)",
            "This offers a 8:1 compression ratio and has almost indistinguishable quality, but only supports Grayscale, without Alpha.\n\nCan be used for face paints and legacy marks."),
        [TextureCompressionTarget.BC5] = (
            "BC5 (Simple Compression for Opaque RG)",
            "This offers a 4:1 compression ratio and has almost indistinguishable quality, but only supports RG, without B or Alpha.\n\nRecommended for index maps, unrecommended for normal maps."),
        [TextureCompressionTarget.BC7] = (
            "BC7 (Complex Compression for RGBA)",
            "This offers a 4:1 compression ratio and has almost indistinguishable quality, but may take a while.\n\nGeneric format that can be used for most textures.")
    };

    private static readonly (TextureUsageCategory Category, string Token)[] CategoryTokens =
    {
        (TextureUsageCategory.UI, "/ui/"),
        (TextureUsageCategory.UI, "/uld/"),
        (TextureUsageCategory.UI, "/icon/"),

        (TextureUsageCategory.VisualEffect, "/vfx/"),

        (TextureUsageCategory.Customization, "/chara/human/"),
        (TextureUsageCategory.Customization, "/chara/common/"),
        (TextureUsageCategory.Customization, "/chara/bibo"),

        (TextureUsageCategory.Weapon, "/chara/weapon/"),

        (TextureUsageCategory.Accessory, "/chara/accessory/"),

        (TextureUsageCategory.Gear, "/chara/equipment/"),

        (TextureUsageCategory.Monster, "/chara/monster/"),
        (TextureUsageCategory.Monster, "/chara/demihuman/"),

        (TextureUsageCategory.MountOrMinion, "/chara/mount/"),
        (TextureUsageCategory.MountOrMinion, "/chara/battlepet/"),

        (TextureUsageCategory.Companion, "/chara/companion/"),

        (TextureUsageCategory.Housing, "/hou/"),
        (TextureUsageCategory.Housing, "/housing/"),
        (TextureUsageCategory.Housing, "/bg/"),
        (TextureUsageCategory.Housing, "/bgcommon/")
    };

    private static readonly (TextureUsageCategory Category, string SlotToken, string SlotName)[] SlotTokens =
    {
        (TextureUsageCategory.Gear, "_met", "Head"),    

        (TextureUsageCategory.Gear, "_top", "Body"),

        (TextureUsageCategory.Gear, "_glv", "Hands"),

        (TextureUsageCategory.Gear, "_dwn", "Legs"),

        (TextureUsageCategory.Gear, "_sho", "Feet"),

        (TextureUsageCategory.Accessory, "_ear", "Ears"),

        (TextureUsageCategory.Accessory, "_nek", "Neck"),

        (TextureUsageCategory.Accessory, "_wrs", "Wrists"),

        (TextureUsageCategory.Accessory, "_rir", "Ring"),

        (TextureUsageCategory.Weapon, "_w", "Weapon"), // sussy
        (TextureUsageCategory.Weapon, "weapon", "Weapon"),
    };

    private const string TextureSegment = "/texture/";
    private const string MaterialSegment = "/material/";

    public TextureMetadataHelper(
        LightlessConfigService configService,
        TextureMaterialLookupService materialLookup)
    {
        _configService = configService;
        _materialLookup = materialLookup;
    }

    public static bool TryGetRecommendationInfo(TextureCompressionTarget target, out (string Title, string Description) info)
        => RecommendationCatalog.TryGetValue(target, out info);

    public static TextureUsageCategory DetermineCategory(string? gamePath)
        => ClassifyCategory(Normalize(gamePath));

    public static string DetermineSlot(TextureUsageCategory category, string? gamePath)
        => ClassifySlot(category, Normalize(gamePath));

    internal static (TextureUsageCategory Category, string Slot) DetermineCategoryAndSlot(string? path)
    {
        var normalized = Normalize(path);
        var category = ClassifyCategory(normalized);
        return (category, ClassifySlot(category, normalized));
    }

    private static TextureUsageCategory ClassifyCategory(string normalized)
    {
        if (normalized.Length == 0)
            return TextureUsageCategory.Unknown;

        if (normalized.Contains("bibo", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("skin", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("gen3", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("body", StringComparison.OrdinalIgnoreCase))
        {
            return TextureUsageCategory.Customization;
        }

        foreach (var (category, token) in CategoryTokens)
        {
            if (normalized.Contains(token, StringComparison.OrdinalIgnoreCase))
                return category;
        }

        Span<Range> segments = stackalloc Range[3];
        var path = normalized.AsSpan();
        if (path.Split(segments, '/', StringSplitOptions.RemoveEmptyEntries) >= 2
            && path[segments[0]].Equals("chara", StringComparison.OrdinalIgnoreCase))
        {
            return path[segments[1]] switch
            {
                "equipment" => TextureUsageCategory.Gear,
                "accessory" => TextureUsageCategory.Accessory,
                "weapon" => TextureUsageCategory.Weapon,
                "human" or "common" => TextureUsageCategory.Customization,
                "monster" or "demihuman" => TextureUsageCategory.Monster,
                "mount" or "battlepet" => TextureUsageCategory.MountOrMinion,
                "companion" => TextureUsageCategory.Companion,
                _ => TextureUsageCategory.Unknown
            };
        }

        return TextureUsageCategory.Unknown;
    }

    private static string ClassifySlot(TextureUsageCategory category, string normalized)
    {
        if (category == TextureUsageCategory.Customization)
            return GuessCustomizationSlot(normalized);

        foreach (var (candidateCategory, token, slot) in SlotTokens)
        {
            if (candidateCategory == category && normalized.Contains(token, StringComparison.Ordinal))
                return slot;
        }

        return category switch
        {
            TextureUsageCategory.Gear => "Gear",
            TextureUsageCategory.Accessory => "Accessory",
            TextureUsageCategory.Weapon => "Weapon",
            TextureUsageCategory.Monster => "Monster",
            TextureUsageCategory.MountOrMinion => "Mount / Minion",
            TextureUsageCategory.Companion => "Companion",
            TextureUsageCategory.VisualEffect => "VFX",
            TextureUsageCategory.Housing => "Housing",
            TextureUsageCategory.UI => "UI",
            _ => "General"
        };
    }

    public TextureMapKind DetermineMapKind(string path)
        => DetermineMapKind(path, null);

    public TextureMapKind DetermineMapKind(string? gamePath, string? localTexturePath)
    {
        var lookup = ForTexture(localTexturePath);
        return lookup.DetermineMapKind(gamePath);
    }

    internal TextureMapLookup ForTexture(string? localTexturePath)
        => new(this, localTexturePath);

    public IReadOnlyList<string> TrackStoredMaterial(string? gamePath, string? localMaterialPath)
        => _materialLookup.TrackStoredMaterial(gamePath, localMaterialPath);

    public static bool TryGetTexturePath(MtrlFile material, TextureMapKind kind, out string texturePath)
        => TextureMapKindResolver.TryGetTexturePath(material, kind, out texturePath);

    internal ref struct TextureMapLookup(TextureMetadataHelper metadata, string? localTexturePath)
    {
        // Take one snapshot of each local material while resolving aliases of this texture.
        private IList<LocalMaterial>? _localMaterials;
        private bool _canSearchLocalDirectory;

        internal TextureMapKind DetermineMapKind(string? gamePath)
        {
            var normalized = TextureMapKindResolver.NormalizeLookupPath(gamePath);
            if (normalized.Length != 0)
            {
                if (metadata._materialLookup.TryGetTrackedKind(normalized, out var kind))
                    return kind;

                var fileName = Path.GetFileName(normalized.AsSpan());
                if (metadata.TryDetermineFromGameMaterials(normalized, fileName, out kind)
                    || TryDetermineFromLocalMaterials(normalized, fileName, out kind))
                    return kind;
            }

            return TextureMapKindResolver.GuessFromFileName(gamePath ?? localTexturePath ?? string.Empty);
        }

        private bool TryDetermineFromLocalMaterials(string normalized, ReadOnlySpan<char> fileName, out TextureMapKind kind)
        {
            kind = TextureMapKind.Unknown;
            var materials = _localMaterials ??= metadata.GetNamedLocalMaterialCandidates(localTexturePath, out _canSearchLocalDirectory);
            int index = 0;
            while (true)
            {
                for (; index < materials.Count; ++index)
                {
                    var material = materials[index];
                    if (material.Entries.IsDefault)
                    {
                        material = material with { Entries = metadata._materialLookup.GetMaterialMap(material.Candidate) };
                        materials[index] = material;
                    }

                    if (TextureMaterialLookupService.TryInferKind(material.Entries, normalized, fileName, out kind))
                        return true;
                }

                if (!_canSearchLocalDirectory)
                    return false;

                _canSearchLocalDirectory = false;
                if (Path.GetDirectoryName(localTexturePath) is not { Length: > 0 } directory)
                    return false;

                foreach (var candidate in metadata._materialLookup.GetDirectoryMaterialCandidates(directory))
                    materials.Add(new(candidate));
            }
        }
    }

    private bool TryDetermineFromGameMaterials(string gamePath, ReadOnlySpan<char> fileName, out TextureMapKind kind)
    {
        kind = TextureMapKind.Unknown;
        if (!TryGetMaterialPathParts(gamePath, out var directory, out var baseName))
            return false;

        if (_materialLookup.TryInferKind(MaterialCandidate.Game(GetMaterialPath(directory, baseName)), gamePath, fileName, out kind))
            return true;

        var trimmed = GetTrimmedVariantName(baseName);
        return !trimmed.IsEmpty
            && _materialLookup.TryInferKind(MaterialCandidate.Game(GetMaterialPath(directory, trimmed)), gamePath, fileName, out kind);
    }

    private readonly record struct LocalMaterial(MaterialCandidate Candidate, ImmutableArray<MaterialMapEntry> Entries = default);

    private IList<LocalMaterial> GetNamedLocalMaterialCandidates(string? localTexturePath, out bool canSearchLocalDirectory)
    {
        canSearchLocalDirectory = !string.IsNullOrEmpty(localTexturePath)
            && !CachePathUtils.IsCacheManagedPath(localTexturePath, _configService.Current.CacheFolder);
        if (!canSearchLocalDirectory)
            return Array.Empty<LocalMaterial>();

        List<LocalMaterial> candidates = [];
        if (TryGetMaterialPathParts(localTexturePath, out var materialDirectory, out var baseName))
        {
            var localDirectory = materialDirectory.Replace('/', Path.DirectorySeparatorChar);
            candidates.Add(new(MaterialCandidate.Local(GetMaterialPath(localDirectory, baseName))));

            var trimmed = GetTrimmedVariantName(baseName);
            if (!trimmed.IsEmpty)
                candidates.Add(new(MaterialCandidate.Local(GetMaterialPath(localDirectory, trimmed))));
        }

        return candidates;
    }

    private static bool TryGetMaterialPathParts(string? texturePath, out string materialDirectory, out ReadOnlySpan<char> textureName)
    {
        materialDirectory = string.Empty;
        textureName = default;

        if (string.IsNullOrWhiteSpace(texturePath))
            return false;

        var normalized = texturePath.Replace('\\', '/');
        var textureIndex = normalized.IndexOf(TextureSegment, StringComparison.OrdinalIgnoreCase);
        if (textureIndex < 0)
            return false;

        var suffix = normalized[(textureIndex + TextureSegment.Length)..];
        textureName = Path.GetFileNameWithoutExtension(suffix.AsSpan());
        if (textureName.IsEmpty)
            return false;

        var prefix = normalized.AsSpan(0, textureIndex);
        var folder = (Path.GetDirectoryName(suffix)?.Replace('\\', '/')).AsSpan().TrimEnd('/');
        materialDirectory = folder.IsEmpty ? string.Concat(prefix, MaterialSegment)
            : string.Concat(prefix, MaterialSegment, folder, "/");
        return true;
    }

    private static string GetMaterialPath(ReadOnlySpan<char> directory, ReadOnlySpan<char> textureName)
        => string.Concat(directory, "mt_", textureName, ".mtrl");

    private static ReadOnlySpan<char> GetTrimmedVariantName(ReadOnlySpan<char> textureName)
    {
        if (textureName.IsEmpty || textureName[0] != 'v')
            return default;

        var index = textureName.IndexOf('_');
        return index > 0 ? textureName[(index + 1)..] : default;
    }

    private static readonly (string Token, TextureCompressionTarget Target)[] FormatTargetTokens =
    {
        ("BC1", TextureCompressionTarget.BC1),
        ("DXT1", TextureCompressionTarget.BC1),
        ("BC3", TextureCompressionTarget.BC3),
        ("DXT3", TextureCompressionTarget.BC3),
        ("DXT5", TextureCompressionTarget.BC3),
        ("BC4", TextureCompressionTarget.BC4),
        ("ATI1", TextureCompressionTarget.BC4),
        ("BC5", TextureCompressionTarget.BC5),
        ("ATI2", TextureCompressionTarget.BC5),
        ("3DC", TextureCompressionTarget.BC5),
        ("BC7", TextureCompressionTarget.BC7),
        ("BPTC", TextureCompressionTarget.BC7)
    };

    public static bool TryMapFormatToTarget(string? format, out TextureCompressionTarget target)
    {
        var normalized = (format ?? string.Empty).ToUpperInvariant();
        foreach (var (token, mappedTarget) in FormatTargetTokens)
        {
            if (normalized.Contains(token, StringComparison.Ordinal))
            {
                target = mappedTarget;
                return true;
            }
        }

        target = TextureCompressionTarget.BC7;
        return false;
    }

    public static (TextureCompressionTarget Target, string Reason)? GetSuggestedTarget(
        string? format,
        TextureMapKind mapKind,
        string? texturePath = null)
        => GetSuggestedTarget(format, mapKind, texturePath, out _);

    internal static (TextureCompressionTarget Target, string Reason)? GetSuggestedTarget(
        string? format, TextureMapKind mapKind, string? texturePath, out TextureCompressionTarget? current)
    {
        current = TryMapFormatToTarget(format, out var mapped) ? mapped : null;

        var prefersBc4 = mapKind != TextureMapKind.Unknown && IsFacePaintOrMarkTexture(texturePath);

        var suggestion = mapKind switch
        {
            TextureMapKind.Index => TextureCompressionTarget.BC5,
            TextureMapKind.Specular => TextureCompressionTarget.BC3,
            _ => TextureCompressionTarget.BC7
        };

        if (prefersBc4)
        {
            suggestion = TextureCompressionTarget.BC4;
        }
        else if (mapKind == TextureMapKind.Diffuse && current is null && !HasAlphaHint(format))
            suggestion = TextureCompressionTarget.BC1;

        if (current == suggestion)
            return null;

        return (suggestion, RecommendationCatalog.TryGetValue(suggestion, out var info)
            ? info.Description
            : "Suggested to balance visual quality and file size.");
    }

    private static string GuessCustomizationSlot(string normalized)
    {
        var fileName = Path.GetFileName(normalized.AsSpan());
        if (fileName.StartsWith("bibo", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("gen3", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("skin", StringComparison.OrdinalIgnoreCase))
            return "Skin";

        if (normalized.Contains("hair", StringComparison.OrdinalIgnoreCase))
            return "Hair";
        if (normalized.Contains("face", StringComparison.OrdinalIgnoreCase))
            return "Face";
        if (normalized.Contains("tail", StringComparison.OrdinalIgnoreCase))
            return "Tail";
        if (normalized.Contains("zear", StringComparison.OrdinalIgnoreCase))
            return "Ear";
        if (normalized.Contains("eye", StringComparison.OrdinalIgnoreCase))
            return "Eye";
        if (normalized.Contains("body", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("skin", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("bibo", StringComparison.OrdinalIgnoreCase))
            return "Skin";
        if (IsFacePaintPath(normalized))
            return "Face Paint";
        if (IsLegacyMarkPath(normalized))
            return "Legacy Mark";
        if (normalized.Contains("decal_equip", StringComparison.OrdinalIgnoreCase))
            return "Equipment Decal";

        return "Customization";
    }

    private static bool IsFacePaintOrMarkTexture(string? texturePath)
    {
        var normalized = Normalize(texturePath);
        return IsFacePaintPath(normalized) || IsLegacyMarkPath(normalized);
    }

    private static bool IsFacePaintPath(string? normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath))
            return false;

        return normalizedPath.Contains("decal_face", StringComparison.Ordinal)
            || normalizedPath.Contains("facepaint", StringComparison.Ordinal)
            || normalizedPath.Contains("_decal_", StringComparison.Ordinal);
    }

    private static bool IsLegacyMarkPath(string? normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath))
            return false;

        return normalizedPath.Contains("transparent", StringComparison.Ordinal)
            || normalizedPath.Contains("transparent.tex", StringComparison.Ordinal);
    }

    private static bool HasAlphaHint(string? format)
    {
        if (string.IsNullOrEmpty(format))
            return false;

        var normalized = format.ToUpperInvariant();
        return normalized.Contains("A8", StringComparison.Ordinal)
            || normalized.Contains("A1", StringComparison.Ordinal)
            || normalized.Contains("A4", StringComparison.Ordinal)
            || normalized.Contains("A16", StringComparison.Ordinal)
            || normalized.Contains("A32", StringComparison.Ordinal)
            || normalized.Contains("ARGB", StringComparison.Ordinal)
            || normalized.Contains("RGBA", StringComparison.Ordinal)
            || normalized.Contains("BGRA", StringComparison.Ordinal)
            || normalized.Contains("DXT3", StringComparison.Ordinal)
            || normalized.Contains("DXT5", StringComparison.Ordinal)
            || normalized.Contains("BC2", StringComparison.Ordinal)
            || normalized.Contains("BC3", StringComparison.Ordinal)
            || normalized.Contains("BC7", StringComparison.Ordinal);
    }

    private static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        return path.Replace('\\', '/').ToLowerInvariant();
    }

}
