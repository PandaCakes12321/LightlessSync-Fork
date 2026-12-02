namespace LightlessSync.Services;

/// <summary>
/// Texture memory estimates calculated for a player apply and published together after it succeeds.
/// </summary>
/// <param name="ApproximateVramBytes">The sum of known original texture sizes, or -1 when none are known.</param>
/// <param name="ApproximateEffectiveVramBytes">The estimate using the resolved textures where their sizes are available.</param>
/// <param name="VramThresholdBytes">Original bytes where known, plus resolved bytes for textures with no original size.</param>
/// <param name="IsOriginalVramPartial">Whether the original estimate excludes textures with unknown original sizes.</param>
public readonly record struct PlayerPerformanceMeasurement(
    long ApproximateVramBytes,
    long ApproximateEffectiveVramBytes,
    long VramThresholdBytes,
    bool IsOriginalVramPartial)
{
    internal static PlayerPerformanceMeasurement Empty => default;
    internal static PlayerPerformanceMeasurement Unavailable { get; } = new(-1, -1, -1, false);

    internal bool HasVramData => ApproximateVramBytes >= 0 || ApproximateEffectiveVramBytes >= 0;

    internal (long Bytes, bool IsPartial) GetVramUsage(bool preferEffective)
        => preferEffective && ApproximateEffectiveVramBytes >= 0
            ? (ApproximateEffectiveVramBytes, false)
            : (ApproximateVramBytes, IsOriginalVramPartial);
}

internal readonly record struct PlayerPerformanceCheckResult(bool Allowed, PlayerPerformanceMeasurement Measurement);
