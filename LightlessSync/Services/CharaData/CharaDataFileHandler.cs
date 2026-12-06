using K4os.Compression.LZ4.Legacy;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Models;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Buffers;

namespace LightlessSync.Services;

internal sealed class CharaDataFileHandler
{
    private const int McdfCopyBufferSize = 81920;

    private readonly FileCacheManager _fileCacheManager;
    private readonly FileDownloadManager _fileDownloadManager;
    private readonly FileUploadManager _fileUploadManager;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly GposeActorService _gposeActors;
    private readonly ILogger<CharaDataFileHandler> _logger;
    private readonly PlayerDataFactory _playerDataFactory;
    private readonly CharacterSyncAlgebra _syncAlgebra;
    private readonly NotificationService _notificationService;

    public CharaDataFileHandler(ILogger<CharaDataFileHandler> logger, FileDownloadManager fileDownloadManager, FileUploadManager fileUploadManager, FileCacheManager fileCacheManager,
        GposeActorService gposeActors, GameObjectHandlerFactory gameObjectHandlerFactory,
        PlayerDataFactory playerDataFactory, CharacterSyncAlgebra syncAlgebra, NotificationService notificationService)
    {
        _fileDownloadManager = fileDownloadManager;
        _logger = logger;
        _fileUploadManager = fileUploadManager;
        _fileCacheManager = fileCacheManager;
        _gposeActors = gposeActors;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _playerDataFactory = playerDataFactory;
        _syncAlgebra = syncAlgebra;
        _notificationService = notificationService;
    }

    public void ComputeMissingFiles(CharaDataDownloadDto charaDataDownloadDto, out Dictionary<string, string> modPaths, out List<FileReplacementData> missingFiles)
    {
        modPaths = [];
        missingFiles = [];
        Dictionary<string, string> hashesByPath = new(StringComparer.Ordinal);
        foreach (var file in charaDataDownloadDto.FileGamePaths)
            hashesByPath[file.GamePath] = file.HashOrFileSwap;
        foreach (var swap in charaDataDownloadDto.FileSwaps)
        {
            hashesByPath.Remove(swap.GamePath);
            modPaths[swap.GamePath] = swap.HashOrFileSwap;
        }

        foreach (var group in hashesByPath.GroupBy(static file => file.Value, static file => file.Key, StringComparer.OrdinalIgnoreCase))
        {
            var file = new FileReplacementData { Hash = group.Key, GamePaths = [.. group] };
            if (!TryMapLocalFile(file, modPaths))
                missingFiles.Add(file);
        }
    }

    private bool TryMapLocalFile(FileReplacementData file, Dictionary<string, string> paths)
    {
        if (_fileDownloadManager.FindLocalDownload(file) is not { } localPath)
            return false;
        foreach (var gamePath in file.GamePaths)
            paths[gamePath] = localPath;
        return true;
    }

    public async Task<CharacterData> CreatePlayerData(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var actor = await _gposeActors.GetLocalActorAsync().ConfigureAwait(false);
        if (actor == null)
            throw new InvalidOperationException("The local character is unavailable. Wait for the character to finish loading and try again.");

        using var tempHandler = await _gameObjectHandlerFactory.CreateAsync(ObjectKind.Player,
            () => _gposeActors.ResolveAddress(actor.Value), isPlayerRelated: false).ConfigureAwait(false);
        var capture = await _playerDataFactory.CapturePlayerAsync(tempHandler, token).ConfigureAwait(false);

        return ProjectPlayerData(_syncAlgebra, capture);
    }

    internal static CharacterData ProjectPlayerData(CharacterSyncAlgebra syncAlgebra, LocalFullCaptureResult capture)
    {
        var data = syncAlgebra.ExportFull(capture.Snapshot);

        data.PulsarData = null; // CharaData shouldn't save Pulsar playback data

        if (data.FileReplacements.TryGetValue(ObjectKind.Player, out var playerData) && playerData is not null)
        {
            foreach (var replacement in playerData)
            {
                replacement.GamePaths = [.. replacement.GamePaths.Where(FileReplacementFormatPolicy.IsSupportedCharacterDataPath)];
            }

            playerData.RemoveAll(static replacement => replacement.GamePaths.Length == 0);
        }

        return data;
    }

