using LightlessSync.API.Routes;
using System.Net;
using System.Net.Http.Headers;

namespace LightlessSync.WebAPI.Files;

/// <summary>Capped exponential backoff with full jitter, and Retry-After parsing.</summary>
public static class DownloadBackoff
{
    // sleep = rand(0, min(cap, base * 2^attempt))
    public static TimeSpan FullJitter(int attempt, TimeSpan baseDelay, TimeSpan cap)
    {
        var exp = baseDelay.TotalMilliseconds * Math.Pow(2, Math.Clamp(attempt, 0, 16));
        var ceiling = Math.Min(cap.TotalMilliseconds, exp);
        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * ceiling);
    }

    /// <summary>Retry-After if present, clamped to [0, cap]; else null.</summary>
    public static TimeSpan? RetryAfter(RetryConditionHeaderValue? header, TimeSpan cap)
    {
        if (header is null) return null;
        TimeSpan delay;
        if (header.Delta is { } d) delay = d;
        else if (header.Date is { } when) delay = when - DateTimeOffset.UtcNow;
        else return null;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        return delay > cap ? cap : delay;
    }

    internal static TimeSpan ForRetry(
        TimeSpan? retryAfter,
        int attempt,
        TimeSpan baseDelay,
        TimeSpan cap,
        TimeSpan minimumDelay = default)
    {
        if (retryAfter is { } floor)
            return JitteredFloor(floor < minimumDelay ? minimumDelay : floor, cap);

        var wait = FullJitter(attempt, baseDelay, cap);
        return wait < minimumDelay ? JitteredFloor(minimumDelay, cap) : wait;
    }

    internal static bool IsOriginRateLimit(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests
            || !response.Headers.TryGetValues(LightlessFiles.RetryScopeResponseHeader, out var scopes))
            return false;
        using var values = scopes.GetEnumerator();
        return values.MoveNext() && string.Equals(values.Current, LightlessFiles.RetryScopeOrigin, StringComparison.Ordinal)
            && !values.MoveNext();
    }

    /// <summary>
    /// Jitter between [Retry-After, Retry-After * 2].
    /// </summary>
    public static TimeSpan JitteredFloor(TimeSpan floor, TimeSpan cap)
    {
        if (floor <= TimeSpan.Zero) return TimeSpan.Zero;

        var headroom = (cap - floor).Ticks;
        var spreadTicks = Math.Max(headroom > 0 ? Math.Min(headroom, floor.Ticks) : 0L, floor.Ticks / 4);

        return floor + TimeSpan.FromTicks((long)(Random.Shared.NextDouble() * spreadTicks));
    }
}