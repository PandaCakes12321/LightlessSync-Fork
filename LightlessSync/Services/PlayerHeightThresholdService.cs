using Dalamud.Plugin.Services;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using Microsoft.Extensions.Logging;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.Services;

public sealed class PlayerHeightThresholdService
{
    private const string CmpPath = "chara/xls/charamake/human.cmp";
    private const string CustomizePlusRootBoneName = "n_root";
    private const int HeightMeasurementCacheLimit = 2048;
    private const int MaxDecodedGlamourerBytes = 1 * 1024 * 1024;
    private const int MaxEncodedGlamourerChars = (MaxDecodedGlamourerBytes + 2) / 3 * 4;
    private const int MaxDecodedCustomizePlusBytes = 1 * 1024 * 1024;
    private const int MaxEncodedCustomizePlusChars = (MaxDecodedCustomizePlusBytes + 2) / 3 * 4;
    private const int MaxDecodedManipulationBytes = 4 * 1024 * 1024;
    private const int MaxEncodedManipulationChars = (MaxDecodedManipulationBytes + 2) / 3 * 4;
    private const int MaxHeightSlider = 100;
    private const int DefaultCustomizeBodyType = 1;
    private const int GzipProbeBytes = 32;
    private const int RspMetaHeaderSize = 9;
    private const int RspMetaRecordSize = 6;

    private readonly ILogger<PlayerHeightThresholdService> _logger;
    private readonly IDataManager _gameData;
    private readonly PlayerHeightCalculationService _heightCalculationService;
    private readonly Lazy<IReadOnlyDictionary<HeightBoundsKey, RspHeightBounds>> _defaultBounds;
    private readonly ConcurrentDictionary<string, PlayerHeightMeasurement> _heightMeasurementsByInputFingerprint = new(StringComparer.Ordinal);

    public PlayerHeightThresholdService(
        ILogger<PlayerHeightThresholdService> logger,
        IDataManager gameData,
        PlayerHeightCalculationService heightCalculationService)
    {
        _logger = logger;
        _gameData = gameData;
        _heightCalculationService = heightCalculationService;
        _defaultBounds = new Lazy<IReadOnlyDictionary<HeightBoundsKey, RspHeightBounds>>(LoadDefaultBounds);
    }

    internal async Task<PlayerHeightThresholdResult> EvaluateAsync(
        PlayerHeightInput input,
        int thresholdPercent,
        bool useFixedHeightThreshold,
        int fixedHeightThresholdCentimeters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var inputFingerprint = CreateInputFingerprint(input);

        if (!TryResolveHeightMeasurement(input, inputFingerprint, out var height, out var unavailableReason))
        {
            return PlayerHeightThresholdResult.Unavailable(inputFingerprint, unavailableReason);
        }

        thresholdPercent = Math.Max(100, thresholdPercent);
        fixedHeightThresholdCentimeters = Math.Max(1, fixedHeightThresholdCentimeters);

        float? actualCentimeters = null;
        if (useFixedHeightThreshold)
        {
            actualCentimeters = await CalculateHeightCentimetersAsync(
                height.Customize,
                height.VanillaMaxRsp,
                height.EffectiveRsp,
                cancellationToken).ConfigureAwait(false);
            if (actualCentimeters is null)
            {
                return PlayerHeightThresholdResult.Unavailable(
                    inputFingerprint,
                    PlayerHeightUnavailableReason.PhysicalHeightCalculationUnavailable);
            }
        }

        var evaluation = new PlayerHeightThresholdEvaluation(
            height.EffectiveRsp,
            height.VanillaMaxRsp,
            height.CustomizePlusRootHeightScale,
            height.VanillaMaxRsp * thresholdPercent / 100f,
            actualCentimeters,
            useFixedHeightThreshold ? fixedHeightThresholdCentimeters : null,
            thresholdPercent,
            useFixedHeightThreshold);
        return PlayerHeightThresholdResult.Evaluated(inputFingerprint, evaluation);
    }