    public async Task DownloadFilesAsync(GameObjectHandler tempHandler, List<FileReplacementData> missingFiles, Dictionary<string, string> modPaths, CancellationToken token)
    {
        var result = await _fileDownloadManager.DownloadFiles(tempHandler, missingFiles, token).ConfigureAwait(false);
        if (result.FailureKind == DownloadExecutionFailureKind.StorageUnavailable)
        {
            throw new IOException("Lightless storage does not have enough free space for the download.");
        }

        token.ThrowIfCancellationRequested();
        foreach (var file in missingFiles)
        {
            if (!TryMapLocalFile(file, modPaths))
                throw new FileNotFoundException($"Downloaded character file {file.Hash} could not be resolved.");
        }
    }

    public Task<(LightlessCharaFileHeader loadedCharaFile, long expectedLength)> LoadCharaFileHeader(string filePath)
    {
        return Task.Run(() =>
        {
            try
            {
                using var unwrapped = File.OpenRead(filePath);
                using var lz4Stream = new LZ4Stream(unwrapped, LZ4StreamMode.Decompress, LZ4StreamFlags.HighCompression);
                using var reader = new BinaryReader(lz4Stream);
                var loadedCharaFile = LightlessCharaFileHeader.FromBinaryReader(filePath, reader);

                _logger.LogInformation("Read Lightless Chara File");
                _logger.LogInformation("Version: {ver}", (loadedCharaFile?.Version ?? -1));
                long expectedLength = 0;
                if (loadedCharaFile != null)
                {
                    _logger.LogTrace("Data");
                    foreach (var item in loadedCharaFile.CharaFileData.FileSwaps)
                    {
                        foreach (var gamePath in item.GamePaths)
                        {
                            _logger.LogTrace("Swap: {gamePath} => {fileSwapPath}", gamePath, item.FileSwapPath);
                        }
                    }

                    var itemNr = 0;
                    foreach (var item in loadedCharaFile.CharaFileData.Files)
                    {
                        itemNr++;
                        expectedLength += item.Length;
                        foreach (var gamePath in item.GamePaths)
                        {
                            _logger.LogTrace("File {itemNr}: {gamePath} = {len}", itemNr, gamePath, item.Length.ToByteString());
                        }
                    }

                    _logger.LogInformation("Expected length: {expected}", expectedLength.ToByteString());
                }
                else
                {
                    throw new InvalidOperationException("MCDF Header was null");
                }
                return (loadedCharaFile, expectedLength);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not parse MCDF header of file {file}", filePath);
                throw;
            }
        });
    }

    internal (McdfExtractionDirectory? Extraction, Dictionary<string, string> ModPaths) ExtractMcdfFiles(
        LightlessCharaFileHeader header, long expectedLength)
    {
        var data = header.CharaFileData;
        McdfExtractionDirectory? extraction = data.Files.Count == 0 ? null : new(_fileCacheManager.CacheFolder, _logger);
        try
        {
            Dictionary<string, string> paths = new(StringComparer.Ordinal);
            using (var source = File.OpenRead(header.FilePath))
            using (var lz4 = new LZ4Stream(source, LZ4StreamMode.Decompress, LZ4StreamFlags.HighCompression))
            using (var reader = new BinaryReader(lz4))
            {
                LightlessCharaFileHeader.AdvanceReaderToData(reader);
                if (extraction is not null)
                {
                    long totalRead = 0;
                    int fileIndex = 0;
                    foreach (var file in data.Files)
                    {
                        string fileName = extraction.GetFilePath(fileIndex++);
                        using var output = new FileStream(fileName, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                            McdfCopyBufferSize, FileOptions.SequentialScan);
                        _logger.LogTrace("Reading {length} of {fileName}", file.Length.ToByteString(), fileName);
                        CopyExact(reader.BaseStream, output, file.Length);
                        foreach (var path in file.GamePaths)
                        {
                            paths[path] = fileName;
                            _logger.LogTrace("{path} => {fileName} [{hash}]", path, fileName, file.Hash);
                        }
                        totalRead += file.Length;
                        _logger.LogTrace("Read {read}/{expected} bytes", totalRead.ToByteString(), expectedLength.ToByteString());
                    }
                }
            }

            foreach (var swap in data.FileSwaps)
                foreach (var path in swap.GamePaths)
                    paths[path] = swap.FileSwapPath;
            return (extraction, paths);
        }
        catch
        {
            extraction?.Dispose();
            throw;
        }
    }

    public async Task UpdateCharaDataAsync(CharaDataExtendedUpdateDto updateDto)
    {
        var data = await CreatePlayerData().ConfigureAwait(false);
        UpdateCharaData(updateDto, data);
    }

