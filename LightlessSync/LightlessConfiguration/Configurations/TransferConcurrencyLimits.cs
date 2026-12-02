using System.Runtime.InteropServices;

namespace LightlessSync.LightlessConfiguration.Configurations;

public static partial class TransferConcurrencyLimits
{
    public const int MinParallelDownloads = 1;
    public const int MaxParallelDownloads = 64;
    private const int MaxRecommendedParallelDownloads = 32;

    public const int MinDownloadDecompressionConcurrency = 2;
    public const int MaxDownloadDecompressionConcurrency = 32;
    private const int MinRecommendedDownloadDecompressionConcurrency = 2;
    private const int MaxRecommendedDownloadDecompressionConcurrency = 16;

    public const int MinConcurrentPairApplications = 1;
    public const int MaxConcurrentPairApplications = 16;
    private const int MinRecommendedConcurrentPairApplications = 3;
    private const int MaxRecommendedConcurrentPairApplications = 6;

    public static readonly TransferConcurrencyRecommendation LegacyDefaults = new(10, 1, 3);

    private static readonly int? DetectedPhysicalCoreCount = TryGetPhysicalCoreCount();

    public static TransferConcurrencyRecommendation Recommended
        => GetRecommendation(AvailablePhysicalCoreCount);

    /// <summary>
    /// Number of physical cores to use for recommendation. Process affinity can reduce the
    /// number of available cores, so we clamp to Environment.ProcessorCount. Also,
    /// we fall back to the estimate (assuming hyperthreading enabled) if there's some P/Invoke error
    /// that stops us from getting the real number of physical cores.
    ///
    /// Note, this value is included in the transfer settings tab, as well as in diagnostic reports.
    /// </summary>
    public static int AvailablePhysicalCoreCount
    {
        get
        {
            var availableLogicalProcessors = Math.Max(1, Environment.ProcessorCount);
            return DetectedPhysicalCoreCount is { } physicalCores
                ? Math.Min(physicalCores, availableLogicalProcessors)
                : Math.Max(1, availableLogicalProcessors / 2 + availableLogicalProcessors % 2);
        }
    }

    public static bool IsPhysicalCoreCountEstimated => DetectedPhysicalCoreCount is null;

    public static int DefaultParallelDownloads => Recommended.ParallelDownloads;
    public static int DefaultDownloadDecompressionConcurrency => Recommended.ProcessingWorkers;
    public static int DefaultConcurrentPairApplications => Recommended.ConcurrentPairs;

    public static int ClampParallelDownloads(int value)
        => Math.Clamp(value, MinParallelDownloads, MaxParallelDownloads);

    internal static int GetDownloadDispatchWindow(int parallelDownloads)
        => Math.Min(ClampParallelDownloads(parallelDownloads) * 2, MaxParallelDownloads);

    public static int ClampDownloadDecompressionConcurrency(int value)
        => Math.Clamp(value, MinDownloadDecompressionConcurrency, MaxDownloadDecompressionConcurrency);

    public static int ClampConcurrentPairApplications(int value)
        => Math.Clamp(value, MinConcurrentPairApplications, MaxConcurrentPairApplications);

    private static TransferConcurrencyRecommendation GetRecommendation(int physicalCoreCount)
    {
        var processingWorkers = Math.Clamp(
            physicalCoreCount - 2, // leave 2 for the game and other stuff
            MinRecommendedDownloadDecompressionConcurrency,
            MaxRecommendedDownloadDecompressionConcurrency);
        var parallelDownloads = Math.Min(
            processingWorkers * 2,
            MaxRecommendedParallelDownloads);
        var concurrentPairs = Math.Clamp(
            (processingWorkers + 1) / 2, MinRecommendedConcurrentPairApplications, MaxRecommendedConcurrentPairApplications);

        return new TransferConcurrencyRecommendation(
            parallelDownloads,
            processingWorkers,
            concurrentPairs);
    }

    // ERROR_INSUFFICIENT_BUFFER from:
    // https://learn.microsoft.com/en-us/windows/win32/debug/system-error-codes--0-499-
    private const int ErrorInsufficientBuffer = 122;

    // .NET has no way to get the physical core count, at least without relying on WMI.
    // See: https://stackoverflow.com/a/63744912 , though the below snippet uses the
    // Ex API instead of the old fixed API, as recommended on:
    // https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/nf-sysinfoapi-getlogicalprocessorinformation
    //
    // Documentation: https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/nf-sysinfoapi-getlogicalprocessorinformationex
    private static int? TryGetPhysicalCoreCount()
    {
        try
        {
            uint bufferSize = 0;
            var succeeded = GetLogicalProcessorInformationEx(
                LogicalProcessorRelationship.ProcessorCore,
                0,
                ref bufferSize) != 0;
            if (succeeded || Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer
                || bufferSize < 8 || bufferSize > int.MaxValue)
            {
                return null;
            }

            var buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                if (GetLogicalProcessorInformationEx(
                        LogicalProcessorRelationship.ProcessorCore,
                        buffer,
                        ref bufferSize) == 0)
                {
                    return null;
                }

                var length = checked((int)bufferSize);
                var coreCount = 0;
                var offset = 0;
                while (offset < length)
                {
                    if (length - offset < 8)
                        return null;

                    var recordSize = Marshal.ReadInt32(buffer, offset + 4);
                    if (recordSize < 8 || recordSize > length - offset)
                    {
                        return null;
                    }

                    offset += recordSize;
                    coreCount++; // every record is one physical core
                }

                return coreCount > 0 ? coreCount : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private enum LogicalProcessorRelationship
    {
        ProcessorCore = 0,
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetLogicalProcessorInformationEx(
        LogicalProcessorRelationship relationshipType,
        nint buffer,
        ref uint returnedLength);
}

public readonly record struct TransferConcurrencyRecommendation(
    int ParallelDownloads,
    int ProcessingWorkers,
    int ConcurrentPairs);
