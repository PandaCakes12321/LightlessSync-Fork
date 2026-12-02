using System.Collections.ObjectModel;

namespace LightlessSync.WebAPI.Files.Models;

internal enum DownloadPreparationDisposition
{
    ExecuteTransfers,
    ResolvePending,
    WaitForStateChange,
}

internal enum DownloadPreparationWaitReason
{
    None,
    DownloadInProgress,
    MetadataUnavailable,
}

internal readonly record struct DownloadPreparationResult(
    DownloadPreparationDisposition Disposition,
    DownloadPreparationWaitReason WaitReason,
    IReadOnlyList<DownloadFileTransfer> Transfers,
    IReadOnlyList<DownloadFileTransfer> DiscoveredTransfers,
    DownloadStateSignal.Observation ObservedState,
    FileTransferConnection? Connection)
{
    public long ObservedStateVersion => ObservedState.Version;

    public IReadOnlyDictionary<string, DownloadAssetRequest> Assets { get; init; }
        = ReadOnlyDictionary<string, DownloadAssetRequest>.Empty;
}
