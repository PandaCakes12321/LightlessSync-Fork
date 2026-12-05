using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.UI.Optimization;

internal sealed record PairPerformanceTotals(PairVramTotals Vram, PairTriangleTotals Triangles)
{
    internal static PairPerformanceTotals FromStates(IEnumerable<PairDisplayRuntimeState> states)
    {
        long? displayVram = null;
        long? originalVram = null;
        long? effectiveVram = null;
        bool missingOriginalVram = false;
        bool missingEffectiveVram = false;
        long activeTriangles = 0;
        long? originalTriangles = 0;
        int ready = 0;
        int pending = 0;
        foreach (PairDisplayRuntimeState state in states)
        {
            if (!state.IsVisible)
                continue;

            var vram = state.Vram;
            long original = vram.ApproximateVramBytes;
            long effective = vram.ApproximateEffectiveVramBytes;
            missingOriginalVram |= original < 0 || vram.IsOriginalVramPartial;
            missingEffectiveVram |= effective < 0;
            if (original >= 0)
                originalVram = originalVram.GetValueOrDefault() + original;
            if (effective >= 0)
                effectiveVram = effectiveVram.GetValueOrDefault() + effective;
            if (vram.HasVramData)
                displayVram = displayVram.GetValueOrDefault() + vram.GetVramUsage(preferEffective: true).Bytes;

            if (state.Triangles is not { } triangles)
            {
                ++pending;
                originalTriangles = null;
                continue;
            }

            ++ready;
            activeTriangles += triangles.Active;
            originalTriangles += triangles.BeforeDecimation;
        }

        return new PairPerformanceTotals(
            new(displayVram, originalVram, effectiveVram, missingOriginalVram, missingEffectiveVram),
            new PairTriangleTotals(ready == 0 ? null : new PairTriangleMetrics(activeTriangles, originalTriangles), pending));
    }
}

internal readonly record struct PairVramTotals(long? DisplayBytes, long? OriginalBytes, long? EffectiveBytes,
    bool IsOriginalPartial, bool IsEffectivePartial)
{
    public long? SavedBytes => !IsOriginalPartial && !IsEffectivePartial
        && OriginalBytes is { } original && EffectiveBytes is { } effective
        ? Math.Max(0, original - effective) : null;
}

internal readonly record struct PairTriangleTotals(PairTriangleMetrics? Metrics, int PendingPairs);
