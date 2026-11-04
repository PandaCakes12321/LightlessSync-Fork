using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace LightlessSync.Services.Animation;

internal static class AnimationTargetUtility
{
    private const int CharacterUtilityResourceHandlesOffset = 0x8;
    private const int FaceEstResourceIndex = 72;
    private const int EstControlEntrySize = 4;
    private const int EstSkeletonEntrySize = 2;
    private static readonly Regex FamilyCodeRegex = new(@"(?<![a-z0-9])([cdmw]\d{4})(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BaseSkeletonRegex = new(@"\bskl_[cdmw]\d{4}b\d{4}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FaceSkeletonRegex = new(@"\bskl_[cdmw]\d{4}f\d{4}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryGetPrimaryFamilyCode(string? glamourerStateBase64, out string familyCode)
    {
        familyCode = string.Empty;

        if (!TryParseGlamourerState(glamourerStateBase64, out var root))
            return false;

        var customize = root["Customize"] as JObject;
        if (customize == null)
            return false;

        if (!TryReadCustomizeValue(customize, nameof(CustomizeIndex.Race), (byte)0, out byte raceValue)
            || !TryReadCustomizeValue(customize, nameof(CustomizeIndex.Clan), (byte)0, out byte clanValue)
            || !TryReadCustomizeValue(customize, nameof(CustomizeIndex.Gender), (byte)0, out byte genderValue))
            return false;

        var race = (Race)raceValue;
        var clan = (SubRace)clanValue;
        var gender = (Gender)(genderValue + 1);

        var modelRace = ToModelRace(race, clan);
        if (modelRace == ModelRace.Unknown || gender == Gender.Unknown)
            return false;

        familyCode = "c" + Names.CombinedRace(gender, modelRace).ToRaceCode();
        return true;
    }

    internal static bool TryGetFaceCustomizeValue(string? glamourerStateBase64, out int faceValue)
    {
        faceValue = 0;
        return TryParseGlamourerState(glamourerStateBase64, out var root)
            && root["Customize"] is JObject customize
            && TryReadCustomizeValue(customize, nameof(CustomizeIndex.Face), -1, out faceValue)
            && faceValue > 0;
    }

    public static bool TryGetPrimaryFaceTargetSkeletonGamePath(string familyCode, int faceValue, out string gamePath)
    {
        gamePath = string.Empty;
        if (!familyCode.StartsWith("c", StringComparison.OrdinalIgnoreCase)
            || !TryResolveHumanFaceSkeletonSetId(familyCode, faceValue, out var faceSkeletonSetId))
            return false;

        gamePath = faceSkeletonSetId <= 1
            ? BuildVanillaSkeletonGamePath(familyCode)
            : BuildHumanFaceSkeletonGamePath(familyCode, faceSkeletonSetId);
        return !string.IsNullOrWhiteSpace(gamePath);
    }

    public static string BuildVanillaSkeletonGamePath(string familyCode)
    {
        if (string.IsNullOrWhiteSpace(familyCode) || familyCode.Length != 5)
            return string.Empty;

        var normalized = familyCode.Trim().ToLowerInvariant();
        return normalized[0] switch
        {
            'c' => $"chara/human/{normalized}/skeleton/base/b0001/skl_{normalized}b0001.sklb",
            'd' => $"chara/demihuman/{normalized}/skeleton/base/b0001/skl_{normalized}b0001.sklb",
            'm' => $"chara/monster/{normalized}/skeleton/base/b0001/skl_{normalized}b0001.sklb",
            'w' => $"chara/weapon/{normalized}/skeleton/base/b0001/skl_{normalized}b0001.sklb",
            _ => string.Empty,
        };
    }

    public static string BuildHumanFaceSkeletonGamePath(string familyCode, int faceSlot)
    {
        if (string.IsNullOrWhiteSpace(familyCode)
            || familyCode.Length != 5
            || !familyCode.StartsWith("c", StringComparison.OrdinalIgnoreCase)
            || faceSlot <= 0)
        {
            return string.Empty;
        }

        var normalized = familyCode.Trim().ToLowerInvariant();
        return $"chara/human/{normalized}/skeleton/face/f{faceSlot:0000}/skl_{normalized}f{faceSlot:0000}.sklb";
    }

    public static bool IsBaseSkeletonGamePath(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return false;

        var normalized = gamePath.Replace('\\', '/').Trim().TrimStart('/');
        return normalized.Contains("/skeleton/base/", StringComparison.OrdinalIgnoreCase)
            && normalized.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsFaceSkeletonGamePath(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return false;

        var normalized = gamePath.Replace('\\', '/').Trim().TrimStart('/');
        return normalized.Contains("/skeleton/face/", StringComparison.OrdinalIgnoreCase)
            && normalized.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? GetPapTargetSkeletonKind(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return null;

        var normalized = gamePath.Replace('\\', '/').Trim().TrimStart('/');
        int animationIndex = normalized.IndexOf("/animation/", StringComparison.OrdinalIgnoreCase);
        if (animationIndex < 0)
            return null;

        var segment = normalized.AsSpan(animationIndex + "/animation/".Length);
        if (segment.Length < 6 || segment[5] != '/'
            || !char.IsAsciiDigit(segment[1]) || !char.IsAsciiDigit(segment[2])
            || !char.IsAsciiDigit(segment[3]) || !char.IsAsciiDigit(segment[4]))
            return null;

        return char.ToLowerInvariant(segment[0]) switch
        {
            'a' => "base",
            'f' => "face",
            _ => null,
        };
    }

    internal static bool IsSkeletonGamePathKind(string? gamePath, string kind)
        => kind switch
        {
            "base" => IsBaseSkeletonGamePath(gamePath),
            "face" => IsFaceSkeletonGamePath(gamePath),
            _ => false,
        };

    internal static bool IsSkeletonKind(SkeletonDefinition definition, string kind)
        => kind switch
        {
            "base" => definition.AnimationTargets is { } targets
                ? (targets & AnimationSkeletonTarget.Body) != 0
                : IsBaseSkeletonName(definition.GamePath ?? definition.RawName),
            "face" => definition.AnimationTargets is { } targets
                ? (targets & AnimationSkeletonTarget.Face) != 0
                : IsFaceSkeletonName(definition.GamePath ?? definition.RawName),
            _ => false,
        };

    public static bool IsBaseSkeletonName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        var normalized = rawName.Replace('\\', '/').Trim().TrimStart('/');
        return IsBaseSkeletonGamePath(normalized)
            || BaseSkeletonRegex.IsMatch(normalized);
    }

    public static bool IsFaceSkeletonName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        var normalized = rawName.Replace('\\', '/').Trim().TrimStart('/');
        return IsFaceSkeletonGamePath(normalized)
            || FaceSkeletonRegex.IsMatch(normalized);
    }

    public static bool PathContainsFamilyCode(string? gamePath, string familyCode)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(familyCode))
            return false;

        foreach (Match match in FamilyCodeRegex.Matches(gamePath))
        {
            if (string.Equals(match.Groups[1].Value, familyCode, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static IEnumerable<string> CollectFamilyCodes(IEnumerable<string> gamePaths)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (var gamePath in gamePaths)
        {
            if (string.IsNullOrWhiteSpace(gamePath))
                continue;

            foreach (Match match in FamilyCodeRegex.Matches(gamePath))
                result.Add(match.Groups[1].Value.ToLowerInvariant());
        }

        return result;
    }

    private static ModelRace ToModelRace(Race race, SubRace clan)
        => clan switch
        {
            SubRace.Midlander => ModelRace.Midlander,
            SubRace.Highlander => ModelRace.Highlander,
            _ => race switch
            {
                Race.Elezen => ModelRace.Elezen,
                Race.Lalafell => ModelRace.Lalafell,
                Race.Miqote => ModelRace.Miqote,
                Race.Roegadyn => ModelRace.Roegadyn,
                Race.AuRa => ModelRace.AuRa,
                Race.Hrothgar => ModelRace.Hrothgar,
                Race.Viera => ModelRace.Viera,
                _ => ModelRace.Unknown,
            },
        };

    private static bool TryReadCustomizeValue<T>(JObject customize, string name, T defaultValue, out T value)
        where T : struct
    {
        value = defaultValue;
        JToken? field = customize[name];
        if (field is null)
            return true;
        if (field is not JObject entry)
            return false;
        JToken? token = entry["Value"];
        if (token is null)
            return true;

        try
        {
            value = token.ToObject<T>();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidCastException or FormatException
            or OverflowException or Newtonsoft.Json.JsonException)
        {
            return false;
        }
    }

    private static bool TryParseGlamourerState(string? glamourerStateBase64, out JObject root)
    {
        root = null!;

        if (string.IsNullOrWhiteSpace(glamourerStateBase64))
            return false;

        try
        {
            var bytes = Convert.FromBase64String(glamourerStateBase64);
            if (bytes.Length == 0)
                return false;

            string json;
            if (bytes[0] == (byte)'{')
            {
                json = Encoding.UTF8.GetString(bytes);
            }
            else
            {
                using var compressed = new MemoryStream(bytes, 1, bytes.Length - 1, writable: false);
                using var zip = new GZipStream(compressed, CompressionMode.Decompress);
                using var result = new MemoryStream();
                zip.CopyTo(result);
                json = Encoding.UTF8.GetString(result.GetBuffer().AsSpan(0, (int)result.Length));
            }

            root = JObject.Parse(json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseHumanRaceSexId(string familyCode, out ushort raceSexId)
    {
        raceSexId = 0;

        if (string.IsNullOrWhiteSpace(familyCode)
            || familyCode.Length != 5
            || !familyCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ushort.TryParse(familyCode.AsSpan(1), out raceSexId) && raceSexId > 0;
    }

    private static unsafe bool TryResolveHumanFaceSkeletonSetId(string familyCode, int facePrimaryId, out int faceSkeletonSetId)
    {
        faceSkeletonSetId = 0;

        if (facePrimaryId <= 0
            || facePrimaryId > ushort.MaxValue
            || !TryParseHumanRaceSexId(familyCode, out var raceSexId))
        {
            return false;
        }

        var characterUtility = CharacterUtility.Instance();
        if (characterUtility == null)
            return false;

        var resourceHandles = (ResourceHandle**)((byte*)characterUtility + CharacterUtilityResourceHandlesOffset);
        var faceEstResource = resourceHandles[FaceEstResourceIndex];
        if (faceEstResource == null)
            return false;

        ReadOnlySpan<byte> estData;
        try
        {
            estData = faceEstResource->GetDataSpan();
        }
        catch
        {
            return false;
        }

        return TryReadFaceSkeletonSetId(estData, raceSexId, (ushort)facePrimaryId, out faceSkeletonSetId);
    }

    internal static bool TryReadFaceSkeletonSetId(ReadOnlySpan<byte> estData, ushort raceSexId,
        ushort faceSetId, out int faceSkeletonSetId)
    {
        faceSkeletonSetId = 0;
        if (raceSexId == 0 || faceSetId == 0 || estData.Length < sizeof(int))
            return false;

        var entryCount = BinaryPrimitives.ReadInt32LittleEndian(estData);
        if (entryCount < 0 || sizeof(int) + (long)entryCount * (EstControlEntrySize + EstSkeletonEntrySize) > estData.Length)
            return false;

        var skeletonTableOffset = sizeof(int) + entryCount * EstControlEntrySize;
        for (var i = 0; i < entryCount; i++)
        {
            var controlOffset = sizeof(int) + i * EstControlEntrySize;
            var setId = BinaryPrimitives.ReadUInt16LittleEndian(estData.Slice(controlOffset, sizeof(ushort)));
            var entryRaceSexId = BinaryPrimitives.ReadUInt16LittleEndian(estData.Slice(controlOffset + sizeof(ushort), sizeof(ushort)));
            if (entryRaceSexId != raceSexId || setId != faceSetId)
                continue;

            var skeletonOffset = skeletonTableOffset + i * EstSkeletonEntrySize;
            faceSkeletonSetId = BinaryPrimitives.ReadUInt16LittleEndian(estData.Slice(skeletonOffset, sizeof(ushort)));
            return true;
        }

        return true;
    }
}
