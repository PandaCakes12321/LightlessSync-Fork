using System.Globalization;

namespace LightlessSync.UI.Optimization;

internal readonly record struct UiPerformanceTextMetrics(long VramBytes, long TriangleCount, bool IsVramPartial = false)
{
    public bool HasData => VramBytes >= 0 || TriangleCount >= 0;
}

internal sealed class UiPerformanceTextCache
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public bool TryResolve(string key, UiPerformanceTextMetrics metrics, out string text)
    {
        text = string.Empty;
        if (!metrics.HasData)
        {
            return false;
        }

        if (_entries.TryGetValue(key, out var cached) && cached.Metrics == metrics)
        {
            text = cached.Text;
            return true;
        }

        text = UiPerformanceText.FormatUsage(metrics);
        _entries[key] = new Entry(metrics, text);
        return true;
    }

    private readonly record struct Entry(UiPerformanceTextMetrics Metrics, string Text);
}

internal static class UiPerformanceText
{
    public static string FormatUsage(UiPerformanceTextMetrics metrics)
    {
        if (metrics.VramBytes < 0)
        {
            return FormatTriangleCount(metrics.TriangleCount, includeSuffix: true);
        }

        string vram = FormatVramBytes(metrics.VramBytes, metrics.IsVramPartial);
        return metrics.TriangleCount < 0 ? vram : $"{vram} / {FormatTriangleCount(metrics.TriangleCount, includeSuffix: true)}";
    }

    public static string FormatVramBytes(long bytes, bool isPartial)
    {
        if (bytes < 0)
            return "n/a";

        string formatted = UiSharedService.ByteToString(bytes);
        return isPartial ? "≥" + formatted : formatted;
    }

    public static string FormatTriangleCount(long triangleCount, bool includeSuffix = false)
    {
        if (triangleCount < 0)
        {
            return "n/a";
        }

        var suffix = includeSuffix ? " tris" : string.Empty;
        if (triangleCount >= 1_000_000)
        {
            return FormattableString.Invariant($"{triangleCount / 1_000_000d:0.#}m{suffix}");
        }

        if (triangleCount >= 1_000)
        {
            return FormattableString.Invariant($"{triangleCount / 1_000d:0.#}k{suffix}");
        }

        return triangleCount.ToString(CultureInfo.InvariantCulture) + suffix;
    }
}
