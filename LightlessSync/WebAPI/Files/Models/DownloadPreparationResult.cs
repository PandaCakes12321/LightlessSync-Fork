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
    long ObservedStateVersion,
    FileTransferConnection? Connection)
{
    public IReadOnlyDictionary<string, DownloadAssetRequest> Assets { get; init; }
        = ReadOnlyDictionary<string, DownloadAssetRequest>.Empty;
}