    private bool TryResolveHeightMeasurement(
        PlayerHeightInput input,
        string inputFingerprint,
        out PlayerHeightMeasurement height,
        out PlayerHeightUnavailableReason unavailableReason)
    {
        if (_heightMeasurementsByInputFingerprint.TryGetValue(inputFingerprint, out height))
        {
            unavailableReason = PlayerHeightUnavailableReason.None;
            return true;
        }

        if (!TryComputeHeightMeasurement(input, out height, out unavailableReason))
        {
            return false;
        }

        StoreHeightMeasurement(inputFingerprint, height);
        return true;
    }

    private bool TryComputeHeightMeasurement(
        PlayerHeightInput input,
        out PlayerHeightMeasurement height,
        out PlayerHeightUnavailableReason unavailableReason)
    {
        height = default;
        if (!TryReadGlamourerCustomize(input.Glamourer, out var customize, out unavailableReason))
        {
            return false;
        }

        if (!TryResolveVanillaBounds(customize, out var vanillaBounds))
        {
            unavailableReason = PlayerHeightUnavailableReason.MissingVanillaHeightBounds;
            return false;
        }

        if (!TryApplyRspHeightOverrides(input.Manipulation, customize, vanillaBounds, out var effectiveBounds))
        {
            unavailableReason = PlayerHeightUnavailableReason.InvalidManipulationData;
            return false;
        }

        if (!TryInterpolateRspHeight(effectiveBounds.Minimum, effectiveBounds.Maximum, customize.HeightSlider, out _, out var baseRsp))
        {
            unavailableReason = PlayerHeightUnavailableReason.InvalidRspHeightBounds;
            return false;
        }

        if (!TryReadCustomizePlusRootHeightScale(input.CustomizePlus, out var customizePlusRootHeightScale))
        {
            unavailableReason = PlayerHeightUnavailableReason.InvalidCustomizePlusData;
            return false;
        }

        var effectiveRsp = baseRsp * customizePlusRootHeightScale;
        if (!IsPositiveFinite(effectiveRsp))
        {
            unavailableReason = PlayerHeightUnavailableReason.InvalidCustomizePlusData;
            return false;
        }

        height = new PlayerHeightMeasurement(
            customize,
            effectiveRsp,
            vanillaBounds.Maximum,
            customizePlusRootHeightScale);
        unavailableReason = PlayerHeightUnavailableReason.None;
        return true;
    }

    private bool TryResolveVanillaBounds(GlamourerHeightCustomize customize, out RspHeightBounds bounds)
        => _defaultBounds.Value.TryGetValue(new HeightBoundsKey(customize.SubRace, customize.Gender), out bounds);

    private static bool TryApplyRspHeightOverrides(
        string manipulationData,
        GlamourerHeightCustomize customize,
        RspHeightBounds vanillaBounds,
        out RspHeightBounds bounds)
    {
        bounds = vanillaBounds;
        if (string.IsNullOrWhiteSpace(manipulationData))
        {
            return true;
        }

        if (!TryReadRspHeightOverrides(manipulationData, customize.SubRace, customize.Gender, out var overrides))
        {
            return false;
        }

        bounds = vanillaBounds with
        {
            Minimum = overrides.HasMinimum ? overrides.Minimum : vanillaBounds.Minimum,
            Maximum = overrides.HasMaximum ? overrides.Maximum : vanillaBounds.Maximum,
        };
        return true;
    }

    internal static bool TryInterpolateRspHeight(
        float minimum,
        float maximum,
        int heightSlider,
        out int slider,
        out float actualRsp)
    {
        slider = 0;
        actualRsp = 0f;
        if (!AreValidRspEndpoints(minimum, maximum))
        {
            return false;
        }

        slider = Math.Clamp(heightSlider, 0, MaxHeightSlider);
        var t = slider / (float)MaxHeightSlider;
        actualRsp = minimum + (maximum - minimum) * t;
        return IsPositiveFinite(actualRsp);
    }

