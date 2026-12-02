using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.UI;

internal sealed class DownloadUiState : DisposableMediatorSubscriberBase
{
    private readonly ConcurrentDictionary<string, DownloadUiTrackedEntry> _currentDownloads = new(StringComparer.Ordinal);
    private readonly DownloadUiNotificationController _notificationController;
    private readonly PairManager _pairManager;
    private readonly ConcurrentDictionary<string, UploadUiTrackedEntry> _uploadingPlayers = new(StringComparer.Ordinal);
    private long _downloadRevision;

    public DownloadUiState(
        ILogger<DownloadUiState> logger,
        LightlessMediator mediator,
        PairManager pairManager,
        DownloadUiNotificationController notificationController)
        : base(logger, mediator)
    {
        _pairManager = pairManager;
        _notificationController = notificationController;

        Mediator.Subscribe<DownloadStartedMessage>(this, OnDownloadStarted);
        Mediator.Subscribe<DownloadFinishedMessage>(this, OnDownloadFinished);
        Mediator.Subscribe<DownloadClearedMessage>(this, OnDownloadCleared);
        Mediator.Subscribe<PlayerUploadingMessage>(this, OnPlayerUploading);
    }

    public bool HasDownloads => !_currentDownloads.IsEmpty;
    public bool HasActiveDownloads => HasDownloads
        && _currentDownloads.Any(static entry => entry.Value.Progress.GetSnapshot().StatusCount > 0);
    public long DownloadRevision => Interlocked.Read(ref _downloadRevision);
    public bool HasTrackedUploads => !_uploadingPlayers.IsEmpty;

    public IEnumerable<KeyValuePair<string, DownloadUiTrackedEntry>> EnumerateDownloads()
        => _currentDownloads;

    public IEnumerable<UploadUiTrackedEntry> EnumerateUploadingPlayers()
        => _uploadingPlayers.Values;

    public void PruneInvalidTrackedActors()
    {
        PruneInvalidDownloads();
        PruneInvalidUploads();
    }

    public DownloadProgressMetrics GetDownloadTotals()
    {
        DownloadProgressMetrics totals = default;
        foreach (var (_, transfer) in _currentDownloads)
            totals.Add(transfer.Progress.GetSnapshot().Metrics);
        return totals;
    }

    public void RemoveUploadingPlayer(string uploadKey)
        => _uploadingPlayers.TryRemove(uploadKey, out _);

    public GameObjectHandler? ResolveCurrentHandler(string? ownerKey, GameObjectHandler? fallback)
        => !string.IsNullOrWhiteSpace(ownerKey)
            ? _pairManager.GetActiveGameObjectHandler(ownerKey) ?? fallback
            : fallback;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ResetDownloads();
            _uploadingPlayers.Clear();
        }

        base.Dispose(disposing);
    }

    private void OnDownloadStarted(DownloadStartedMessage msg)
    {
        _currentDownloads[msg.DownloadKey] = new(msg.DownloadKey, msg.Handler, msg.OwnerKey, msg.DisplayName, msg.DownloadStatus, msg.Progress);
        Interlocked.Increment(ref _downloadRevision);
        _notificationController.MarkPending();
    }

    private void OnDownloadFinished(DownloadFinishedMessage msg)
    {
        if (_currentDownloads.TryRemove(msg.DownloadKey, out _))
            Interlocked.Increment(ref _downloadRevision);
        if (_currentDownloads.IsEmpty)
        {
            _notificationController.DismissIfNeeded();
        }
    }

    private void OnDownloadCleared(DownloadClearedMessage _)
    {
        ResetDownloads();
        _notificationController.DismissIfNeeded();
    }

    private void ResetDownloads()
    {
        _currentDownloads.Clear();
        Interlocked.Increment(ref _downloadRevision);
    }

    private void OnPlayerUploading(PlayerUploadingMessage msg)
    {
        if (msg.IsUploading)
        {
            _uploadingPlayers[msg.UploadKey] = new UploadUiTrackedEntry(msg.UploadKey, msg.OwnerKey, msg.Handler);
        }
        else
        {
            _uploadingPlayers.TryRemove(msg.UploadKey, out _);
        }
    }

    private void PruneInvalidDownloads()
    {
        if (_currentDownloads.IsEmpty)
        {
            return;
        }

        foreach (var entry in _currentDownloads)
        {
            if (entry.Value.Progress.GetSnapshot().StatusCount > 0 || !_currentDownloads.TryRemove(entry))
                continue;

            Interlocked.Increment(ref _downloadRevision);
        }
    }

    private void PruneInvalidUploads()
    {
        if (_uploadingPlayers.IsEmpty)
        {
            return;
        }

        foreach (var upload in _uploadingPlayers.Values)
        {
            if (!string.IsNullOrWhiteSpace(upload.OwnerKey))
            {
                if (_pairManager.GetActiveGameObjectHandler(upload.OwnerKey) is not null)
                {
                    continue;
                }

                _uploadingPlayers.TryRemove(upload.UploadKey, out _);
                continue;
            }

            if (IsValidHandler(upload.Handler))
            {
                continue;
            }

            _uploadingPlayers.TryRemove(upload.UploadKey, out _);
        }
    }

    private static bool IsValidHandler(GameObjectHandler? handler)
        => handler is not null && handler.Address != IntPtr.Zero && handler.GetGameObject() != null;
}
