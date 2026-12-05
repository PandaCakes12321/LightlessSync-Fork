namespace LightlessSync.FileCache;

internal readonly record struct StorageVolumeSpace(long AvailableFreeBytes, long TotalSizeBytes);

internal readonly record struct StorageCapacityDecision(
    bool CanWrite,
    long SafetyReserveBytes,
    long RequiredFreeBytes,
    long AvailableForRequestBytes);

internal readonly record struct CacheEvictionPlan(
    bool IsRequired,
    bool CacheLimitExceeded,
    bool StoragePressure,
    long CacheLimitTargetBytes,
    long TargetCacheSizeBytes);

internal static class StorageCapacityPolicy
{
    internal const long MinimumSafetyReserveBytes = 256L * 1024 * 1024;
    internal const long MaximumSafetyReserveBytes = 5L * 1024 * 1024 * 1024;

    public static StorageCapacityDecision Evaluate(
        StorageVolumeSpace volume,
        long reservedBytes,
        long requestedBytes)
    {
        var safeReservedBytes = Math.Max(0, reservedBytes);
        var safeRequestedBytes = Math.Max(0, requestedBytes);
        var safetyReserveBytes = CalculateSafetyReserve(volume.TotalSizeBytes);
        var requiredFreeBytes = SaturatingAdd(safetyReserveBytes,
            SaturatingAdd(safeReservedBytes, safeRequestedBytes));
        var availableForRequestBytes = Math.Max(0,
            volume.AvailableFreeBytes - Math.Min(volume.AvailableFreeBytes,
                SaturatingAdd(safetyReserveBytes, safeReservedBytes)));

        return new StorageCapacityDecision(
            volume.AvailableFreeBytes >= requiredFreeBytes,
            safetyReserveBytes,
            requiredFreeBytes,
            availableForRequestBytes);
    }

    public static long CalculateSafetyReserve(long totalSizeBytes)
    {
        if (totalSizeBytes <= 0)
        {
            return MinimumSafetyReserveBytes;
        }

        return Math.Clamp(totalSizeBytes / 100, MinimumSafetyReserveBytes, MaximumSafetyReserveBytes);
    }

    internal static long AddDownloadWorkingSet(long total, long encodedBytes, long rawBytes)
        => SaturatingAdd(SaturatingAdd(total, encodedBytes), rawBytes);

    public static CacheEvictionPlan CreateCacheEvictionPlan(
        long currentCacheSizeBytes,
        long maximumCacheSizeBytes,
        long availableFreeBytes,
        long requiredFreeBytes)
    {
        var currentSize = Math.Max(0, currentCacheSizeBytes);
        var cacheLimitExceeded = maximumCacheSizeBytes > 0 && currentSize >= maximumCacheSizeBytes;
        var storageBytesToFree = Math.Max(0, requiredFreeBytes - availableFreeBytes);
        var storagePressure = storageBytesToFree > 0;
        if (!cacheLimitExceeded && !storagePressure)
        {
            return new CacheEvictionPlan(false, false, false, currentSize, currentSize);
        }

        var cacheLimitTarget = cacheLimitExceeded
            ? maximumCacheSizeBytes - (long)(maximumCacheSizeBytes * 0.05d)
            : long.MaxValue;
        var storageTarget = storagePressure
            ? Math.Max(0, currentSize - storageBytesToFree)
            : long.MaxValue;
        return new CacheEvictionPlan(true, cacheLimitExceeded, storagePressure, cacheLimitTarget,
            Math.Min(cacheLimitTarget, storageTarget));
    }

    internal static long SaturatingAdd(long left, long right)
    {
        if (right <= 0)
        {
            return left;
        }

        return left > long.MaxValue - right ? long.MaxValue : left + right;
    }
}

internal static class StorageFailureClassifier
{
    private const int HandleDiskFullHResult = unchecked((int)0x80070027);
    private const int DiskFullHResult = unchecked((int)0x80070070);

    public static bool IsDiskFull(Exception? exception)
    {
        if (exception is null)
        {
            return false;
        }

        if (exception.HResult is HandleDiskFullHResult or DiskFullHResult)
        {
            return true;
        }

        if (exception is AggregateException aggregate
            && aggregate.InnerExceptions.Any(IsDiskFull))
        {
            return true;
        }

        return exception.InnerException is not null && IsDiskFull(exception.InnerException);
    }
}
