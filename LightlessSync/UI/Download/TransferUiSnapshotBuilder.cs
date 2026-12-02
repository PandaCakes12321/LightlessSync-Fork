using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.UI;

internal sealed class TransferUiSnapshotBuilder
{
    private readonly DownloadUiState _downloadUiState;
    private DownloadUiTransferSnapshot _snapshot = DownloadUiTransferSnapshot.Empty;
    private SnapshotRow[] _transfers = [];
    private SnapshotRow[] _transfersBySize = [];
    private long _downloadRevision = -1;

    public TransferUiSnapshotBuilder(DownloadUiState downloadUiState)
    {
        _downloadUiState = downloadUiState;
    }

    public DownloadUiTransferSnapshot Build(double now)
    {
        var revision = _downloadUiState.DownloadRevision;
        var changed = revision != _downloadRevision;
        if (changed)
        {
            _downloadRevision = revision;
            _transfers = _downloadUiState.EnumerateDownloads().Select(static pair => new SnapshotRow(pair.Value)).ToArray();
            Array.Sort(_transfers, static (left, right) =>
            {
                var name = StringComparer.OrdinalIgnoreCase.Compare(left.Transfer.Name, right.Transfer.Name);
                return name != 0 ? name : StringComparer.Ordinal.Compare(left.Transfer.DownloadKey, right.Transfer.DownloadKey);
            });
        }

        var sizeChanged = changed;
        var metrics = new DownloadProgressMetrics();
        var totalSpeed = 0d;
        var utcNow = DateTime.UtcNow;
        foreach (var row in _transfers)
        {
            var transfer = row.Transfer;
            var progress = transfer.Progress.GetSnapshot();
            if (progress.StatusCount == 0)
            {
                changed |= row.Entry is not null;
                row.Entry = null;
                continue;
            }

            var speed = transfer.UpdateSpeed(now, progress.Metrics);
            int? retrySeconds = progress.RetryAtUtc is { } deadline
                ? (int)Math.Ceiling(Math.Max(0d, (deadline - utcNow).TotalSeconds)) : null;
            var previous = row.Entry;
            sizeChanged |= previous is null || previous.Metrics.TotalBytes != progress.Metrics.TotalBytes;
            if (previous is null || !previous.Metrics.Equals(progress.Metrics)
                || !previous.SpeedBytesPerSecond.Equals(speed) || previous.ServerRetrySeconds != retrySeconds)
            {
                row.Entry = new(transfer, progress.Metrics, speed, retrySeconds);
                changed = true;
            }
            metrics.Add(progress.Metrics);
            totalSpeed += speed;
        }

        if (sizeChanged)
        {
            _transfersBySize = (SnapshotRow[])_transfers.Clone();
            Array.Sort(_transfersBySize, static (left, right) =>
            {
                var size = (right.Entry?.Metrics.TotalBytes ?? 0).CompareTo(left.Entry?.Metrics.TotalBytes ?? 0);
                return size != 0 ? size : StringComparer.Ordinal.Compare(left.Transfer.DownloadKey, right.Transfer.DownloadKey);
            });
        }

        if (changed)
        {
            var entries = CollectEntries(_transfers, _transfers.Length);
            _snapshot = entries.Count == 0
                ? DownloadUiTransferSnapshot.Empty : new(entries, metrics, totalSpeed, CollectEntries(_transfersBySize, entries.Count));
        }
        return _snapshot;
    }

    private static List<DownloadUiTransferEntry> CollectEntries(SnapshotRow[] rows, int capacity)
    {
        List<DownloadUiTransferEntry> entries = new(capacity);
        foreach (var row in rows)
            if (row.Entry is { } entry)
                entries.Add(entry);
        return entries;
    }

    private sealed class SnapshotRow(DownloadUiTrackedEntry transfer)
    {
        public readonly DownloadUiTrackedEntry Transfer = transfer;
        public DownloadUiTransferEntry? Entry;
    }
}