    internal static void UpdateCharaData(CharaDataExtendedUpdateDto updateDto, CharacterData data)
    {
        var appearance = CharaDataAppearance.FromCharacterData(data);
        updateDto.GlamourerData = appearance.GlamourerData;
        updateDto.CustomizeData = appearance.CustomizeData;
        updateDto.ManipulationData = appearance.ManipulationData;
        updateDto.FileGamePaths = appearance.Files;
        updateDto.FileSwaps = appearance.Swaps;
    }

    internal async Task SaveCharaFileAsync(string description, string filePath)
    {
        var overallStopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _notificationService.ShowNotification("Character Data", "Capturing character data for export...");
            var data = await CreatePlayerData().ConfigureAwait(false);
            var appearance = CharaDataAppearance.FromCharacterData(data);
            Dictionary<string, McdfSourceFile> sourceFiles = new(StringComparer.Ordinal);
            foreach (var hash in appearance.Files.Select(static file => file.HashOrFileSwap).Distinct(StringComparer.Ordinal))
            {
                var file = _fileCacheManager.GetFileCacheByHash(hash)
                    ?? throw new FileNotFoundException($"Character file {hash} was not found in the local cache.");
                sourceFiles.Add(hash, new(file.ResolvedFilepath, file.EffectiveContentHash));
            }

            LightlessCharaFileData fileData = new(description, appearance, sourceFiles);
            LightlessCharaFileHeader output = new(LightlessCharaFileHeader.CurrentVersion, fileData);
            var progressStopwatch = System.Diagnostics.Stopwatch.StartNew();
            await McdfFileWriter.WriteAsync(filePath, output, sourceFiles,
                (written, total) =>
                {
                    if (progressStopwatch.ElapsedMilliseconds < 1000 || total == 0)
                        return;

                    float progress = (float)written / total;
                    var eta = CalculateEta(overallStopwatch.Elapsed, progress);
                    _notificationService.Mediator.Publish(new LightlessNotificationMessage(new LightlessNotification
                    {
                        Id = "chara_file_save_progress",
                        Title = "Character Data",
                        Message = $"Compressing and saving character file... {(progress * 100):F0}%\nETA: {FormatTimespan(eta)}",
                        Type = NotificationType.Info,
                        Duration = TimeSpan.FromMinutes(5),
                        ShowProgress = true,
                        Progress = progress
                    }));
                    progressStopwatch.Restart();
                }).ConfigureAwait(false);

            _logger.LogInformation("Saved character file in {elapsed}ms", overallStopwatch.ElapsedMilliseconds);
            _notificationService.ShowNotification("Character Data", "Character file saved successfully!",
                NotificationType.Info, duration: TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save character file after {elapsed}ms", overallStopwatch.ElapsedMilliseconds);
            _notificationService.ShowErrorNotification("Character Data Save Failed", "Failed to save character file", ex);
        }
        finally
        {
            _notificationService.Mediator.Publish(new LightlessNotificationDismissMessage("chara_file_save_progress"));
        }
    }

    private static void CopyExact(Stream source, Stream destination, int length)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(McdfCopyBufferSize);
        try
        {
            var remaining = length;
            while (remaining > 0)
            {
                var read = source.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                if (read == 0)
                {
                    throw new EndOfStreamException($"Unexpected EOF while extracting MCDF file data. Missing {remaining} bytes.");
                }

                destination.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static TimeSpan CalculateEta(TimeSpan elapsed, float progress)
    {
        if (progress <= 0 || elapsed.TotalSeconds < 0.1)
            return TimeSpan.Zero;

        double totalSeconds = elapsed.TotalSeconds / progress;
        double remainingSeconds = totalSeconds - elapsed.TotalSeconds;

        return TimeSpan.FromSeconds(Math.Max(0, remainingSeconds));
    }

    private static string FormatTimespan(TimeSpan ts)
    {
        if (ts.TotalSeconds < 1)
            return "< 1s";

        if (ts.TotalSeconds < 60)
            return $"{ts.TotalSeconds:F0}s";

        if (ts.TotalMinutes < 60)
            return $"{ts.TotalMinutes:F1}m";

        return $"{ts.TotalHours:F1}h";
    }

    internal async Task<List<string>> UploadFiles(List<GamePathEntry> files, ValueProgress<string> uploadProgress, CancellationToken token)
    {
        var hashes = files.Select(static entry => entry.HashOrFileSwap.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal).ToList();
        return await _fileUploadManager.UploadFiles(hashes, uploadProgress, token).ConfigureAwait(false);
    }
}
