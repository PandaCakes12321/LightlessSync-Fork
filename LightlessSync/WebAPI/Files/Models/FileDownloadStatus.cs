namespace LightlessSync.WebAPI.Files.Models;

using TransferStatus = LightlessSync.WebAPI.Files.Models.DownloadStatus;

/// <summary> a file or queued block contributing to its owning session progress </summary>
public sealed class FileDownloadStatus
{
    public DownloadProgressTotals Progress { get; }
    private readonly long _generation;
    private int _downloadStatus;
    private long _totalBytes;
    private int _totalFiles;
    private long _transferredBytes;
    private long _networkBytes;
    private int _transferredFiles;
    private int _processedFiles;
    private int _processingStarted;
    private long _retryAtUtcTicks;

    /// <summary> registers a status with session totals, or creates standalone totals when omitted </summary>
    public FileDownloadStatus(DownloadProgressTotals? progress = null)
        : this(progress ?? new DownloadProgressTotals(), TransferStatus.Initializing, 0, 0)
    {
    }

    internal FileDownloadStatus(DownloadProgressTotals progress, TransferStatus status, long totalBytes, int totalFiles)
    {
        Progress = progress;
        _downloadStatus = (int)status;
        _totalBytes = totalBytes;
        _totalFiles = totalFiles;
        _generation = Progress.Register(CaptureUnsafe());
    }

    public TransferStatus DownloadStatus
    {
        get => (TransferStatus)Volatile.Read(ref _downloadStatus);
        set => Set(ref _downloadStatus, (int)value);
    }

    /// <summary>
    /// When status == WaitingForServer, tracks the next download attempt time.
    /// Read by UI thread, take care.
    /// </summary>
    public DateTime? RetryAtUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _retryAtUtcTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
        set => Set(ref _retryAtUtcTicks, value?.Ticks ?? 0);
    }

    public long TotalBytes
    {
        get => Interlocked.Read(ref _totalBytes);
        set => Set(ref _totalBytes, value);
    }

    public int TotalFiles
    {
        get => Volatile.Read(ref _totalFiles);
        set => Set(ref _totalFiles, value);
    }

    public long TransferredBytes
    {
        get => Interlocked.Read(ref _transferredBytes);
        set => Set(ref _transferredBytes, value);
    }

    public long NetworkBytes => Interlocked.Read(ref _networkBytes);

    public int TransferredFiles
    {
        get => Volatile.Read(ref _transferredFiles);
        set => Set(ref _transferredFiles, value);
    }

    public int ProcessedFiles => Volatile.Read(ref _processedFiles);

    public bool IsProcessing => Volatile.Read(ref _processingStarted) != 0;

    public void BeginTransfer(long transferredBytes, long? totalBytes = null)
    {
        lock (Progress.SyncRoot)
        {
            var previous = CaptureUnsafe();
            if (totalBytes is > 0)
                Interlocked.Exchange(ref _totalBytes, totalBytes.Value);
            Volatile.Write(ref _processedFiles, 0);
            Volatile.Write(ref _processingStarted, 0);
            Interlocked.Exchange(ref _transferredBytes, Math.Max(0, transferredBytes));
            Progress.Replace(_generation, previous, CaptureUnsafe());
        }
    }

    public void AddTransferredBytes(long delta)
    {
        if (delta <= 0)
            return;

        lock (Progress.SyncRoot)
        {
            var previousBytes = _transferredBytes;
            var transferredBytes = Interlocked.Add(ref _transferredBytes, delta);
            Interlocked.Add(ref _networkBytes, delta);
            var completedNetwork = _downloadStatus == (int)TransferStatus.Decompressing && _totalBytes > 0
                && previousBytes < _totalBytes && transferredBytes >= _totalBytes;
            Progress.AddTransferredBytes(_generation, delta, completedNetwork);
        }
    }

    public void CompleteTransfer(long totalBytes)
    {
        lock (Progress.SyncRoot)
        {
            var previous = CaptureUnsafe();
            var completedBytes = Math.Max(0, totalBytes);
            Interlocked.Exchange(ref _totalBytes, completedBytes);
            Interlocked.Exchange(ref _transferredBytes, completedBytes);
            Progress.Replace(_generation, previous, CaptureUnsafe());
        }
    }

    public void BeginProcessing()
    {
        lock (Progress.SyncRoot)
        {
            var previous = CaptureUnsafe();
            Volatile.Write(ref _processedFiles, 0);
            Volatile.Write(ref _processingStarted, 1);
            Volatile.Write(ref _downloadStatus, (int)TransferStatus.Decompressing);
            Progress.Replace(_generation, previous, CaptureUnsafe());
        }
    }

    public void MarkFileProcessed()
        => MarkFileProcessed(transferred: false);

    internal void MarkFileProcessed(bool transferred)
    {
        lock (Progress.SyncRoot)
        {
            var previous = CaptureUnsafe();
            if (transferred)
                Interlocked.Increment(ref _transferredFiles);
            Interlocked.Increment(ref _processedFiles);
            Progress.Replace(_generation, previous, CaptureUnsafe());
        }
    }

    internal void CompleteDirectDownload()
    {
        lock (Progress.SyncRoot)
        {
            var previous = CaptureUnsafe();
            Interlocked.Increment(ref _transferredFiles);
            Interlocked.Increment(ref _processedFiles);
            Volatile.Write(ref _downloadStatus, (int)TransferStatus.Completed);
            Progress.Replace(_generation, previous, CaptureUnsafe());
        }
    }

    internal void ReportServerBackoff(TimeSpan? wait, TransferStatus resumedStatus = TransferStatus.Downloading)
    {
        DateTime? retryAtUtc = wait is { } delay ? DateTime.UtcNow + delay : null;
        SetStageAndRetry(retryAtUtc.HasValue ? TransferStatus.WaitingForServer : resumedStatus, retryAtUtc);
    }

    internal void SetStageAndRetry(TransferStatus status, DateTime? retryAtUtc)
    {
        lock (Progress.SyncRoot)
        {
            var ticks = retryAtUtc?.Ticks ?? 0;
            if (_downloadStatus == (int)status && _retryAtUtcTicks == ticks)
                return;

            var previous = CaptureUnsafe();
            Interlocked.Exchange(ref _retryAtUtcTicks, ticks);
            Volatile.Write(ref _downloadStatus, (int)status);
            Progress.Replace(_generation, previous, CaptureUnsafe());
        }
    }

    internal FileDownloadSnapshot GetSnapshot()
    {
        lock (Progress.SyncRoot)
            return CaptureUnsafe();
    }

    private FileDownloadSnapshot CaptureUnsafe()
        => new((TransferStatus)_downloadStatus, _totalBytes, _totalFiles, _transferredBytes,
            _networkBytes, _transferredFiles, _processedFiles, _processingStarted != 0, _retryAtUtcTicks);

    private void Set(ref int field, int value)
    {
        lock (Progress.SyncRoot)
        {
            if (field == value)
                return;
            var previous = CaptureUnsafe();
            Volatile.Write(ref field, value);
            Progress.Replace(_generation, previous, CaptureUnsafe());
        }
    }

    private void Set(ref long field, long value)
    {
        lock (Progress.SyncRoot)
        {
            if (field == value)
                return;
            var previous = CaptureUnsafe();
            Interlocked.Exchange(ref field, value);
            Progress.Replace(_generation, previous, CaptureUnsafe());
        }
    }
}