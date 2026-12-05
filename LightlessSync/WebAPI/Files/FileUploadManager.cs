using Dalamud.Interface;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Files;
using LightlessSync.API.Dto.User;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI;
using LightlessSync.UI.Models;
using LightlessSync.WebAPI.Files.Models;
using LightlessSync.WebAPI.Routing;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

internal sealed class MissingLocalUploadFilesException(IReadOnlyCollection<string> hashes)
    : IOException($"Upload requires {hashes.Count} files that are missing from the local cache")
{
    public IReadOnlyCollection<string> Hashes { get; } = hashes;
}

internal enum FileTransferStatus
{
    Ready,
    Invalid,
    Missing,
    Forbidden,
    Oversized,
    Failed
}

public sealed class FileUploadManager : DisposableMediatorSubscriberBase
{
    internal readonly record struct UploadMetrics(int TotalUploads, int DoneUploads, long TransferredBytes, long TotalBytes)
    {
        public bool HasUploads => TotalUploads > 0 || TotalBytes > 0;
    }

    private const string _binaryContentType = "application/octet-stream";
    private const int _minAscfUploadChunkSize = 256 * 1024;
    private const int _defaultAscfUploadChunkSize = 4 * 1024 * 1024;
    private const int _maxChunkUploadSessionAttempts = 2;
    private const int _maxChunkUploadChunkAttempts = 2;
    private static readonly TimeSpan _maxChunkRetryWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _oversizedUploadNotificationCooldown = TimeSpan.FromMinutes(5);

    private readonly FileCacheManager _fileDbManager;
    private readonly IpcManager _ipcManager;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly ConcurrentDictionary<(Guid ConnectionId, string Hash), DateTime> _verifiedUploadedHashes = new();
    private readonly Dictionary<string, DateTime> _notifiedOversizedUploadHashes = new(StringComparer.Ordinal);
    private readonly Lock _currentUploadsLock = new();
    private readonly Lock _oversizedUploadNotificationLock = new();
    private readonly Lock _uploadThrottleLock = new();
    private UploadThrottle? _uploadThrottle;
    private readonly List<FileTransfer> _currentUploads = [];
    private CancellationTokenSource? _uploadCancellationTokenSource;

    public FileUploadManager(ILogger<FileUploadManager> logger, LightlessMediator mediator,
        LightlessConfigService lightlessConfigService,
        FileTransferOrchestrator orchestrator, FileCacheManager fileDbManager, IpcManager ipcManager) : base(logger,
        mediator)
    {
        _lightlessConfigService = lightlessConfigService;
        _orchestrator = orchestrator;
        _fileDbManager = fileDbManager;
        _ipcManager = ipcManager;

        Mediator.Subscribe<DisconnectedMessage>(this, (msg) =>
        {
            Reset();
        });
    }

    public bool IsUploading
    {
        get
        {
            lock (_currentUploadsLock)
            {
                return _uploadCancellationTokenSource is not null;
            }
        }
    }

    private UploadThrottle? GetOrCreateUploadThrottle(out int maxChunkBytes)
    {
        var cfg = _lightlessConfigService.Current;

        if (cfg.UploadSpeedLimitInBytes <= 0)
        {
            maxChunkBytes = 0;
            return null;
        }

        long bytesPerSecLong = cfg.UploadSpeedType switch
        {
            DownloadSpeeds.Bps => cfg.UploadSpeedLimitInBytes,
            DownloadSpeeds.KBps => (long)cfg.UploadSpeedLimitInBytes * 1024L,
            DownloadSpeeds.MBps => (long)cfg.UploadSpeedLimitInBytes * 1024L * 1024L,
            _ => (long)cfg.UploadSpeedLimitInBytes * 1024L * 1024L,
        };

        var bytesPerSec = (int)Math.Clamp(bytesPerSecLong, 1, int.MaxValue);

        maxChunkBytes = Math.Min(Math.Clamp(bytesPerSec / 4, 512, 64 * 1024), bytesPerSec);

        lock (_uploadThrottleLock)
        {
            _uploadThrottle ??= new UploadThrottle(bytesPerSec);
            _uploadThrottle.SetRate(bytesPerSec);
            return _uploadThrottle;
        }
    }

    public List<FileTransfer> GetCurrentUploadsSnapshot()
    {
        lock (_currentUploadsLock)
        {
            return [.. _currentUploads];
        }
    }

    internal UploadMetrics GetCurrentUploadMetrics()
    {
        lock (_currentUploadsLock)
        {
            int doneUploads = 0;
            long transferredBytes = 0;
            long totalBytes = 0;

            foreach (var upload in _currentUploads)
            {
                if (upload.IsTransferred)
                {
                    doneUploads++;
                }

                transferredBytes += upload.Transferred;
                totalBytes += upload.Total;
            }

            return new UploadMetrics(_currentUploads.Count, doneUploads, transferredBytes, totalBytes);
        }
    }