    private async Task<float?> CalculateHeightCentimetersAsync(
        GlamourerHeightCustomize customize,
        float vanillaMaxRsp,
        float actualRsp,
        CancellationToken cancellationToken)
    {
        var vanillaMaxHeightCentimeters = await _heightCalculationService
            .CalculateVanillaHeightCentimetersAsync(
                customize.SubRace,
                customize.Gender,
                MaxHeightSlider,
                customize.BodyType,
                cancellationToken)
            .ConfigureAwait(false);
        if (vanillaMaxHeightCentimeters is null)
        {
            return null;
        }

        var centimetersPerRsp = vanillaMaxHeightCentimeters.Value / vanillaMaxRsp;
        var calculatedCentimeters = actualRsp * centimetersPerRsp;
        if (!IsPositiveFinite(centimetersPerRsp)
            || !IsPositiveFinite(calculatedCentimeters))
        {
            return null;
        }

        return calculatedCentimeters;
    }

    private IReadOnlyDictionary<HeightBoundsKey, RspHeightBounds> LoadDefaultBounds()
    {
        try
        {
            var fileData = _gameData.GetFile(CmpPath)?.Data;
            if (fileData is null || fileData.Length < Unsafe.SizeOf<CmpData>())
            {
                _logger.LogWarning("Unable to load player height RSP bounds from {path}", CmpPath);
                return new Dictionary<HeightBoundsKey, RspHeightBounds>();
            }

            var cmpData = MemoryMarshal.Read<CmpData>(fileData);
            var result = new Dictionary<HeightBoundsKey, RspHeightBounds>();
            for (var subRaceValue = (int)SubRace.Midlander; subRaceValue <= (int)SubRace.Veena; subRaceValue++)
            {
                var subRace = (SubRace)subRaceValue;
                var scaleIndex = subRaceValue - 1;
                var scale = cmpData.Scales[scaleIndex >> 1][scaleIndex & 1];
                AddBounds(result, subRace, Gender.Male, scale.MaleHeight);
                AddBounds(result, subRace, Gender.Female, scale.FemaleHeight);
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load player height RSP bounds from {path}", CmpPath);
            return new Dictionary<HeightBoundsKey, RspHeightBounds>();
        }
    }

    private static void AddBounds(
        Dictionary<HeightBoundsKey, RspHeightBounds> result,
        SubRace subRace,
        Gender gender,
        CmpData.MinMax bounds)
    {
        if (!AreValidRspEndpoints(bounds.Minimum, bounds.Maximum))
        {
            return;
        }

        result[new HeightBoundsKey(subRace, gender)] = new RspHeightBounds(bounds.Minimum, bounds.Maximum);
    }

    private static bool TryReadGlamourerCustomize(
        string? glamourerData,
        out GlamourerHeightCustomize customize,
        out PlayerHeightUnavailableReason unavailableReason)
    {
        customize = default;
        unavailableReason = PlayerHeightUnavailableReason.MissingGlamourerData;
        if (string.IsNullOrWhiteSpace(glamourerData))
        {
            return false;
        }

        unavailableReason = PlayerHeightUnavailableReason.InvalidGlamourerData;
        if (glamourerData.Length > MaxEncodedGlamourerChars)
        {
            return false;
        }

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(glamourerData);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!TryDecodeGlamourerJson(raw, out var jsonBytes)
            || !TryParseGlamourerCustomize(jsonBytes, out customize))
        {
            return false;
        }

        unavailableReason = PlayerHeightUnavailableReason.None;
        return true;
    }

