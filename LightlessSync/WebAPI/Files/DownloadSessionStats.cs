using System.Collections.Concurrent;

namespace LightlessSync.WebAPI.Files;

public sealed class DownloadSessionStats
{
    private long _directSuccessCount;
    private long _directFailureCount;
    private long _queuedSuccessCount;
    private long _queuedFailureCount;
    private long _directBytesDownloaded;
    private long _cfCacheHit;
    private long _cfCacheMiss;
    private long _cfCacheExpired;
    private long _cfCacheDynamic;
    private long _cfCacheOther;

    private readonly RecentItemBuffer<DownloadFailureRecord> _recentFailures = new(50);
    private readonly RecentItemBuffer<MissingFileRecord> _recentMissingFiles = new(50);

    public void Reset()
    {
        Interlocked.Exchange(ref _directSuccessCount, 0);
        Interlocked.Exchange(ref _directFailureCount, 0);
        Interlocked.Exchange(ref _queuedSuccessCount, 0);
        Interlocked.Exchange(ref _queuedFailureCount, 0);
        Interlocked.Exchange(ref _directBytesDownloaded, 0);
        Interlocked.Exchange(ref _cfCacheHit, 0);
        Interlocked.Exchange(ref _cfCacheMiss, 0);
        Interlocked.Exchange(ref _cfCacheExpired, 0);
        Interlocked.Exchange(ref _cfCacheDynamic, 0);
        Interlocked.Exchange(ref _cfCacheOther, 0);
        _recentFailures.Clear();
        _recentMissingFiles.Clear();
    }

    public void RecordDirectSuccess(long bytes)
    {
        Interlocked.Increment(ref _directSuccessCount);
        Interlocked.Add(ref _directBytesDownloaded, bytes);
    }

    public void RecordDirectFailure(string hash, string shardUrl, string errorType, string errorDetail)
    {
        Interlocked.Increment(ref _directFailureCount);
        _recentFailures.Add(new DownloadFailureRecord(DateTime.UtcNow, hash, ExtractHost(shardUrl), errorType, errorDetail));
    }

    public void RecordQueuedSuccess()
    {
        Interlocked.Increment(ref _queuedSuccessCount);
    }

    public void RecordQueuedFailure(string hash, string errorType, string errorDetail)
    {
        Interlocked.Increment(ref _queuedFailureCount);
        _recentFailures.Add(new DownloadFailureRecord(DateTime.UtcNow, hash, "queued", errorType, errorDetail));
    }

    public void RecordCfCacheStatus(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return;

        var upper = headerValue.Trim().ToUpperInvariant();
        switch (upper)
        {
            case "HIT":
                Interlocked.Increment(ref _cfCacheHit);
                break;
            case "MISS":
                Interlocked.Increment(ref _cfCacheMiss);
                break;
            case "EXPIRED":
            case "REVALIDATED":
                Interlocked.Increment(ref _cfCacheExpired);
                break;
            case "DYNAMIC":
                Interlocked.Increment(ref _cfCacheDynamic);
                break;
            default:
                Interlocked.Increment(ref _cfCacheOther);
                break;
        }
    }

    public void RecordMissingFile(string hash, string reason)
    {
        _recentMissingFiles.Add(new MissingFileRecord(DateTime.UtcNow, hash, reason));
    }

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        var directSuccess = Interlocked.Read(ref _directSuccessCount);
        var directFailure = Interlocked.Read(ref _directFailureCount);
        var cfHit = Interlocked.Read(ref _cfCacheHit);
        var cfMiss = Interlocked.Read(ref _cfCacheMiss);
        var cfExpired = Interlocked.Read(ref _cfCacheExpired);
        var cfDynamic = Interlocked.Read(ref _cfCacheDynamic);
        var cfOther = Interlocked.Read(ref _cfCacheOther);
        var cfTotal = cfHit + cfMiss + cfExpired + cfDynamic + cfOther;

        return new Dictionary<string, object?>
        {
            ["directSuccessCount"] = directSuccess,
            ["directFailureCount"] = directFailure,
            ["queuedSuccessCount"] = Interlocked.Read(ref _queuedSuccessCount),
            ["queuedFailureCount"] = Interlocked.Read(ref _queuedFailureCount),
            ["directBytesDownloaded"] = Interlocked.Read(ref _directBytesDownloaded),
            ["cfCacheStatus"] = new Dictionary<string, long>
            {
                ["HIT"] = cfHit,
                ["MISS"] = cfMiss,
                ["EXPIRED"] = cfExpired,
                ["DYNAMIC"] = cfDynamic,
                ["other"] = cfOther,
            },
            ["cfCacheHitRate"] = cfTotal > 0 ? Math.Round((double)cfHit / cfTotal, 2) : 0.0,
            ["recentFailures"] = _recentFailures.Snapshot.Select(f => new Dictionary<string, object?>
            {
                ["timestamp"] = f.Timestamp.ToString("O"),
                ["hash"] = f.Hash,
                ["shardHost"] = f.ShardHost,
                ["errorType"] = f.ErrorType,
                ["detail"] = f.Detail,
            }).ToArray(),
            ["recentMissingFiles"] = _recentMissingFiles.Snapshot.Select(m => new Dictionary<string, object?>
            {
                ["timestamp"] = m.Timestamp.ToString("O"),
                ["hash"] = m.Hash,
                ["reason"] = m.Reason,
            }).ToArray(),
        };
    }

    private static string ExtractHost(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri.Host;
        return url;
    }
}

public readonly record struct DownloadFailureRecord(
    DateTime Timestamp, string Hash, string ShardHost, string ErrorType, string? Detail);

public readonly record struct MissingFileRecord(
    DateTime Timestamp, string Hash, string Reason);

internal sealed class RecentItemBuffer<T>(int capacity)
{
    private readonly ConcurrentQueue<T> _queue = new();

    public void Add(T item)
    {
        _queue.Enqueue(item);
        while (_queue.Count > capacity)
            _queue.TryDequeue(out _);
    }

    public IReadOnlyList<T> Snapshot => [.._queue];

    public void Clear() => _queue.Clear();
}