    public async Task DeleteAllFiles()
    {
        FileTransferConnection connection = _orchestrator.GetConnection();

        using HttpResponseMessage response = await _orchestrator
            .SendRequestAsync(connection, HttpMethod.Post,
                LightlessFiles.ServerFilesDeleteAllFullPath(connection.FilesServiceUri))
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task<List<string>> UploadFiles(List<string> hashesToUpload, IProgress<string> progress,
        CancellationToken ct = default)
    {
        var results = await EnsureHashesUploadedAsync(hashesToUpload, [], ct, progress).ConfigureAwait(false);
        return results.Where(static result => result.Value != FileTransferStatus.Ready)
            .Select(static result => result.Key)
            .ToList();
    }

    internal async Task<IReadOnlyDictionary<string, FileTransferStatus>> EnsureHashesUploadedAsync(
        IReadOnlyCollection<string> hashes, IReadOnlyList<UserData> recipients, CancellationToken token,
        IProgress<string>? progress = null, bool trackTransfers = false)
    {
        var requestedHashes = hashes.Where(static hash => !string.IsNullOrWhiteSpace(hash))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var results = new Dictionary<string, FileTransferStatus>(StringComparer.OrdinalIgnoreCase);
        if (requestedHashes.Count == 0)
        {
            return results;
        }

        FileTransferConnection connection = _orchestrator.GetConnection();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, connection.Session.Lifetime);
        var uploadToken = lifetime.Token;
        progress?.Report($"Starting upload for {requestedHashes.Count} files");
        uploadToken.ThrowIfCancellationRequested();
        var filesToUpload = await FilesSend(connection, requestedHashes,
                recipients.Select(static recipient => recipient.UID)
                    .Where(static uid => !string.IsNullOrWhiteSpace(uid))
                    .Distinct(StringComparer.Ordinal)
                    .ToList(), uploadToken)
            .ConfigureAwait(false);
        uploadToken.ThrowIfCancellationRequested();

        var requestedSet = requestedHashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uploads = new Dictionary<string, (UploadFileDto File, UploadFileTransfer? Transfer)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in filesToUpload.Where(static file => !string.IsNullOrWhiteSpace(file.Hash))
                     .DistinctBy(static file => file.Hash, StringComparer.OrdinalIgnoreCase))
        {
            if (!requestedSet.Contains(file.Hash))
            {
                continue;
            }

            if (file.IsForbidden)
            {
                if (AddForbiddenUploadTransfer(file, connection))
                {
                    await NotifyForbiddenUpload(file).ConfigureAwait(false);
                }

                results[file.Hash] = FileTransferStatus.Forbidden;
                continue;
            }

            uploads.Add(file.Hash, (file, null));
        }

        foreach (var hash in requestedHashes)
        {
            if (results.ContainsKey(hash) || uploads.ContainsKey(hash))
            {
                continue;
            }

            RecordUploadedHash(connection, hash);
            results[hash] = FileTransferStatus.Ready;
        }

        foreach (var (hash, upload) in uploads.ToList())
        {
            var cacheEntry = _fileDbManager.GetFileCacheByHash(hash);
            if (cacheEntry is null || !File.Exists(cacheEntry.ResolvedFilepath))
            {
                uploads.Remove(hash);
                results[hash] = FileTransferStatus.Missing;
                continue;
            }

            if (trackTransfers)
            {
                var transfer = new UploadFileTransfer(upload.File)
                {
                    LocalFile = cacheEntry.ResolvedFilepath, Total = new FileInfo(cacheEntry.ResolvedFilepath).Length
                };
                lock (_currentUploadsLock)
                {
                    if (_uploadCancellationTokenSource?.Token == token && !token.IsCancellationRequested)
                    {
                        _currentUploads.Add(transfer);
                        uploads[hash] = (upload.File, transfer);
                    }
                }
            }
        }

        var parallelUploads = Math.Clamp(_lightlessConfigService.Current.ParallelUploads, 1, 8);
        using SemaphoreSlim uploadSlots = new(parallelUploads, parallelUploads);
        var uploadCount = uploads.Count;
        var nextUpload = 0;
        var uploaded = await Task.WhenAll(uploads.Keys.Select(UploadRequestedFileAsync)).ConfigureAwait(false);
        foreach (var (hash, result) in uploaded)
        {
            results[hash] = result;
        }

        return results;