    internal static bool TryParseGlamourerCustomize(ReadOnlyMemory<byte> jsonBytes, out GlamourerHeightCustomize customize)
    {
        customize = default;
        try
        {
            using var document = JsonDocument.Parse(jsonBytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("Customize", out var customizeElement)
                || customizeElement.ValueKind != JsonValueKind.Object
                || !TryReadCustomizeValue(customizeElement, "Clan", out var clanValue)
                || !TryReadCustomizeValue(customizeElement, "Gender", out var genderValue)
                || !TryReadCustomizeValue(customizeElement, "Height", out var heightValue))
            {
                return false;
            }

            var subRace = (SubRace)clanValue;
            var gender = genderValue switch
            {
                0 => Gender.Male,
                1 => Gender.Female,
                _ => Gender.Unknown,
            };

            if (subRace is < SubRace.Midlander or > SubRace.Veena
                || gender is not (Gender.Male or Gender.Female)
                || heightValue is < 0 or > MaxHeightSlider)
            {
                return false;
            }

            var bodyTypeValue = DefaultCustomizeBodyType;
            if (customizeElement.TryGetProperty("BodyType", out _))
            {
                if (!TryReadCustomizeValue(customizeElement, "BodyType", out var parsedBodyType))
                {
                    return false;
                }

                bodyTypeValue = parsedBodyType;
            }

            if (bodyTypeValue is < 0 or > 1)
            {
                return false;
            }

            customize = new GlamourerHeightCustomize(subRace, gender, heightValue, (byte)bodyTypeValue);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryDecodeGlamourerJson(byte[] raw, out byte[] jsonBytes)
    {
        jsonBytes = [];
        if (raw.Length == 0)
        {
            return false;
        }

        if (raw[0] == (byte)'{')
        {
            if (raw.Length > MaxDecodedGlamourerBytes)
            {
                return false;
            }

            jsonBytes = raw;
            return true;
        }

        var gzipStart = FindGzipStart(raw);
        return gzipStart >= 0
            && TryDecompressGzip(raw, gzipStart, MaxDecodedGlamourerBytes, out jsonBytes);
    }

    private static int FindGzipStart(ReadOnlySpan<byte> data)
    {
        var lastStart = Math.Min(data.Length - 3, GzipProbeBytes - 1);
        for (var i = 0; i <= lastStart; i++)
        {
            if (data[i] == 0x1F && data[i + 1] == 0x8B && data[i + 2] == 0x08)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryReadCustomizeValue(JsonElement customizeElement, string property, out int value)
    {
        value = 0;
        return customizeElement.TryGetProperty(property, out var container)
            && container.ValueKind == JsonValueKind.Object
            && container.TryGetProperty("Value", out var valueElement)
            && valueElement.ValueKind == JsonValueKind.Number
            && valueElement.TryGetInt32(out value);
    }

    private static bool TryReadCustomizePlusRootHeightScale(string? customizePlusData, out float scale)
    {
        scale = 1f;
        if (string.IsNullOrWhiteSpace(customizePlusData))
        {
            return true;
        }

        if (customizePlusData.Length > MaxEncodedCustomizePlusChars)
        {
            return false;
        }

        var buffer = ArrayPool<byte>.Shared.Rent((customizePlusData.Length + 3) / 4 * 3);
        try
        {
            return Convert.TryFromBase64String(customizePlusData, buffer, out var bytesWritten)
                && bytesWritten is > 0 and <= MaxDecodedCustomizePlusBytes
                && TryParseCustomizePlusRootHeightScale(buffer.AsMemory(0, bytesWritten), out scale);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static bool TryParseCustomizePlusRootHeightScale(ReadOnlyMemory<byte> jsonBytes, out float scale)
    {
        scale = 1f;
        try
        {
            using var document = JsonDocument.Parse(jsonBytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("Bones", out var bones))
            {
                return true;
            }

            if (bones.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!bones.TryGetProperty(CustomizePlusRootBoneName, out var rootBone))
            {
                return true;
            }

            if (rootBone.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!rootBone.TryGetProperty("Scaling", out var scaling))
            {
                return true;
            }

            if (scaling.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!scaling.TryGetProperty("Y", out var scaleYElement))
            {
                return true;
            }

            if (scaleYElement.ValueKind != JsonValueKind.Number
                || !scaleYElement.TryGetSingle(out var scaleY))
            {
                return false;
            }

            scale = Math.Abs(scaleY);
            return IsPositiveFinite(scale);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryReadRspHeightOverrides(
        string manipulationData,
        SubRace subRace,
        Gender gender,
        out RspHeightOverrides overrides)
    {
        overrides = default;
        if (manipulationData.Length > MaxEncodedManipulationChars)
        {
            return false;
        }

        byte[] compressed;
        try
        {
            compressed = Convert.FromBase64String(manipulationData);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!TryDecompressGzip(compressed, 0, MaxDecodedManipulationBytes, out var data)
            || !TryReadRspRecordHeader(data, out var offset, out var rspCount))
        {
            return false;
        }

        if ((long)rspCount * RspMetaRecordSize > data.Length - offset)
        {
            return false;
        }

        var targetMin = gender == Gender.Female ? RspAttribute.FemaleMinSize : RspAttribute.MaleMinSize;
        var targetMax = gender == Gender.Female ? RspAttribute.FemaleMaxSize : RspAttribute.MaleMaxSize;
        var hasMinimum = false;
        var hasMaximum = false;
        var minimum = 0f;
        var maximum = 0f;

        for (var i = 0; i < rspCount; i++)
        {
            var entryOffset = offset + i * RspMetaRecordSize;
            if ((SubRace)data[entryOffset] != subRace)
            {
                continue;
            }

            var attribute = (RspAttribute)data[entryOffset + 1];
            var value = MemoryMarshal.Read<float>(data.AsSpan(entryOffset + 2, sizeof(float)));
            if (attribute == targetMin)
            {
                if (!IsPositiveFinite(value))
                {
                    return false;
                }

                hasMinimum = true;
                minimum = value;
            }
            else if (attribute == targetMax)
            {
                if (!IsPositiveFinite(value))
                {
                    return false;
                }

                hasMaximum = true;
                maximum = value;
            }
        }

        overrides = new RspHeightOverrides(hasMinimum, minimum, hasMaximum, maximum);
        return true;
    }

    private static bool TryReadRspRecordHeader(ReadOnlySpan<byte> data, out int offset, out int rspCount)
    {
        offset = RspMetaHeaderSize;
        rspCount = 0;
        return data.Length >= RspMetaHeaderSize
            && data[0] == 1
            && data.Slice(1, 8).SequenceEqual("META0001"u8)
            && TrySkipMetaSectionsBeforeRsp(data, ref offset)
            && TryReadInt32(data, ref offset, out rspCount)
            && rspCount >= 0;
    }

    private static bool TrySkipMetaSectionsBeforeRsp(ReadOnlySpan<byte> data, ref int offset)
        => TrySkipMetaSection(data, 8, 6, ref offset)
            && TrySkipMetaSection(data, 4, 8, ref offset)
            && TrySkipMetaSection(data, 6, 2, ref offset)
            && TrySkipMetaSection(data, 6, 2, ref offset);

    private static bool TrySkipMetaSection(ReadOnlySpan<byte> data, int identifierSize, int entrySize, ref int offset)
    {
        if (!TryReadInt32(data, ref offset, out var count) || count < 0)
        {
            return false;
        }

        var recordSize = identifierSize + entrySize;
        var byteCount = (long)count * recordSize;
        if (byteCount > data.Length - offset)
        {
            return false;
        }

        offset += (int)byteCount;
        return true;
    }

    private static bool TryReadInt32(ReadOnlySpan<byte> data, ref int offset, out int value)
    {
        value = 0;
        if (offset < 0 || offset > data.Length - sizeof(int))
        {
            return false;
        }

        value = MemoryMarshal.Read<int>(data[offset..]);
        offset += sizeof(int);
        return true;
    }

    private static bool TryDecompressGzip(ReadOnlySpan<byte> compressed, int offset, int maxBytes, out byte[] decompressed)
    {
        decompressed = [];
        if (offset < 0 || offset >= compressed.Length)
        {
            return false;
        }

        try
        {
            using var input = new MemoryStream(compressed[offset..].ToArray(), writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                int read;
                while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > maxBytes)
                    {
                        return false;
                    }

                    output.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            decompressed = output.ToArray();
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool AreValidRspEndpoints(float minimum, float maximum)
        => IsPositiveFinite(minimum) && IsPositiveFinite(maximum);

    private static bool IsPositiveFinite(float value)
        => float.IsFinite(value) && value > 0f;

    internal static string CreateInputFingerprint(PlayerHeightInput input)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendFingerprintValue(hash, input.Glamourer);
        AppendFingerprintValue(hash, input.CustomizePlus);
        AppendFingerprintValue(hash, input.Manipulation);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        return Convert.ToHexString(digest);
    }

    private static void AppendFingerprintValue(IncrementalHash hash, string? value)
    {
        value ??= string.Empty;
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
        hash.AppendData(length);
        hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
    }

    private void StoreHeightMeasurement(string inputFingerprint, PlayerHeightMeasurement height)
    {
        if (_heightMeasurementsByInputFingerprint.Count >= HeightMeasurementCacheLimit)
        {
            _heightMeasurementsByInputFingerprint.Clear();
        }

        _heightMeasurementsByInputFingerprint[inputFingerprint] = height;
    }

    private readonly record struct HeightBoundsKey(SubRace SubRace, Gender Gender);
    private readonly record struct RspHeightBounds(float Minimum, float Maximum);
    internal readonly record struct RspHeightOverrides(bool HasMinimum, float Minimum, bool HasMaximum, float Maximum);
    internal readonly record struct GlamourerHeightCustomize(SubRace SubRace, Gender Gender, int HeightSlider, byte BodyType);
    private readonly record struct PlayerHeightMeasurement(
        GlamourerHeightCustomize Customize,
        float EffectiveRsp,
        float VanillaMaxRsp,
        float CustomizePlusRootHeightScale);
}

internal readonly record struct PlayerHeightInput(string Glamourer, string CustomizePlus, string Manipulation)
{
    public static PlayerHeightInput FromSnapshot(CharacterSyncSnapshot snapshot)
        => new(snapshot.GetString(PairChangeType.Glamourer, ObjectKind.Player),
            snapshot.GetString(PairChangeType.CustomizePlus, ObjectKind.Player),
            snapshot.GetString(PairChangeType.Manipulation, ObjectKind.Player));

    public static PlayerHeightInput FromReceivedPatch(CharacterSyncPatch patch)
    {
        patch.TryGetString(PairChangeType.Glamourer, ObjectKind.Player, out var glamourer);
        patch.TryGetString(PairChangeType.CustomizePlus, ObjectKind.Player, out var customizePlus);
        patch.TryGetString(PairChangeType.Manipulation, ObjectKind.Player, out var manipulation);
        return new PlayerHeightInput(glamourer, customizePlus, manipulation);
    }
}

internal enum PlayerHeightThresholdStatus
{
    WithinThreshold,
    Exceeded,
    Unavailable,
}

internal enum PlayerHeightUnavailableReason
{
    None,
    MissingGlamourerData,
    InvalidGlamourerData,
    MissingVanillaHeightBounds,
    InvalidManipulationData,
    InvalidCustomizePlusData,
    InvalidRspHeightBounds,
    PhysicalHeightCalculationUnavailable,
}

internal readonly record struct PlayerHeightThresholdResult(
    PlayerHeightThresholdStatus Status,
    PlayerHeightThresholdEvaluation Evaluation,
    PlayerHeightUnavailableReason UnavailableReason,
    string InputFingerprint)
{
    public static PlayerHeightThresholdResult Evaluated(string inputFingerprint, PlayerHeightThresholdEvaluation evaluation)
        => new(
            evaluation.ExceedsThreshold ? PlayerHeightThresholdStatus.Exceeded : PlayerHeightThresholdStatus.WithinThreshold,
            evaluation,
            PlayerHeightUnavailableReason.None,
            inputFingerprint);

    public static PlayerHeightThresholdResult Unavailable(string inputFingerprint, PlayerHeightUnavailableReason reason)
        => new(PlayerHeightThresholdStatus.Unavailable, default, reason, inputFingerprint);
}

internal readonly record struct PlayerHeightThresholdEvaluation(
    float EffectiveRsp,
    float VanillaMaxRsp,
    float CustomizePlusRootHeightScale,
    float ThresholdRsp,
    float? ActualCentimeters,
    float? ThresholdCentimeters,
    int ThresholdPercent,
    bool UsesFixedHeightThreshold)
{
    public bool ExceedsThreshold
        => UsesFixedHeightThreshold
            ? ActualCentimeters is { } actualCentimeters
              && ThresholdCentimeters is { } thresholdCentimeters
              && actualCentimeters > thresholdCentimeters
            : EffectiveRsp > ThresholdRsp;

    public float PercentOfVanillaMax
        => VanillaMaxRsp > 0f ? EffectiveRsp / VanillaMaxRsp * 100f : 0f;
}