        async Task<(string Hash, FileTransferStatus Result)> UploadRequestedFileAsync(string hash)
        {
            await uploadSlots.WaitAsync(uploadToken).ConfigureAwait(false);
            try
            {
                uploadToken.ThrowIfCancellationRequested();
                var ordinal = Interlocked.Increment(ref nextUpload);
                progress?.Report($"Uploading file {ordinal}/{uploadCount}. Please wait until the upload is completed.");
                try
                {
                    var result = await UploadFile(connection, hash, uploads[hash].Transfer, uploadToken).ConfigureAwait(false);
                    return (hash, result);
                }
                catch (FileNotFoundException exception)
                {
                    Logger.LogWarning(exception, "[{hash}] Local upload source disappeared before it could be uploaded",
                        hash);
                    return (hash, FileTransferStatus.Missing);
                }
                catch (Exception ex)
                {
                    uploadToken.ThrowIfCancellationRequested();
                    Logger.LogWarning(ex, "[{hash}] File upload failed", hash);
                    return (hash, FileTransferStatus.Failed);
                }
            }
            finally
            {
                uploadSlots.Release();
            }
        }
    }

    internal async Task<IReadOnlySet<string>> EnsureCharacterFilesUploadedAsync(CharacterData data,
        List<UserData> visiblePlayers)
    {
        await UploadFileReplacements(data.FileReplacements, visiblePlayers).ConfigureAwait(false);
        return _orchestrator.GetForbiddenTransferHashes();
    }

    public async Task<PairModDeltaDto> UploadModFiles(PairModDeltaDto data, List<UserData> visiblePlayers,
        CancellationToken cancellationToken = default)
    {
        await UploadFileReplacements(data.FileReplacements, visiblePlayers, cancellationToken).ConfigureAwait(false);
        return new PairModDeltaDto { FileReplacements = CreateAllowedFileReplacementPayload(data.FileReplacements) };
    }

    private async Task UploadFileReplacements(IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> replacements,
        List<UserData> visiblePlayers, CancellationToken cancellationToken = default)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previous;
        lock (_currentUploadsLock)
        {
            previous = _uploadCancellationTokenSource;
            _uploadCancellationTokenSource = source;
            _currentUploads.Clear();
        }

        try
        {
            if (previous is not null)
            {
                Logger.LogDebug("Cancelling superseded upload");
                CancelUpload(previous);
            }

            Logger.LogDebug("Verifying files for {count} object kinds", replacements.Count);

            var unverifiedUploads = GetUnverifiedFiles(replacements);
            if (unverifiedUploads.Count == 0)
            {
                return;
            }

            var results = await EnsureHashesUploadedAsync(
                    unverifiedUploads, visiblePlayers, source.Token, trackTransfers: true)
                .ConfigureAwait(false);
            var missing = results.Where(static result => result.Value == FileTransferStatus.Missing).ToList();
            if (missing.Count > 0)
            {
                throw new MissingLocalUploadFilesException(missing.Select(static result => result.Key).ToList());
            }

            var failed = results.Where(static result => result.Value == FileTransferStatus.Failed).ToList();
            if (failed.Count > 0)
            {
                throw new InvalidOperationException(
                    $"File uploads failed: {string.Join(", ", failed.Select(static result => result.Key))}");
            }

            Logger.LogInformation("File upload complete for {count} object kinds", replacements.Count);
        }
        finally
        {
            lock (_currentUploadsLock)
            {
                if (ReferenceEquals(_uploadCancellationTokenSource, source))
                {
                    _currentUploads.Clear();
                    _uploadCancellationTokenSource = null;
                }
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Reset();
    }

    private async Task<List<UploadFileDto>> FilesSend(
        FileTransferConnection connection,
        List<string> hashes,
        List<string> uids,
        CancellationToken ct)
    {
        if (hashes.Count == 0)
        {
            return [];
        }

        FilesSendDto filesSendDto = new() { FileHashes = hashes, UIDs = uids };
        using var response = await _orchestrator.SendJsonRequestAsync(connection, HttpMethod.Post,
                LightlessFiles.ServerFilesFilesSendFullPath(connection.FilesServiceUri), filesSendDto, ct, HttpCompletionOption.ResponseHeadersRead)
            .ConfigureAwait(false);

        using var buffered = await FileHttpResponseReader.ReadBufferedAsync(response, DownloadPlanDto.MaximumBytes, ct).ConfigureAwait(false);
        return await buffered.ReadJsonAsync<List<UploadFileDto>>(response, $"FilesSend for {hashes.Count} hashes", Logger, ct).ConfigureAwait(false)
            ?? throw new JsonException("FilesSend returned null payload");
    }

    private HashSet<string> GetUnverifiedFiles(IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> fileReplacements)
    {
        HashSet<string> unverified = new(StringComparer.Ordinal);
        var forbiddenHashes = _orchestrator.GetForbiddenTransferHashes();
        var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        FileTransferConnection? connection = null;

        foreach (var replacement in fileReplacements.Values.SelectMany(static replacements => replacements))
        {
            var hash = replacement.Hash;
            if (!string.IsNullOrEmpty(replacement.FileSwapPath) || forbiddenHashes.Contains(hash))
            {
                continue;
            }

            connection ??= _orchestrator.GetConnection();
            if (!_verifiedUploadedHashes.TryGetValue((connection.Id, hash), out var verified) || verified < cutoff)
            {
                unverified.Add(hash);
            }
        }

        return unverified;
    }

    private void RecordUploadedHash(FileTransferConnection connection, string hash)
        => _verifiedUploadedHashes[(connection.Id, hash)] = DateTime.UtcNow;

    private Dictionary<ObjectKind, List<FileReplacementData>> CreateAllowedFileReplacementPayload(
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> fileReplacements)
    {
        var forbiddenHashes = _orchestrator.GetForbiddenTransferHashes();

        return fileReplacements.ToDictionary(
            static kvp => kvp.Key,
            kvp => kvp.Value.Where(replacement => !forbiddenHashes.Contains(replacement.Hash)).ToList());
    }

    private static bool IsOverUploadLimit(
        FileTransferConnection connection,
        long uploadSize,
        out long maxUploadSize)
    {
        maxUploadSize = connection.Capabilities.MaxUploadSizeBytes;
        return maxUploadSize > 0 && uploadSize > maxUploadSize;
    }

    private async Task<FileTransferStatus> BlockOversizedUpload(FileTransferConnection connection, string fileHash, long uploadSize, long maxUploadSize,
        string formatName, Exception? exception)
    {
        var reason = maxUploadSize > 0
            ? $"File too large to upload: {UiSharedService.ByteToString(uploadSize)} > {UiSharedService.ByteToString(maxUploadSize)}"
            : $"File too large to upload: {UiSharedService.ByteToString(uploadSize)}";

        Logger.LogWarning(exception,
            "[{hash}] Blocking {format} upload because it exceeds the server upload size limit: {size} / {limit}",
            fileHash,
            formatName,
            UiSharedService.ByteToString(uploadSize),
            maxUploadSize > 0 ? UiSharedService.ByteToString(maxUploadSize) : "unknown");

        AddForbiddenUploadTransfer(new UploadFileDto { Hash = fileHash, IsForbidden = true, ForbiddenBy = reason }, connection);

        await NotifyOversizedUploadBlocked(fileHash, uploadSize, maxUploadSize).ConfigureAwait(false);
        return FileTransferStatus.Oversized;
    }

    private bool AddForbiddenUploadTransfer(UploadFileDto file, FileTransferConnection connection)
    {
        var newlyForbidden = _orchestrator.AddForbiddenTransfer(new UploadFileTransfer(file)
        {
            LocalFile = _fileDbManager.GetFileCacheByHash(file.Hash)?.ResolvedFilepath ?? string.Empty
        }, connection);

        if (newlyForbidden)
            RecordUploadedHash(connection, file.Hash);
        return newlyForbidden;
    }

    private async Task NotifyOversizedUploadBlocked(string fileHash, long uploadSize, long maxUploadSize)
    {
        if (!ShouldNotifyOversizedUpload(fileHash))
        {
            return;
        }

        var cacheEntry = _fileDbManager.GetFileCacheByHash(fileHash);
        var fileName = GetNotificationFileName(fileHash, cacheEntry);
        var (modText, actions) = await BuildModNotificationContext(cacheEntry).ConfigureAwait(false);

        var sizeText = UiSharedService.ByteToString(uploadSize);
        var limitText = maxUploadSize > 0 ? $" Server limit: {UiSharedService.ByteToString(maxUploadSize)}." : string.Empty;
        Mediator.Publish(new NotificationMessage("Upload blocked: file too large",
            $"{fileName} ({sizeText}){modText} is too large to upload.{limitText} Lightless skipped it so other uploads can continue, nearby pairs may not see the affected mod.",
            NotificationType.Error, TimeSpan.FromSeconds(15), actions));
    }

    private async Task NotifyForbiddenUpload(UploadFileDto file)
    {
        if (!ShouldNotifyOversizedUpload(file.Hash))
        {
            return;
        }

        var cacheEntry = _fileDbManager.GetFileCacheByHash(file.Hash);
        var fileName = GetNotificationFileName(file.Hash, cacheEntry);
        var (modText, actions) = await BuildModNotificationContext(cacheEntry).ConfigureAwait(false);

        var reasonText = string.IsNullOrWhiteSpace(file.ForbiddenBy) ? string.Empty : $" Reason: {file.ForbiddenBy}.";
        Mediator.Publish(new NotificationMessage("Upload rejected by server",
            $"{fileName}{modText} was rejected by the server and will not be uploaded.{reasonText} Nearby pairs may not see the affected mod.",
            NotificationType.Error, TimeSpan.FromSeconds(15), actions));
    }

    private static string GetNotificationFileName(string fileHash, FileCacheEntity? cacheEntry)
    {
        var filePath = cacheEntry?.ResolvedFilepath;
        return string.IsNullOrWhiteSpace(filePath) ? fileHash : Path.GetFileName(filePath);
    }

    private async Task<(string ModText, List<LightlessNotificationAction> Actions)> BuildModNotificationContext(
        FileCacheEntity? cacheEntry)
    {
        var modText = string.Empty;
        List<LightlessNotificationAction> actions = [];

        var modFolder = GetPenumbraModFolder(cacheEntry);
        if (!string.IsNullOrEmpty(modFolder))
        {
            var modName = await _ipcManager.Penumbra.GetModDisplayNameAsync(modFolder).ConfigureAwait(false);
            modText = $" from mod \"{modName ?? modFolder}\"";
            actions.Add(new LightlessNotificationAction
            {
                Id = "open_penumbra",
                Label = "Open in Penumbra",
                Icon = FontAwesomeIcon.ExternalLinkAlt,
                Color = UIColors.Get("LightlessPurple"),
                IsPrimary = true,
                Tooltip = "Opens the mod page in Penumbra",
                OnClick = _ => _ipcManager.Penumbra.OpenModPage(modFolder, modName ?? string.Empty)
            });
        }

        actions.Add(new LightlessNotificationAction
        {
            Id = "dismiss",
            Label = "Close",
            Icon = FontAwesomeIcon.Times,
            Color = UIColors.Get("DimRed"),
            Tooltip = "Dismisses this notification",
            OnClick = n => Mediator.Publish(new LightlessNotificationDismissMessage(n.Id))
        });

        return (modText, actions);
    }

    private static string? GetPenumbraModFolder(FileCacheEntity? cacheEntry)
    {
        var prefixedPath = cacheEntry?.PrefixedFilePath;
        if (string.IsNullOrEmpty(prefixedPath) ||
            !prefixedPath.StartsWith(FileCacheManager.PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var remainder = prefixedPath[FileCacheManager.PenumbraPrefix.Length..].TrimStart('\\', '/');
        var separatorIndex = remainder.IndexOfAny(['\\', '/']);
        return separatorIndex > 0 ? remainder[..separatorIndex] : null;
    }

    public Task TestSizeLimitNotification()
    {
        return TestUploadNotification(false);
    }

    public Task TestForbiddenUploadNotification()
    {
        return TestUploadNotification(true);
    }

    private async Task TestUploadNotification(bool forbidden)
    {
        try
        {
            var entry = GetRandomPenumbraCacheFileForTest();
            if (entry is null)
            {
                return;
            }

            if (forbidden)
            {
                await NotifyForbiddenUpload(new UploadFileDto
                    {
                        Hash = entry.Hash, IsForbidden = true, ForbiddenBy = "Debug test rejection"
                    })
                    .ConfigureAwait(false);
                return;
            }

            var fileSize = File.Exists(entry.ResolvedFilepath) ? new FileInfo(entry.ResolvedFilepath).Length : 0;
            await NotifyOversizedUploadBlocked(entry.Hash, fileSize, _orchestrator.MaxUploadSizeBytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Upload notification test failed");
        }
    }

    private FileCacheEntity? GetRandomPenumbraCacheFileForTest()
    {
        var penumbraFiles = _fileDbManager.GetAllFileCaches()
            .Where(e => e.PrefixedFilePath.StartsWith(FileCacheManager.PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (penumbraFiles.Count == 0)
        {
            Mediator.Publish(new NotificationMessage("Notification test",
                "No Penumbra-sourced files found in the local file cache.", NotificationType.Warning,
                TimeSpan.FromSeconds(5)));
            return null;
        }

        var entry = penumbraFiles[Random.Shared.Next(penumbraFiles.Count)];
        lock (_oversizedUploadNotificationLock)
        {
            _notifiedOversizedUploadHashes.Remove(entry.Hash);
        }

        return entry;
    }

    private bool ShouldNotifyOversizedUpload(string fileHash)
    {
        var now = DateTime.UtcNow;
        lock (_oversizedUploadNotificationLock)
        {
            if (_notifiedOversizedUploadHashes.TryGetValue(fileHash, out var lastNotification) &&
                now - lastNotification < _oversizedUploadNotificationCooldown)
            {
                return false;
            }

            _notifiedOversizedUploadHashes[fileHash] = now;
            return true;
        }
    }

    private void Reset()
    {
        CancellationTokenSource? source;
        lock (_currentUploadsLock)
        {
            source = _uploadCancellationTokenSource;
            _uploadCancellationTokenSource = null;
            _currentUploads.Clear();
        }

        CancelUpload(source);

        _verifiedUploadedHashes.Clear();
    }

    private static void CancelUpload(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task<FileTransferStatus> UploadFile(
        FileTransferConnection connection,
        string fileHash,
        UploadFileTransfer? trackedUpload,
        CancellationToken uploadToken)
    {
        uploadToken.ThrowIfCancellationRequested();

        if (connection.Capabilities.SupportsAscfUpload)
        {
            try
            {
                using var ascfFile = await _fileDbManager
                    .PrepareAscfUploadAsync(fileHash, uploadToken)
                    .ConfigureAwait(false);
                UpdateTrackedUploadTotal(trackedUpload, ascfFile.Length);
                if (IsOverUploadLimit(connection, ascfFile.Length, out var maxUploadSize))
                {
                    Logger.LogWarning(
                        "[{hash}] Skipping .ascf upload because {size} exceeds server upload limit {limit}; using wrapped LZ4 upload",
                        fileHash, UiSharedService.ByteToString(ascfFile.Length),
                        UiSharedService.ByteToString(maxUploadSize));
                }
                else
                {
                    Logger.LogInformation("[{hash}] Uploading {size} as .ascf", fileHash,
                        UiSharedService.ByteToString(ascfFile.Length));
                    await UploadAscfWithTransportFallback(connection, ascfFile, fileHash, trackedUpload, uploadToken)
                        .ConfigureAwait(false);
                    RecordUploadedHash(connection, fileHash);
                    return FileTransferStatus.Ready;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ShouldFallbackToWrappedUpload(ex))
            {
                Logger.LogWarning("[{hash}] .ascf upload cannot be used ({type}: {message}); using wrapped LZ4 upload",
                    fileHash, ex.GetType().Name, ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException($".ascf upload failed for {fileHash}.", ex);
            }
        }

        using var compressedFile = await _fileDbManager
            .PrepareCompressedUploadAsync(fileHash, uploadToken)
            .ConfigureAwait(false);
        UpdateTrackedUploadTotal(trackedUpload, compressedFile.Length);
        if (IsOverUploadLimit(connection, compressedFile.Length, out var compressedMaxUploadSize))
        {
            return await BlockOversizedUpload(connection, fileHash, compressedFile.Length, compressedMaxUploadSize, "wrapped LZ4", null)
                .ConfigureAwait(false);
        }

        Logger.LogInformation("[{hash}] Uploading {size} as wrapped LZ4", fileHash,
            UiSharedService.ByteToString(compressedFile.Length));
        try
        {
            await UploadWrappedFile(connection, compressedFile, fileHash, trackedUpload, uploadToken).ConfigureAwait(false);
            return FileTransferStatus.Ready;
        }
        catch (Exception ex) when (IsOversizedUploadRejection(ex))
        {
            var maxUploadSize = connection.Capabilities.MaxUploadSizeBytes;
            return await BlockOversizedUpload(connection, fileHash, compressedFile.Length, maxUploadSize, "wrapped LZ4", ex)
                .ConfigureAwait(false);
        }
    }

    private async Task UploadAscfWithTransportFallback(
        FileTransferConnection connection,
        FileCacheManager.PreparedUpload ascfFile,
        string fileHash,
        UploadFileTransfer? trackedUpload,
        CancellationToken uploadToken)
    {
        var chunkSize = GetAscfUploadChunkSize(connection);
        var chunked = connection.Capabilities.SupportsAscfChunkUpload && ascfFile.Length > chunkSize;
        await UploadWithAlternativeTransportAsync(fileHash, ascf: true,
            munged => chunked
                ? UploadAscfFileChunked(connection, ascfFile, fileHash, chunkSize, munged, trackedUpload, uploadToken)
                : UploadAscfFileStream(connection, ascfFile, fileHash, munged, trackedUpload, uploadToken))
            .ConfigureAwait(false);
    }

    private static int GetAscfUploadChunkSize(FileTransferConnection connection)
    {
        var advertised = connection.Capabilities.AscfUploadChunkSizeBytes;
        return Math.Clamp(advertised > 0 ? advertised : _defaultAscfUploadChunkSize, _minAscfUploadChunkSize,
            _defaultAscfUploadChunkSize);
    }

    private async Task UploadAscfFileStream(
        FileTransferConnection connection,
        FileCacheManager.PreparedUpload ascfFile,
        string fileHash,
        bool munged,
        UploadFileTransfer? trackedUpload,
        CancellationToken uploadToken)
    {
        using var streamContent = CreateUploadContent(ascfFile.OpenRead(), munged, trackedUpload);

        var uploadUri = munged
            ? LightlessFiles.ServerFilesUploadAscfMunged(connection.FilesServiceUri, ascfFile.Hash)
            : LightlessFiles.ServerFilesUploadAscfFullPath(connection.FilesServiceUri, ascfFile.Hash);

        await SendUploadContentAsync(connection, uploadUri, streamContent, fileHash, "ASCF", uploadToken)
            .ConfigureAwait(false);
    }

    private async Task UploadAscfFileChunked(
        FileTransferConnection connection,
        FileCacheManager.PreparedUpload ascfFile,
        string fileHash,
        int chunkSize,
        bool munged, UploadFileTransfer? trackedUpload, CancellationToken uploadToken)
    {
        for (var sessionAttempt = 1; sessionAttempt <= _maxChunkUploadSessionAttempts; sessionAttempt++)
        {
            var uploadId = Guid.NewGuid();
            try
            {
                Logger.LogInformation(
                    "[{hash}] Uploading {size} as .ascf chunks (chunkSize={chunkSize}, uploadId={uploadId})", fileHash,
                    UiSharedService.ByteToString(ascfFile.Length), UiSharedService.ByteToString(chunkSize), uploadId);
                for (long offset = 0; offset < ascfFile.Length; offset += chunkSize)
                {
                    var chunkLength = (int)Math.Min(chunkSize, ascfFile.Length - offset);
                    for (var attempt = 1; attempt <= _maxChunkUploadChunkAttempts; attempt++)
                    {
                        try
                        {
                            await UploadAscfChunk(connection, ascfFile, fileHash, uploadId, offset, chunkLength, munged,
                                    trackedUpload, uploadToken)
                                .ConfigureAwait(false);
                            break;
                        }
                        catch (Exception ex) when (attempt < _maxChunkUploadChunkAttempts && ShouldRetryAscfChunkUpload(ex))
                        {
                            var delay = ex is ServiceRateLimitException limited
                                ? limited.RetryAfter
                                : DownloadBackoff.FullJitter(attempt - 1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
                            Logger.LogWarning("[{hash}] .ascf chunk upload failed at {offset}: {message}. Retrying in {delay}",
                                fileHash, offset, ex.Message, delay);
                            await Task.Delay(delay, uploadToken).ConfigureAwait(false);
                        }
                    }
                }

                return;
            }
            catch (Exception ex) when (sessionAttempt < _maxChunkUploadSessionAttempts && ShouldRestartAscfChunkUpload(ex))
            {
                Logger.LogWarning("[{hash}] .ascf chunk upload session {uploadId} failed: {message}. Restarting session",
                    fileHash, uploadId, ex.Message);
            }
        }
    }

    private async Task UploadAscfChunk(
        FileTransferConnection connection,
        FileCacheManager.PreparedUpload ascfFile,
        string fileHash,
        Guid uploadId,
        long offset,
        int chunkLength,
        bool munged, UploadFileTransfer? trackedUpload, CancellationToken uploadToken)
    {
        using var streamContent = CreateUploadContent(ascfFile.OpenRead(offset),
            munged,
            trackedUpload, offset, ascfFile.Length, chunkLength);

        var uploadUri = munged
            ? LightlessFiles.ServerFilesUploadAscfChunkMunged(connection.FilesServiceUri, ascfFile.Hash, uploadId, offset,
                ascfFile.Length)
            : LightlessFiles.ServerFilesUploadAscfChunkFullPath(connection.FilesServiceUri, ascfFile.Hash, uploadId, offset,
                ascfFile.Length);

        await SendUploadContentAsync(connection, uploadUri, streamContent, fileHash, "ASCF chunk", uploadToken)
            .ConfigureAwait(false);
    }

    private void UpdateTrackedUploadTotal(UploadFileTransfer? trackedUpload, long total)
    {
        if (trackedUpload is null)
            return;

        lock (_currentUploadsLock)
            trackedUpload.Total = total;
    }

    private async Task UploadWrappedFile(
        FileTransferConnection connection,
        FileCacheManager.PreparedUpload compressedFile,
        string fileHash,
        UploadFileTransfer? trackedUpload,
        CancellationToken uploadToken)
    {
        await UploadWithAlternativeTransportAsync(fileHash, ascf: false,
            munged => UploadWrappedFileStream(connection, compressedFile, fileHash, munged, trackedUpload, uploadToken))
            .ConfigureAwait(false);
        RecordUploadedHash(connection, fileHash);
    }

    private async Task UploadWithAlternativeTransportAsync(string fileHash, bool ascf, Func<bool, Task> upload)
    {
        var munged = _lightlessConfigService.Current.UseAlternativeFileUpload;
        try
        {
            await upload(munged).ConfigureAwait(false);
        }
        catch (Exception ex) when (!munged && ex is not OperationCanceledException
            && !(ascf ? ShouldFallbackToWrappedUpload(ex) : IsOversizedUploadRejection(ex))
            && ex is not HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                or HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests })
        {
            Logger.LogWarning("[{hash}] {format} upload failed with {type}: {message}. Trying alternative file upload",
                fileHash, ascf ? "ASCF" : "wrapped LZ4", ex.GetType().Name, ex.Message);
            await upload(true).ConfigureAwait(false);
        }
    }

    private async Task UploadWrappedFileStream(
        FileTransferConnection connection,
        FileCacheManager.PreparedUpload compressedFile,
        string fileHash,
        bool munged,
        UploadFileTransfer? trackedUpload,
        CancellationToken uploadToken)
    {
        using var streamContent = CreateUploadContent(compressedFile.OpenRead(), munged, trackedUpload);

        var uploadUri = munged
            ? LightlessFiles.ServerFilesUploadMunged(connection.FilesServiceUri, fileHash)
            : LightlessFiles.ServerFilesUploadFullPath(connection.FilesServiceUri, fileHash);

        await SendUploadContentAsync(connection, uploadUri, streamContent, fileHash, "wrapped LZ4", uploadToken)
            .ConfigureAwait(false);
    }

    private UploadContent CreateUploadContent(Stream uploadStream, bool munged, UploadFileTransfer? trackedUpload,
        long uploadedBase = 0, long? totalOverride = null, long? contentLength = null)
    {
        var throttle = GetOrCreateUploadThrottle(out var maxChunkBytes);
        var streamContent = new UploadContent(uploadStream, contentLength ?? uploadStream.Length - uploadStream.Position,
            munged, throttle, maxChunkBytes, CreateUploadProgress(trackedUpload, uploadedBase, totalOverride));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue(_binaryContentType);
        return streamContent;
    }

    private async Task SendUploadContentAsync(
        FileTransferConnection connection,
        Uri uploadUri,
        HttpContent streamContent,
        string fileHash,
        string formatName,
        CancellationToken uploadToken)
    {
        using var response = await _orchestrator
            .SendRequestStreamAsync(connection, HttpMethod.Post, uploadUri, streamContent, uploadToken)
            .ConfigureAwait(false);
        Logger.LogDebug("[{hash}] {format} upload Status: {status}", fileHash, formatName, response.StatusCode);

        await EnsureUploadSuccessAsync(response, fileHash, uploadToken).ConfigureAwait(false);
    }

    private static bool ShouldFallbackToWrappedUpload(Exception ex)
    {
        if (IsOversizedUploadRejection(ex))
        {
            return true;
        }

        if (ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed })
        {
            return true;
        }

        return ex.InnerException != null && ShouldFallbackToWrappedUpload(ex.InnerException);
    }

    private static bool ShouldRestartAscfChunkUpload(Exception ex)
    {
        return ex is HttpRequestException { StatusCode: HttpStatusCode.Conflict } ||
               (ex.InnerException is { } inner && ShouldRestartAscfChunkUpload(inner));
    }

    private static bool ShouldRetryAscfChunkUpload(Exception ex)
    {
        if (ex is ServiceRateLimitException limited)
            return limited.RetryAfter <= _maxChunkRetryWait;

        return ex is not OperationCanceledException &&
               (ex is IOException ||
                ex is HttpRequestException
                {
                    StatusCode: null
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout
                } ||
                (ex.InnerException is { } inner && ShouldRetryAscfChunkUpload(inner)));
    }

    private static bool IsOversizedUploadRejection(Exception ex)
    {
        return ex is HttpRequestException { StatusCode: HttpStatusCode.RequestEntityTooLarge } ||
               (ex.InnerException is { } inner && IsOversizedUploadRejection(inner));
    }

    private Action<long, long>? CreateUploadProgress(UploadFileTransfer? trackedUpload, long uploadedBase = 0,
        long? totalOverride = null)
    {
        if (trackedUpload is null)
        {
            return null;
        }

        return (uploaded, size) =>
        {
            lock (_currentUploadsLock)
            {
                var total = totalOverride ?? size;
                trackedUpload.Total = total;
                trackedUpload.Transferred = Math.Min(total, uploadedBase + uploaded);
            }
        };
    }

    private async Task EnsureUploadSuccessAsync(HttpResponseMessage response, string fileHash, CancellationToken uploadToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new ServiceRateLimitException(ServiceRateLimitException.ReadRetryAfter(response.Headers.RetryAfter));

        string responseBody;
        try
        {
            using HttpContent buffered = await FileHttpResponseReader.ReadBufferedAsync(response, DownloadPlanDto.MaximumBytes, uploadToken).ConfigureAwait(false);
            responseBody = await buffered.ReadAsStringAsync(uploadToken).ConfigureAwait(false);
        }
        catch (Exception) when (!uploadToken.IsCancellationRequested)
        {
            responseBody = string.Empty;
        }

        var detail = FileHttpResponseDiagnostics.TrimBody(responseBody);
        Logger.LogWarning("[{hash}] Upload returned HTTP {status}: {body}", fileHash, response.StatusCode, detail);
        var status = response.StatusCode == HttpStatusCode.BadRequest &&
                     responseBody.Contains("totalSize is invalid", StringComparison.OrdinalIgnoreCase)
            ? HttpStatusCode.RequestEntityTooLarge
            : response.StatusCode;
        throw new HttpRequestException($"Upload returned HTTP {response.StatusCode}: {detail}", null, status);
    }

    private sealed class UploadThrottle
    {
        private readonly Lock _lockObj = new();
        private int _bytesPerSec;
        private double _tokens;
        private double _capacity;
        private long _lastTicks;

        public UploadThrottle(int bytesPerSec)
        {
            SetRate(bytesPerSec);
        }

        public void SetRate(int bytesPerSec)
        {
            lock (_lockObj)
            {
                int resolvedRate = Math.Max(0, bytesPerSec);
                if (_bytesPerSec == resolvedRate)
                    return;

                RefillLocked();
                _bytesPerSec = resolvedRate;
                _capacity = _bytesPerSec;
                _tokens = Math.Min(_tokens, _capacity);
            }
        }

        public async ValueTask WaitAsync(int bytes, CancellationToken ct)
        {
            if (bytes <= 0)
            {
                return;
            }

            int remaining = bytes;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                TimeSpan delay;
                lock (_lockObj)
                {
                    if (_bytesPerSec <= 0)
                    {
                        return;
                    }

                    RefillLocked();

                    int requested = Math.Min(remaining, _bytesPerSec);
                    if (_tokens >= requested)
                    {
                        _tokens -= requested;
                        remaining -= requested;
                        continue;
                    }

                    var deficit = requested - _tokens;
                    delay = TimeSpan.FromSeconds(deficit / (double)_bytesPerSec);
                }

                if (delay < TimeSpan.FromMilliseconds(1))
                    delay = TimeSpan.FromMilliseconds(1);

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }

        private void RefillLocked()
        {
            var now = Stopwatch.GetTimestamp();
            var elapsedSeconds = (now - _lastTicks) / (double)Stopwatch.Frequency;
            if (elapsedSeconds <= 0)
            {
                return;
            }

            _lastTicks = now;
            _tokens = Math.Min(_capacity, _tokens + elapsedSeconds * _bytesPerSec);
        }
    }

    private sealed class UploadContent(
        Stream source,
        long length,
        bool munged,
        UploadThrottle? throttle,
        int maxChunkBytes,
        Action<long, long>? progress) : HttpContent
    {
        private const int _bufferSize = 81920;
        private readonly int _readSize = throttle is null ? _bufferSize : Math.Max(1, maxChunkBytes);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return SerializeToStreamAsync(stream, context, CancellationToken.None);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(_readSize);
            long uploaded = 0;
            try
            {
                while (uploaded < length)
                {
                    var count = (int)Math.Min(_readSize, length - uploaded);
                    var read = await source.ReadAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new EndOfStreamException($"Upload source ended after {uploaded} of {length} bytes.");
                    }

                    if (munged)
                    {
                        FileDownloadManager.MungeBuffer(buffer.AsSpan(0, read));
                    }

                    if (throttle is not null)
                    {
                        await throttle.WaitAsync(read, cancellationToken).ConfigureAwait(false);
                    }

                    uploaded += read;
                    progress?.Invoke(uploaded, length);
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override bool TryComputeLength(out long computedLength)
        {
            computedLength = length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                source.Dispose();
            }

            base.Dispose(disposing);
        }
    }

}
