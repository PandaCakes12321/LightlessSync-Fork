using ASCF;
using ASCF.Lz4;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.FileCache;

public sealed partial class FileCacheManager :
    IHostedService,
    IMediatorSubscriber,
    IManagedCachePathIdentitySource
{
    public readonly record struct ClearLocalCacheResult(
        int RemovedEntries,
        int DeletedFiles,
        int DeletedDirectories,
        int SkippedProtectedHashes);

    public const string CachePrefix = "{cache}";
    public const string PenumbraPrefix = "{penumbra}";
    private const int KeyLockStripeCount = 512;
    private const int MinimumParallelHashPathCount = 8;
    private readonly SemaphoreSlim _fileWriteSemaphore = new(1, 1);
    private readonly LightlessConfigService _configService;
    private readonly LightlessMediator _lightlessMediator;
    private readonly string _legacyCsvPath;
    private readonly string _snapshotPath;
    private readonly FileCacheIndex _fileCacheIndex = new();
    private readonly ConcurrentDictionary<string, string> _preferredCacheEntriesByHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _preferredGeneralEntriesByHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ValidatedLookupCacheEntry> _validatedCacheEntriesByHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ValidatedLookupCacheEntry> _validatedGeneralEntriesByHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _preferredMutableManagedPathsByHash = new(StringComparer.Ordinal);
    private readonly Lock[] _pathLocks = CreateLockStripes();
    private readonly SemaphoreSlim _evictSemaphore = new(1, 1);
    private readonly Lock _mutationSync = new();
    private readonly Func<string?> _getModDirectory;
    private readonly CacheLeaseRegistry _cacheLeaseRegistry;
    private readonly FileCacheMutationService _mutationPersistenceService;
    private readonly FileTransferOrchestrator _fileTransferOrchestrator;
    private readonly ILogger<FileCacheManager> _logger;
    private readonly SemaphoreSlim _checkpointSemaphore = new(1, 1);
    private readonly CancellationTokenSource _startupCts = new();
    private readonly CancellationTokenSource _maintenanceCts = new();
    private readonly TaskCompletionSource _initializationCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _initializationTask;
    private Task? _maintenanceTask;
    private long _mutationCountSinceCheckpoint;
    private long _mutationVersion;
    private DateTime _lastCheckpointUtc = DateTime.UtcNow;
    private DateTime _lastCheckpointAttemptUtc = DateTime.MinValue;
    private volatile bool _checkpointDirty;
    private volatile bool _legacyImportPending;

    private const int MinimumCheckpointMutationThreshold = 4096;
    private const int CheckpointMutationEntryDivisor = 20;
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckpointAttemptInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckpointStaleness = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan DownloadIdleDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ValidatedLookupCacheLifetime = TimeSpan.FromSeconds(4);

    public string CacheFolder => _configService.Current.CacheFolder;

    internal const string WrappedUploadExtension = ".llz4";
    private const string WrappedUploadTempSuffix = WrappedUploadExtension + ".tmp";
    private const string _ascfUploadExtension = ".ascf";
    private const string _temporaryUploadDirectoryName = "LightlessSyncUploads";
    private const int MaxPooledAscfUploadBytes = 256 * 1024;
    private const int MaxPooledAscfUploads = 8;
    private const int MaxValidationDecompressionParallelism = 2;
    private const long AscfMagicAsWrappedLz4RawSize = AscfFileFormat.Magic;

    private readonly SemaphoreSlim[] _compressionLocks = CreateSemaphoreStripes();
    private readonly SemaphoreSlim _pooledAscfUploadSlots = new(MaxPooledAscfUploads, MaxPooledAscfUploads);
    private readonly ConcurrentDictionary<string, SizeInfo> _sizeCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ManagedCacheWriteTracker _managedCacheWrites = new();
    private readonly ConcurrentDictionary<string, byte> _activeDownloads =
        new(StringComparer.Ordinal);
    private long _lastDownloadActivityUtcTicks = DateTime.UtcNow.Ticks;
    private sealed record FileWatchPaths(string? Cache, string? Penumbra);
    private FileWatchPaths _fileWatchPaths = new(null, null);

    internal void SetFileWatchPaths(string? cache, string? penumbra)
    {
        FileWatchPaths paths = new(cache, penumbra);
        if (paths == Volatile.Read(ref _fileWatchPaths))
            return;
        Volatile.Write(ref _fileWatchPaths, paths);
        NotifyCacheInventoryDirty();
    }

    internal bool CanCacheFileSizes(string sourcePath, string cacheFolder)
    {
        FileWatchPaths paths = Volatile.Read(ref _fileWatchPaths);
        return Contains(paths.Cache, cacheFolder) && (Contains(paths.Cache, sourcePath) || Contains(paths.Penumbra, sourcePath));

        static bool Contains(string? root, string path)
            => !string.IsNullOrEmpty(root) && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && (path.Length == root.Length || Path.EndsInDirectorySeparator(root)
                    || path[root.Length] is '/' or '\\');
    }

    public event Action<string>? HashRemoved;
    public event Action<string>? CachePathAddedOrUpdated;
    internal event Action<string>? CachePathUsed;
    public event Action<string>? CachePathRemoved;
    internal event Action<string>? FileCachePathInvalidated;
    public event Action? CacheInventoryReset;
    public event Action? CacheInventoryDirty;
    internal event Action? CacheDownloadFinished;
    public LightlessMediator Mediator => _lightlessMediator;
    public bool IsInitialized => _initializationCompleted.Task.IsCompletedSuccessfully;
    public Task WaitForInitializationAsync(CancellationToken cancellationToken = default)
        => cancellationToken.CanBeCanceled
            ? _initializationCompleted.Task.WaitAsync(cancellationToken)
            : _initializationCompleted.Task;

    [StructLayout(LayoutKind.Auto)]
    public readonly record struct SizeInfo(long Original, long Compressed);

    private readonly record struct UploadSource(string Hash, FileCacheEntity Entity, string FilePath);

    private readonly record struct ValidatedLookupCacheEntry(string PrefixedPath, long ExpiresAtUtcTicks);

    private enum CacheInventoryBatchCompletion
    {
        None,
        Dirty,
        Reset,
    }

    private sealed class CacheInventoryNotificationBatch : IDisposable
    {
        private readonly FileCacheManager _owner;
        private CacheInventoryBatchCompletion _completion;
        private bool _disposed;

        public CacheInventoryNotificationBatch(FileCacheManager owner, CacheInventoryBatchCompletion completion)
        {
            _owner = owner;
            _completion = completion;
        }

        public void CompleteWithDirty()
            => CompleteWith(CacheInventoryBatchCompletion.Dirty);

        private void CompleteWith(CacheInventoryBatchCompletion completion)
        {
            if (_disposed)
            {
                return;
            }

            _completion = MergeCacheInventoryBatchCompletion(_completion, completion);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner.NotifyCacheInventoryBatchCompletion(_completion);
        }
    }

    private sealed class FileScanPause : IDisposable
    {
        private readonly string _source;
        private FileCacheManager? _owner;

        public FileScanPause(FileCacheManager owner, string source)
        {
            _owner = owner;
            _source = source;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?._lightlessMediator.Publish(new ResumeScanMessage(_source));
        }
    }

    [Flags]
    private enum FileCachePathResolveMode
    {
        None = 0,
        ValidateExisting = 1 << 0,
        CreateMissing = 1 << 1,
        RefreshExisting = 1 << 2,
    }

    public readonly record struct ValidationFailure(FileCacheEntity Entity, ValidationFailure.Reason FailureReason)
    {
        public enum Reason { Missing, HashMismatch, Error }
    }

    public FileCacheManager(
        ILogger<FileCacheManager> logger,
        IpcCallerPenumbra penumbra,
        LightlessConfigService configService,
        LightlessMediator lightlessMediator,
        CacheLeaseRegistry cacheLeaseRegistry,
        FileCacheMutationService mutationPersistenceService,
        FileTransferOrchestrator fileTransferOrchestrator)
        : this(logger, configService, lightlessMediator, cacheLeaseRegistry,
            mutationPersistenceService, fileTransferOrchestrator, () => penumbra.ModDirectory)
    {
    }

    internal FileCacheManager(
        ILogger<FileCacheManager> logger,
        LightlessConfigService configService,
        LightlessMediator lightlessMediator,
        CacheLeaseRegistry cacheLeaseRegistry,
        FileCacheMutationService mutationPersistenceService,
        FileTransferOrchestrator fileTransferOrchestrator,
        Func<string?> getModDirectory)
    {
        _logger = logger;
        _getModDirectory = getModDirectory;
        _configService = configService;
        _lightlessMediator = lightlessMediator;
        _cacheLeaseRegistry = cacheLeaseRegistry;
        _mutationPersistenceService = mutationPersistenceService;
        _fileTransferOrchestrator = fileTransferOrchestrator;
        _legacyCsvPath = Path.Combine(configService.ConfigurationDirectory, "FileCache.csv");
        _snapshotPath = Path.Combine(configService.ConfigurationDirectory, "FileCache.db");
        _lightlessMediator.Subscribe<DownloadStartedMessage>(this, OnDownloadStarted);
        _lightlessMediator.Subscribe<DownloadFinishedMessage>(this, OnDownloadFinished);
        _lightlessMediator.Subscribe<DownloadClearedMessage>(this, OnDownloadCleared);
    }

    private async Task RunMaintenanceAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(MaintenanceInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                PruneExpiredValidatedLookupHints(DateTime.UtcNow.Ticks);
                await TryCheckpointAsync(cancellationToken, force: false).ConfigureAwait(false);
                CheckpointCacheUsage(cancellationToken, force: false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private void MarkMutation(bool journaled)
    {
        Interlocked.Increment(ref _mutationVersion);
        Interlocked.Increment(ref _mutationCountSinceCheckpoint);
        _checkpointDirty = true;
        if (!journaled)
        {
            Interlocked.Exchange(
                ref _mutationCountSinceCheckpoint,
                GetCheckpointMutationThreshold(_fileCacheIndex.Count));
        }
    }

    private void NotifyCachePathAddedOrUpdated(string path)
    {
        try
        {
            CachePathAddedOrUpdated?.Invoke(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache path add/update for {path}", path);
        }
    }

    private void NotifyCachePathUsed(string path)
    {
        try
        {
            CachePathUsed?.Invoke(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache path use for {path}", path);
        }
    }

    private void NotifyCachePathRemoved(string path)
    {
        try
        {
            CachePathRemoved?.Invoke(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache path removal for {path}", path);
        }
    }

    private void NotifyCacheInventoryReset()
    {
        try
        {
            CacheInventoryReset?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache inventory reset");
        }
    }

    private void NotifyCacheInventoryDirty()
    {
        try
        {
            CacheInventoryDirty?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache inventory dirty state");
        }
    }

    private CacheInventoryNotificationBatch BeginCacheInventoryNotificationBatch(CacheInventoryBatchCompletion completion = CacheInventoryBatchCompletion.None)
        => new(this, completion);

    private void NotifyCacheInventoryBatchCompletion(CacheInventoryBatchCompletion completion)
    {
        switch (completion)
        {
            case CacheInventoryBatchCompletion.Reset:
                NotifyCacheInventoryReset();
                break;
            case CacheInventoryBatchCompletion.Dirty:
                NotifyCacheInventoryDirty();
                break;
        }
    }

    private static CacheInventoryBatchCompletion MergeCacheInventoryBatchCompletion(
        CacheInventoryBatchCompletion current,
        CacheInventoryBatchCompletion next)
    {
        if (current == CacheInventoryBatchCompletion.Reset || next == CacheInventoryBatchCompletion.Reset)
        {
            return CacheInventoryBatchCompletion.Reset;
        }

        if (current == CacheInventoryBatchCompletion.Dirty || next == CacheInventoryBatchCompletion.Dirty)
        {
            return CacheInventoryBatchCompletion.Dirty;
        }

        return CacheInventoryBatchCompletion.None;
    }

    internal void ReportCachePathAddedOrUpdated(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CanMutateCacheFilePath(path))
        {
            return;
        }

        NotifyCachePathAddedOrUpdated(path);
    }

    internal void ReportCachePathRemoved(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CanMutateCacheFilePath(path))
        {
            return;
        }

        NotifyCachePathRemoved(path);
    }

    private void ReportCachePathRemoved(string? path, CacheInventoryNotificationBatch? notificationBatch)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (notificationBatch is not null)
        {
            notificationBatch.CompleteWithDirty();
            return;
        }

        if (!CanMutateCacheFilePath(path))
        {
            return;
        }

        NotifyCachePathRemoved(path);
    }

    internal void ReportCacheInventoryDirty()
        => NotifyCacheInventoryDirty();

    internal void TryDeleteCacheFile(string? path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            if (!CanMutateCacheFilePath(path))
            {
                _logger.LogWarning("Refusing to delete file outside managed cache roots: {Path}", path);
                return;
            }

            File.Delete(path);
            NotifyCachePathRemoved(path);
        }
        catch
        {
            NotifyCacheInventoryDirty();
        }
    }

    private void ReportCacheInventoryDirty(CacheInventoryNotificationBatch? notificationBatch)
    {
        if (notificationBatch is not null)
        {
            notificationBatch.CompleteWithDirty();
            return;
        }

        NotifyCacheInventoryDirty();
    }

    private string SnapshotBackupPath => _snapshotPath + ".bak";
    private string SnapshotTempPath => _snapshotPath + ".tmp";

    private static Lock[] CreateLockStripes()
        => Enumerable.Range(0, KeyLockStripeCount).Select(static _ => new Lock()).ToArray();

    private static SemaphoreSlim[] CreateSemaphoreStripes()
        => Enumerable.Range(0, KeyLockStripeCount).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    private static T GetKeyStripe<T>(T[] stripes, string key)
        => stripes[GetKeyStripeIndex(key, stripes.Length)];

    private static int GetKeyStripeIndex(string key, int stripeCount)
        => (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % stripeCount);

    private T WithPathLocks<T>(string firstPath, string secondPath, Func<T> action)
    {
        var firstIndex = GetKeyStripeIndex(firstPath, _pathLocks.Length);
        var secondIndex = GetKeyStripeIndex(secondPath, _pathLocks.Length);
        if (firstIndex > secondIndex)
        {
            (firstIndex, secondIndex) = (secondIndex, firstIndex);
        }

        lock (_pathLocks[firstIndex])
        {
            if (firstIndex == secondIndex)
            {
                return action();
            }

            lock (_pathLocks[secondIndex])
            {
                return action();
            }
        }
    }

    public void SetSizeInfo(string hash, long original, long compressed)
        => _sizeCache[FileCacheKey.NormalizeHash(hash)] = new SizeInfo(original, compressed);

    public bool TryGetSizeInfo(string hash, out SizeInfo info)
    {
        hash = FileCacheKey.NormalizeHash(hash);
        _sizeCache.TryGetValue(hash, out info);
        if (info.Original > 0 && info.Compressed > 0)
        {
            return true;
        }

        var original = info.Original;
        var compressed = info.Compressed;
        if ((original <= 0 || compressed <= 0)
            && _fileCacheIndex.TryGetSizes(hash, out var persistedOriginal, out var persistedCompressed))
        {
            original = original > 0 ? original : persistedOriginal;
            compressed = compressed > 0 ? compressed : persistedCompressed;
        }

        if (original <= 0 && compressed <= 0)
        {
            info = default;
            return false;
        }

        info = _sizeCache.AddOrUpdate(
            hash,
            new SizeInfo(original, compressed),
            (_, current) => new SizeInfo(
                current.Original > 0 ? current.Original : original,
                current.Compressed > 0 ? current.Compressed : compressed));
        return true;
    }

    internal IDisposable? BeginManagedCacheWrite(string? path)
        => CachePathUtils.IsCacheManagedPath(path, CacheFolder)
            ? _managedCacheWrites.Begin(path!)
            : null;

    internal bool IsManagedCacheWriteActive(string path)
        => _managedCacheWrites.IsActive(path);

    internal bool ShouldSuppressManagedCacheWatcherChange(string path, WatcherChangeTypes changeType)
    {
        if (changeType is not (WatcherChangeTypes.Created or WatcherChangeTypes.Changed))
        {
            return false;
        }

        if (_managedCacheWrites.IsActive(path))
        {
            return true;
        }

        var prefixedPath = NormalizeToPrefixedPath(path);
        if (string.IsNullOrEmpty(prefixedPath)
            || !_fileCacheIndex.TryGetByPath(prefixedPath, out var entry)
            || !entry.IsCacheEntry)
        {
            return false;
        }

        return entry.Generation is { } generation
            && FileGenerationIdentityReader.TryRead(path, out var current, generation)
            && current.Identity == generation && !HasFileMetadataChanged(entry, current);
    }

    private string GetCompressedCachePath(string hash)
        => Path.Combine(CacheFolder, hash + WrappedUploadExtension);

    private static string? GetWrappedUploadTempHash(ReadOnlySpan<char> fileName)
        => fileName.EndsWith(WrappedUploadTempSuffix, StringComparison.OrdinalIgnoreCase)
            && FileCacheKey.TryNormalizeHash(fileName[..^WrappedUploadTempSuffix.Length], out var hash) ? hash : null;

    private static bool IsSupportedHashLength(string hash)
        => hash.Length is 40 or 64;

    private bool ShouldRefreshToPrimaryIdentity(FileCacheEntity fileCache)
        => !fileCache.PreservesLookupHashOnContentChange
            && IsSupportedHashLength(fileCache.Hash)
            && Crypto.DetectAlgo(fileCache.Hash) != _fileTransferOrchestrator.PreferredFileHashAlgorithm;

    private static bool IsDerivedCachePath(string prefixedPath)
        => prefixedPath.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase)
            && ManagedAssetPathUtils.IsDerivedAssetPath(prefixedPath);

    public void UpdateSizeInfo(string hash, long? original = null, long? compressed = null)
    {
        hash = FileCacheKey.NormalizeHash(hash);
        _sizeCache.AddOrUpdate(
            hash,
            static (_, size) => new SizeInfo(size.Original ?? 0, size.Compressed ?? 0),
            static (_, old, size) => new SizeInfo(size.Original ?? old.Original, size.Compressed ?? old.Compressed),
            (Original: original, Compressed: compressed));
    }

    private void UpdateEntitiesSizes(string hash, long original, long compressed)
    {
        hash = FileCacheKey.NormalizeHash(hash);
        if (_fileCacheIndex.TryGetByHash(hash, out var entries))
        {
            foreach (var entry in entries)
            {
                entry.Size = original;
                entry.CompressedSize = compressed;
            }
        }
    }

    public static void ApplySizesToEntries(IEnumerable<FileCacheEntity?> entries, long original, long compressed)
    {
        foreach (var e in entries)
        {
            if (e == null) continue;
            e.Size = original;
            e.CompressedSize = compressed > 0 ? compressed : null;
        }
    }

    public async Task<long> GetCompressedSizeAsync(string hash, CancellationToken token)
    {
        hash = FileCacheKey.NormalizeHash(hash);

        if (TryGetSizeInfo(hash, out var info) && info.Compressed > 0)
            return info.Compressed;

        if (!string.IsNullOrWhiteSpace(CacheFolder))
        {
            var file = new FileInfo(GetCompressedCachePath(hash));
            if (file.Exists)
            {
                UpdateSizeInfo(hash, compressed: file.Length);
                return file.Length;
            }
        }

        using var upload = await PrepareCompressedUploadAsync(hash, token).ConfigureAwait(false);
        return upload.Length;
    }

    private async Task<string> EnsureCompressedCacheFileAsync(string hash, CancellationToken token)
    {
        hash = FileCacheKey.NormalizeHash(hash);

        if (string.IsNullOrWhiteSpace(CacheFolder))
            throw new InvalidOperationException("CacheFolder is not set; cannot persist compressed cache.");

        Directory.CreateDirectory(CacheFolder);

        var compressedPath = GetCompressedCachePath(hash);

        var sem = GetKeyStripe(_compressionLocks, hash);
        await sem.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (File.Exists(compressedPath) && await TryValidateExistingCompressedCacheAsync(hash, compressedPath, token).ConfigureAwait(false))
                return compressedPath;

            var source = ResolveUploadSource(hash);
            var (originalSize, compressedSize) = await WriteCompressedUploadFileAsync(
                source, compressedPath, notifyCacheInventory: true, token).ConfigureAwait(false);
            SetSizeInfo(hash, originalSize, compressedSize);
            UpdateEntitiesSizes(hash, originalSize, compressedSize);

            var maxBytes = GiBToBytes(_configService.Current.MaxLocalCacheInGiB);
            await EnforceCacheLimitAsync(maxBytes, token).ConfigureAwait(false);

            return compressedPath;
        }
        finally
        {
            sem.Release();
        }
    }

    private async Task<bool> TryValidateExistingCompressedCacheAsync(string hash, string compressedPath, CancellationToken token)
    {
        var result = await FileCacheHashService.TryValidateWrappedLz4FileAsync(hash, compressedPath, token).ConfigureAwait(false);
        if (result.IsValid)
        {
            return true;
        }

        if (result.Error is not (null or InvalidDataException or EndOfStreamException or FileNotFoundException))
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(result.Error);

        _logger.LogWarning(result.Error,
            "Rebuilding compressed upload cache for {hash}; decoded hash was {computedHash}",
            hash,
            string.IsNullOrWhiteSpace(result.ComputedHash) ? "(unreadable)" : result.ComputedHash);
        return false;
    }

    private async Task<(long OriginalSize, long CompressedSize)> WriteCompressedUploadFileAsync(
        UploadSource source,
        string compressedPath,
        bool notifyCacheInventory,
        CancellationToken token)
    {
        var tmpPath = compressedPath + ".tmp";

        try
        {
            var result = await WrappedLz4FileFormat
                .WriteFromRawFileWithHashAsync(source.FilePath, tmpPath,
                    ClientAscfOptions.GetRawHashAlgorithm(source.Hash), ClientAscfOptions.Lz4, token)
                .ConfigureAwait(false);
            ValidateUploadSourceHash(source, result.Hashes);

            File.Move(tmpPath, compressedPath, overwrite: true);
            if (notifyCacheInventory)
            {
                ReportCachePathRemoved(tmpPath);
                ReportCachePathAddedOrUpdated(compressedPath);
            }

            return (result.OriginalSize, result.CompressedSize);
        }
        finally
        {
            TryDeleteUploadTempFile(tmpPath, notifyCacheInventory);
        }
    }

    private void TryDeleteTemporaryUploadFile(string path)
        => TryDeleteUploadTempFile(path, notifyCacheInventory: false);

    private void TryDeleteUploadTempFile(string path, bool notifyCacheInventory)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            File.Delete(path);
            if (notifyCacheInventory)
            {
                ReportCachePathRemoved(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed deleting temporary compressed upload file {path}", path);
            if (notifyCacheInventory)
            {
                NotifyCacheInventoryDirty();
            }
        }
    }

    private string NormalizeToPrefixedPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        var normalized = FileCacheKey.NormalizePath(path);

        if (FileCacheKey.IsPrefixed(normalized))
        {
            return normalized;
        }

        string? chosenPrefixed = null;
        var chosenLength = -1;

        if (FileCacheKey.TryBuildPrefixedPath(normalized, _getModDirectory(), PenumbraPrefix, out var penumbraPrefixed, out var penumbraMatch))
        {
            chosenPrefixed = penumbraPrefixed;
            chosenLength = penumbraMatch;
        }

        if (FileCacheKey.TryBuildPrefixedPath(normalized, _configService.Current.CacheFolder, CachePrefix, out var cachePrefixed, out var cacheMatch) && cacheMatch > chosenLength)
        {
            chosenPrefixed = cachePrefixed;
        }

        return chosenPrefixed ?? normalized;
    }

    public FileCacheEntity? CreateCacheEntry(string path) => CreateCacheEntry(path, null, CancellationToken.None);

    internal FileCacheEntity? CreateCacheEntry(string path, string? lookupHash, CancellationToken cancellationToken = default)
    {
        FileInfo fi = new(path);
        if (!fi.Exists) return null;
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrEmpty(cacheFolder)) return null;

        if (!FileCacheKey.TryBuildPrefixedPath(fi.FullName, cacheFolder, CachePrefix, out var prefixedPath, out _))
        {
            return null;
        }

        if (lookupHash is not null)
            return IndexHashedFile(fi.FullName, prefixedPath, cancellationToken, lookupHash, IndexIdentity.SourceAlias);

        if (!FileCacheKey.TryGetFileNameHash(fi.Name, out var sourceHash))
            return IndexHashedFile(fi.FullName, prefixedPath, cancellationToken);

        if (IsDerivedCachePath(prefixedPath))
            return IndexHashedFile(fi.FullName, prefixedPath, cancellationToken, sourceHash, IndexIdentity.SourceAlias);

        if (fi.Extension.Equals(WrappedUploadExtension, StringComparison.OrdinalIgnoreCase))
        {
            return FileCacheHashService.ReadWrappedUploadMetadata(fi.FullName) is { } wrapped
                ? TryStoreVerifiedFileCacheEntity(fi.FullName, sourceHash, prefixedPath, new(sourceHash, wrapped.File),
                    (wrapped.RawSize, wrapped.File.Length)) : null;
        }

        var identity = fi.Extension.Equals(".bin", StringComparison.OrdinalIgnoreCase) ? IndexIdentity.RequireMatch : IndexIdentity.Content;
        return IndexHashedFile(fi.FullName, prefixedPath, cancellationToken, sourceHash, identity);
    }

    public FileCacheEntity? CreateCacheEntryWithKnownHash(string path, string hash, string? contentHash = null)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return CreateCacheEntry(path);
        }

        hash = FileCacheKey.NormalizeHash(hash);
        if (!IsSupportedHashLength(hash))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(contentHash))
        {
            return CreateCacheEntry(path);
        }

        contentHash = FileCacheKey.NormalizeHash(contentHash);
        if (!IsSupportedHashLength(contentHash))
        {
            return null;
        }

        string fullPath = Path.GetFullPath(path);
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrEmpty(cacheFolder)) return null;
        if (!FileCacheKey.TryBuildPrefixedPath(fullPath, cacheFolder, CachePrefix, out var prefixedPath, out _))
        {
            return null;
        }

        if (!FileGenerationIdentityReader.TryRead(fullPath, out var metadata, preferAttributeAccess: true)
            && !FileCacheHashService.TryReadFileMetadata(new FileInfo(fullPath), out metadata))
        {
            return null;
        }

        return TryStoreVerifiedFileCacheEntity(fullPath, hash, prefixedPath, new(contentHash, metadata), knownCacheEntry: true);
    }

    public FileCacheEntity? CreateFileEntry(string path) => CreateFileEntry(path, CancellationToken.None);

    private FileCacheEntity? CreateFileEntry(string path, CancellationToken cancellationToken)
    {
        FileInfo fi = new(path);
        if (!fi.Exists) return null;
        var modDirectory = _getModDirectory();
        if (string.IsNullOrEmpty(modDirectory)) return null;
        if (!FileCacheKey.TryBuildPrefixedPath(fi.FullName, modDirectory, PenumbraPrefix, out var prefixedPath, out _))
        {
            return null;
        }

        return IndexHashedFile(fi.FullName, prefixedPath, cancellationToken);
    }

    public int FileCacheEntryCount => _fileCacheIndex.Count;

    public FileCacheEntity[] GetAllFileCaches() => _fileCacheIndex.GetEntriesSnapshot();

    public bool ContainsFileHash(string hash)
        => _fileCacheIndex.ContainsHash(FileCacheKey.NormalizeHash(hash));

    public List<FileCacheEntity> GetAllFileCachesByHash(string hash, bool ignoreCacheEntries = false, bool validate = true)
        => GetAllFileCachesByHash(hash, ignoreCacheEntries, validate, CancellationToken.None);

    internal List<FileCacheEntity> GetAllFileCachesByHash(string hash, bool ignoreCacheEntries, bool validate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(hash) || !_fileCacheIndex.TryGetByHash(FileCacheKey.NormalizeHash(hash), out var entries))
            return [];

        var output = new List<FileCacheEntity>(entries.Count);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (ignoreCacheEntries && entry.IsCacheEntry)
                continue;

            var result = validate ? GetValidatedFileCache(entry, token) : entry;
            if (result is not null)
                output.Add(result);
        }
        return output;
    }

    public async Task<List<FileCacheEntity>> GetAllFileCachesByHashAsync(string hash, bool ignoreCacheEntries = false, bool validate = true, CancellationToken token = default)
        => validate
            ? await Task.Run(() => GetAllFileCachesByHash(hash, ignoreCacheEntries, true, token), token).ConfigureAwait(false)
            : GetAllFileCachesByHash(hash, ignoreCacheEntries, false, token);

    public async Task<List<ValidationFailure>> ValidateLocalIntegrity(IProgress<(int completed, int total, FileCacheEntity current)> progress, CancellationToken cancellationToken)
    {
        using var scanPause = PauseFileScanning(nameof(ValidateLocalIntegrity));
        _logger.LogInformation("Validating local storage");

        var cacheEntries = _fileCacheIndex.GetCacheSnapshot();

        int total = cacheEntries.Length;
        int processed = 0;
        var failures = new ConcurrentBag<(ValidationFailure Failure, string ExpectedHash, FileGenerationSnapshot? InvalidFile)>();

        _logger.LogInformation("Checking {count} cache entries...", total);

        // keep this bounded so parallel validation does not spike memory usage
        var maxParallelDecompression = Math.Min(MaxValidationDecompressionParallelism, Math.Max(2, Environment.ProcessorCount / 4));
        using var decompressionSem = new SemaphoreSlim(maxParallelDecompression, maxParallelDecompression);

        await Parallel.ForEachAsync(cacheEntries, new ParallelOptions
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount,
            CancellationToken = cancellationToken
        },
        async (fileCache, token) =>
        {
            string path = fileCache.ResolvedFilepath;
            string expectedHash = fileCache.IntegrityHash;
            FileGenerationSnapshot snapshot = default;
            void Report(ValidationFailure.Reason reason, bool invalidFile = false)
                => failures.Add((new(fileCache, reason), expectedHash, invalidFile ? snapshot : null));

            try
            {
                int current = Interlocked.Increment(ref processed);
                if (current % 10 == 0)
                    progress.Report((current, total, fileCache));

                var algo = Crypto.DetectAlgo(expectedHash);
                bool wrapped = fileCache.IsWrappedLz4;
                if (wrapped)
                    await decompressionSem.WaitAsync(token).ConfigureAwait(false);
                string computedHash;
                try
                {
                    var stream = wrapped
                        ? FileCacheHashService.OpenWrappedLz4ForHashing(path, fileCache.ExpectedFileLength)
                        : Crypto.OpenFileForHashing(path, asynchronous: true);
                    await using (stream.ConfigureAwait(false))
                    {
                        snapshot = FileGenerationSnapshot.Read(stream.SafeFileHandle);
                        if (!IsSupportedHashLength(expectedHash))
                        {
                            _logger.LogWarning("Unsupported hash length for {file}; source={sourceHash}, content={contentHash}",
                                path, fileCache.Hash, fileCache.ContentHash);
                            Report(ValidationFailure.Reason.Error);
                            return;
                        }

                        computedHash = wrapped
                            ? await FileCacheHashService.ComputeWrappedLz4StreamHashAsync(stream, snapshot.Length,
                                ClientAscfOptions.GetRawHashAlgorithm(algo), token).ConfigureAwait(false)
                            : await Crypto.ComputeStreamHashAsync(stream, algo, snapshot.Length, token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (wrapped)
                        decompressionSem.Release();
                }

                if (!string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation(
                        "Hash mismatch: {file} (got {computedHash}, expected {expected}, source {sourceHash}, algo {algo})",
                        fileCache.ResolvedFilepath, computedHash, expectedHash, fileCache.Hash, algo);

                    Report(ValidationFailure.Reason.HashMismatch, invalidFile: true);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                Report(ValidationFailure.Reason.Missing);
            }
            catch (InvalidDataException ex)
            {
                _logger.LogWarning(ex, "Invalid file format while validating {file}", path);
                Report(ValidationFailure.Reason.Error, invalidFile: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not validate {file}", path);
                Report(ValidationFailure.Reason.Error);
            }
        }).ConfigureAwait(false);

        foreach (var (failure, expectedHash, invalidFile) in failures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = failure.Entity;
            if (invalidFile is { } file)
            {
                RemoveInvalidCacheFile(entry, expectedHash, file, ignoreLeases: true);
            }
            else if (failure.FailureReason == ValidationFailure.Reason.Missing)
            {
                lock (_mutationSync)
                {
                    if (!File.Exists(entry.ResolvedFilepath))
                        RemoveIndexedEntry(entry);
                }
            }
        }

        _logger.LogInformation("Validation complete. Found {count} invalid entries.", failures.Count);

        return failures.Select(result => result.Failure).ToList();
    }

    public string GetCacheFilePath(string hash, string extension)
    {
        return Path.Combine(_configService.Current.CacheFolder, hash + "." + extension);
    }

    // Download tmp files are stored in the downloads dir, further sharded by the first two hex digits
    // of their filename, if they look to be hex. Why? Because Wine has this incredibly expensive
    // behavior for case-insensitive filesystem emulation: a simple File.Exists(f) first checks if f
    // exists exactly as written in Wine, then if that fails, it *lists all directory entries* for the
    // parent dir and does a *case-insensitive* name check. In a big cache dir, this is insanely expensive.
    // But we need to know if we have tmp files for downloads already. So instead of placing them flat in the
    // cache dir, place them in sharded subdirs. This speeds up Wine character loading by an enormous amount.
    public string GetDownloadArtifactPath(string identifier, string extension)
    {
        if (string.IsNullOrWhiteSpace(CacheFolder))
            throw new InvalidOperationException("The Lightless cache folder is not configured.");

        return DownloadArtifactPaths.CreatePath(CacheFolder, identifier, extension);
    }

    internal async Task<PreparedUpload> PrepareAscfUploadAsync(string fileHash, CancellationToken uploadToken)
    {
        var source = ResolveUploadSource(FileCacheKey.NormalizeHash(fileHash));
        var sourceFile = new FileInfo(source.FilePath);
        if (!sourceFile.Exists)
        {
            RemoveIndexedEntry(source.Entity);
            throw new FileNotFoundException($"Local upload source for {source.Hash} was not found.", source.FilePath);
        }

        var options = ClientAscfOptions.CreateUploadWriter(source.Hash);
        if (sourceFile.Length <= MaxPooledAscfUploadBytes
            && await TryPreparePooledAscfUploadAsync(source, options, uploadToken).ConfigureAwait(false) is { } pooled)
        {
            return pooled;
        }

        var tempPath = GetTemporaryUploadPath(source.Hash, _ascfUploadExtension);
        try
        {
            var result = await AscfFileWriter
                .WriteFileWithHashAsync(source.FilePath, tempPath, options, uploadToken)
                .ConfigureAwait(false);
            var blake3Hash = CompleteAscfUpload(source, result);
            return new PreparedUpload(blake3Hash, tempPath, result.StoredSize, () => TryDeleteTemporaryUploadFile(tempPath),
                UploadWireFormat.Ascf);
        }
        catch
        {
            TryDeleteTemporaryUploadFile(tempPath);
            throw;
        }
    }

    private async Task<PreparedUpload?> TryPreparePooledAscfUploadAsync(
        UploadSource source, AscfWriterOptions options, CancellationToken token)
    {
        if (!_pooledAscfUploadSlots.Wait(0, token))
            return null;

        byte[]? buffer = null;
        PreparedUpload? upload = null;
        try
        {
            AscfFileWriter.HashedWriteResult result;
            var input = new FileStream(source.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (input.ConfigureAwait(false))
            {
                var rawSize = input.Length;
                if (rawSize > MaxPooledAscfUploadBytes)
                    return null;

                var capacity = checked((int)AscfFileFormat.GetEncodedSizeUpperBound(rawSize, options.RawChunkSize));
                buffer = ArrayPool<byte>.Shared.Rent(capacity);
                using var output = new MemoryStream(buffer, 0, capacity, writable: true);
                output.SetLength(0);
                result = await AscfFileWriter.WriteStreamWithHashAsync(input, output, options with { MaxRawFileBytes = rawSize }, token)
                    .ConfigureAwait(false);
            }

            var hash = CompleteAscfUpload(source, result);
            upload = new PreparedUpload(hash, buffer, (int)result.StoredSize, _pooledAscfUploadSlots);
            return upload;
        }
        finally
        {
            if (upload is null)
                PreparedUpload.ReturnBuffer(buffer, _pooledAscfUploadSlots);
        }
    }

    private string CompleteAscfUpload(UploadSource source, AscfFileWriter.HashedWriteResult result)
    {
        ValidateUploadSourceHash(source, result.Hashes);
        var blake3Hash = FileCacheKey.NormalizeHash(result.Hashes.RequireHash(AscfRawHashAlgorithms.Blake3));
        UpdateSizeInfo(source.Hash, original: result.RawSize, compressed: result.StoredSize);
        return blake3Hash;
    }

    private UploadSource ResolveUploadSource(string hash)
    {
        var entity = GetFileCacheByHash(hash);
        var path = entity?.ResolvedFilepath;
        if (entity is null || string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"No local file cache found for hash {hash}.");

        return new UploadSource(hash, entity, path);
    }

    private void ValidateUploadSourceHash(UploadSource source, AscfRawHashes hashes)
    {
        var computedHash = FileCacheKey.NormalizeHash(ClientAscfOptions.GetExpectedRawHash(hashes, source.Hash));
        if (string.Equals(computedHash, source.Hash, StringComparison.OrdinalIgnoreCase))
            return;

        _logger.LogWarning(
            "Local upload source for {hash} at {path} now hashes to {computedHash}, removing stale file cache entry",
            source.Hash,
            source.FilePath,
            computedHash);
        RemoveIndexedEntry(source.Entity);
        throw new InvalidDataException($"Local upload source for {source.Hash} no longer matches its cache hash.");
    }

    internal async Task<PreparedUpload> PrepareCompressedUploadAsync(string fileHash, CancellationToken uploadToken)
    {
        fileHash = FileCacheKey.NormalizeHash(fileHash);

        if (!string.IsNullOrWhiteSpace(CacheFolder))
        {
            var lease = await _cacheLeaseRegistry.AcquireAsync([fileHash], uploadToken).ConfigureAwait(false);
            try
            {
                var compressedPath = await EnsureCompressedCacheFileAsync(fileHash, uploadToken).ConfigureAwait(false);
                var length = new FileInfo(compressedPath).Length;
                UpdateSizeInfo(fileHash, compressed: length);
                return new PreparedUpload(fileHash, compressedPath, length, lease.Dispose, UploadWireFormat.WrappedLz4);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        var source = ResolveUploadSource(fileHash);
        var tempPath = GetTemporaryUploadPath(fileHash);
        var (originalSize, compressedSize) = await WriteCompressedUploadFileAsync(
            source, tempPath, notifyCacheInventory: false, uploadToken).ConfigureAwait(false);
        UpdateSizeInfo(fileHash, original: originalSize, compressed: compressedSize);
        return new PreparedUpload(fileHash, tempPath, compressedSize, () => TryDeleteTemporaryUploadFile(tempPath),
            UploadWireFormat.WrappedLz4);
    }

    private static string GetTemporaryUploadPath(string hash, string extension = WrappedUploadExtension)
    {
        var directory = Path.Combine(Path.GetTempPath(), _temporaryUploadDirectoryName);
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{FileCacheKey.NormalizeHash(hash)}-{Guid.NewGuid():N}{extension}");
    }

    internal FileCacheEntity? GetFileCacheByHash(string hash)
        => GetPreferredFileCacheByHash(hash, cacheOnly: false).Entry;

    internal FileCacheEntity? GetDownloadFileByHash(string hash, DownloadAssetKind kind, bool cacheOnly = false)
        => FindDownloadSource(hash, kind, cacheOnly).Entry;

    private (FileCacheEntity? Entry, string? Path) FindDownloadSource(string hash, DownloadAssetKind kind, bool cacheOnly)
    {
        var (preferred, checkedPath) = GetPreferredFileCacheByHash(hash, cacheOnly);
        if (preferred is null)
            return default;

        if (Matches(preferred, kind) && GetExistingDownloadPath(preferred, checkedPath) is { } path)
            return (preferred, path);

        return _fileCacheIndex.TryGetByHash(preferred.Hash, out var entries)
            ? FindFirstValidatedPreferredEntry(entries, cacheOnly, entry => Matches(entry, kind))
            : default;

        static bool Matches(FileCacheEntity entry, DownloadAssetKind kind)
        {
            string path = entry.PrefixedFilePath;
            if (IsDerivedCachePath(path))
                return false;
            if (entry.HasSeparateTransferSize)
                return (kind == DownloadAssetKind.Texture && AssetPathClassifier.IsTexturePath(path))
                    || (kind == DownloadAssetKind.Model && AssetPathClassifier.IsModelPath(path));
            return kind != DownloadAssetKind.EffectTexture || !entry.IsCacheEntry
                || AssetPathClassifier.IsEffectTexturePath(path) || !Path.HasExtension(path);
        }
    }

    internal string? ResolveDownloadSourcePath(string hash, DownloadAssetKind kind, string? extension, bool cacheOnly = false)
    {
        var (entry, path) = FindDownloadSource(hash, kind, cacheOnly);
        if (entry is not { IsCacheEntry: true } || string.IsNullOrEmpty(extension) || Path.HasExtension(path))
            return path;

        if (MigrateFileHashToExtension(entry, extension) is { } migrated)
            return GetExistingDownloadPath(migrated, null);

        return kind == DownloadAssetKind.EffectTexture
            ? FindOriginalDownloadSource(hash, ".atex", cacheOnly).Path
            : FindDownloadSource(hash, kind, cacheOnly).Path;
    }

    private static string? GetExistingDownloadPath(FileCacheEntity entry, string? checkedPath)
    {
        var path = entry.ResolvedFilepath;
        return string.Equals(path, checkedPath, StringComparison.Ordinal) || File.Exists(path) ? path : null;
    }

    internal FileCacheEntity? FindOriginalWithExtension(string hash, string extension, bool cacheOnly = false)
        => FindOriginalDownloadSource(hash, extension, cacheOnly).Entry;

    internal (FileCacheEntity? Entry, string? Path) FindOriginalDownloadSource(string hash, string extension, bool cacheOnly = false)
        => _fileCacheIndex.TryGetByHash(FileCacheKey.NormalizeHash(hash), out var entries)
            ? FindFirstValidatedPreferredEntry(entries, cacheOnly, entry => !entry.HasSeparateTransferSize
                && !IsDerivedCachePath(entry.PrefixedFilePath) && ManagedAssetPathUtils.HasExtension(entry.PrefixedFilePath, extension))
            : default;

    public bool HasUsableCacheEntryByHash(string hash) => GetPreferredFileCacheByHash(hash, cacheOnly: true).Entry is not null;

    internal string? ResolveUsableManagedCachePathByHash(string hash)
        => ResolveDownloadSourcePath(hash, DownloadAssetKind.Original, null, cacheOnly: true);

    internal bool TouchManagedCachePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string root;
        lock (_usageRootLock)
        {
            if (_usageClosing)
                return false;
            root = RefreshCacheInventoryRootLocked();
            if (_cacheInventory.TryRecordKnownUse(path, DateTime.UtcNow))
                return true;
        }
        return TouchUntrackedManagedCachePath(path, root);
    }

    private bool TouchUntrackedManagedCachePath(string path, string root)
    {
        if (!CanMutateCacheFilePath(path))
            return false;

        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            path = Path.GetFullPath(path);
            var usedAtUtc = DateTime.UtcNow;
            lock (_usageRootLock)
            {
                if (_usageClosing || !string.Equals(root, _configService.Current.CacheFolder, StringComparison.Ordinal))
                    return false;
                RefreshCacheInventoryRootLocked();
                _cacheInventory.RecordUse(path, usedAtUtc);
            }
            NotifyCachePathUsed(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not record cache use for {Path}", path);
            return false;
        }
    }

    bool IManagedCachePathIdentitySource.TrySnapshotManagedCachePaths(
        IReadOnlyCollection<string> paths,
        out ImmutableArray<ManagedCachePathIdentity> identities)
        => TrySnapshotManagedCachePaths(paths, out identities);

    bool IManagedCachePathIdentitySource.ValidateStableManagedCachePaths(
        ImmutableArray<ManagedCachePathIdentity> identities)
        => ValidateStableManagedCachePaths(identities);

    void IManagedCachePathIdentitySource.TouchManagedCachePaths(
        ImmutableArray<ManagedCachePathIdentity> identities)
        => TouchManagedCachePaths(identities.Select(static identity => identity.Path));

    private bool TrySnapshotManagedCachePaths(
        IReadOnlyCollection<string> paths,
        out ImmutableArray<ManagedCachePathIdentity> identities)
    {
        var byPrefixedPath = new Dictionary<string, ManagedCachePathIdentity>(
            paths.Count,
            StringComparer.OrdinalIgnoreCase);

        lock (_mutationSync)
        {
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || !CanMutateCacheFilePath(path))
                {
                    identities = default;
                    return false;
                }

                var prefixedPath = NormalizeToPrefixedPath(path);
                if (string.IsNullOrWhiteSpace(prefixedPath)
                    || !_fileCacheIndex.TryGetByPath(prefixedPath, out var entry)
                    || !entry.IsCacheEntry
                    || entry.IsWrappedLz4
                    || string.IsNullOrWhiteSpace(entry.ResolvedFilepath)
                    || !CanMutateCacheFilePath(entry.ResolvedFilepath)
                    || !File.Exists(entry.ResolvedFilepath)
                    || !FileCacheKey.TryNormalizeHash(entry.LookupHash, out var lookupHash)
                    || !FileCacheKey.TryNormalizeHash(entry.EffectiveContentHash, out var contentHash))
                {
                    identities = default;
                    return false;
                }

                byPrefixedPath[prefixedPath] = new ManagedCachePathIdentity(
                    prefixedPath,
                    entry.ResolvedFilepath,
                    lookupHash,
                    contentHash);
            }
        }

        identities =
        [
            .. byPrefixedPath.Values.OrderBy(
                static identity => identity.PrefixedPath,
                StringComparer.OrdinalIgnoreCase),
        ];
        return true;
    }

    /// <summary>
    /// Returns every content-addressed identity by which the current cache index refers to
    /// <paramref name="path"/>. A legacy cache entry can be named by its SHA-1 lookup hash
    /// while exposing its BLAKE3 content hash to a consumer; eviction must reserve both.
    /// </summary>
    internal ImmutableArray<string> GetManagedCacheHashesForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        var prefixedPath = NormalizeToPrefixedPath(path);
        if (!prefixedPath.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase))
            return [];

        var temporaryUpload = GetWrappedUploadTempHash(Path.GetFileName(path.AsSpan()));
        if (!_fileCacheIndex.TryGetByPath(prefixedPath, out var entry))
            return temporaryUpload is null ? [] : [temporaryUpload];
        HashSet<string> hashes = new(StringComparer.Ordinal);
        if (temporaryUpload is not null)
            hashes.Add(temporaryUpload);
        if (FileCacheKey.TryNormalizeHash(entry.LookupHash, out var lookupHash))
        {
            hashes.Add(lookupHash);
        }

        if (FileCacheKey.TryNormalizeHash(entry.EffectiveContentHash, out var contentHash))
        {
            hashes.Add(contentHash);
        }

        return [.. hashes.Order(StringComparer.Ordinal)];
    }

    private bool ValidateStableManagedCachePaths(
        ImmutableArray<ManagedCachePathIdentity> identities)
    {
        if (identities.IsDefault)
        {
            return false;
        }

        foreach (var identity in identities)
        {
            try
            {
                if (!FileCacheHashService.TryValidateStableRawFileHash(
                        identity.Path,
                        identity.ContentHash,
                        out var matches)
                    || !matches)
                {
                    return false;
                }
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
            {
                _logger.LogDebug(
                    exception,
                    "Could not validate surviving managed-cache path {Path}",
                    identity.Path);
                return false;
            }
        }

        return true;
    }

    private (FileCacheEntity? Entry, string? CheckedPath) GetPreferredFileCacheByHash(string hash, bool cacheOnly)
    {
        hash = FileCacheKey.NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return default;
        }

        if (TryGetValidatedLookupHint(hash, cacheOnly, out var cachedEntry))
        {
            return (cachedEntry, null);
        }

        if (!_fileCacheIndex.TryGetByHash(hash, out var entries))
            return default;

        bool hasAlternatives = entries.Count > 1;
        var result = hasAlternatives ? GetPreferredFileCacheHint(hash, entries, cacheOnly) : default;
        bool rememberPreferred = hasAlternatives && result.Entry is null;
        if (result.Entry is null)
            result = FindPreferredFileCache(entries, cacheOnly);

        if (result.Entry is { } validated)
        {
            string indexedHash = validated.Hash;
            string key = string.Equals(indexedHash, hash, StringComparison.Ordinal) ? indexedHash : hash;
            string path = FileCacheKey.NormalizePath(validated.PrefixedFilePath);
            var validatedEntries = GetValidatedLookupHintDictionary(cacheOnly);
            if (string.IsNullOrWhiteSpace(path))
            {
                validatedEntries.TryRemove(key, out _);
                return result;
            }

            if (rememberPreferred)
                GetPreferredEntryHintDictionary(cacheOnly)[key] = path;

            validatedEntries[key] = new(path, DateTime.UtcNow.Add(ValidatedLookupCacheLifetime).Ticks);
        }

        return result;
    }

    private bool TryGetValidatedLookupHint(string hash, bool cacheOnly, out FileCacheEntity? entry)
    {
        entry = null;

        var validatedEntries = GetValidatedLookupHintDictionary(cacheOnly);
        if (!validatedEntries.TryGetValue(hash, out var cached))
        {
            return false;
        }

        if (cached.ExpiresAtUtcTicks > DateTime.UtcNow.Ticks
            && _fileCacheIndex.TryGetByPath(cached.PrefixedPath, out var cachedEntry)
            && string.Equals(cachedEntry.Hash, hash, StringComparison.OrdinalIgnoreCase)
            && IsEligiblePreferredEntry(cachedEntry, cacheOnly))
        {
            entry = cachedEntry;
            return true;
        }

        validatedEntries.TryRemove(new KeyValuePair<string, ValidatedLookupCacheEntry>(hash, cached));
        return false;
    }

    private (FileCacheEntity? Entry, string? CheckedPath) GetPreferredFileCacheHint(
        string hash,
        FileCacheEntries entries,
        bool cacheOnly)
    {
        var preferredEntries = GetPreferredEntryHintDictionary(cacheOnly);
        if (!preferredEntries.TryGetValue(hash, out var preferredPath))
            return default;

        var preferredEntry = FindEntryByPath(entries, preferredPath);
        if (preferredEntry == null
            || !IsEligiblePreferredEntry(preferredEntry, cacheOnly))
        {
            preferredEntries.TryRemove(new KeyValuePair<string, string>(hash, preferredPath));
            return default;
        }

        var validated = GetValidatedFileCache(preferredEntry, out var checkedPath, CancellationToken.None);
        if (validated == null || !IsEligiblePreferredEntry(validated, cacheOnly))
        {
            preferredEntries.TryRemove(new KeyValuePair<string, string>(hash, preferredPath));
            return default;
        }

        return (validated, checkedPath);
    }

    private (FileCacheEntity? Entry, string? CheckedPath) FindPreferredFileCache(FileCacheEntries entries, bool cacheOnly)
    {
        if (cacheOnly || entries.Count == 1)
        {
            return FindFirstValidatedPreferredEntry(entries, cacheOnly, static entry => !IsDerivedCachePath(entry.PrefixedFilePath));
        }

        var external = FindFirstValidatedPreferredEntry(entries, cacheOnly, static entry
            => entry.PrefixedFilePath.Contains(PenumbraPrefix, StringComparison.Ordinal)
                && !IsDerivedCachePath(entry.PrefixedFilePath));
        return external.Entry is not null ? external
            : FindFirstValidatedPreferredEntry(entries, cacheOnly, static entry
                => !entry.PrefixedFilePath.Contains(PenumbraPrefix, StringComparison.Ordinal)
                   && !IsDerivedCachePath(entry.PrefixedFilePath));
    }

    private (FileCacheEntity? Entry, string? CheckedPath) FindFirstValidatedPreferredEntry(
        FileCacheEntries entries,
        bool cacheOnly,
        Func<FileCacheEntity, bool> predicate)
    {
        foreach (var candidate in entries)
        {
            if (!IsEligiblePreferredEntry(candidate, cacheOnly) || !predicate(candidate))
            {
                continue;
            }

            var validated = GetValidatedFileCache(candidate, out var checkedPath, CancellationToken.None);
            if (validated is not null && IsEligiblePreferredEntry(validated, cacheOnly) && predicate(validated)
                && GetExistingDownloadPath(validated, checkedPath) is { } path)
                return (validated, path);
        }

        return default;
    }

    private static FileCacheEntity? FindEntryByPath(FileCacheEntries entries, string path)
    {
        foreach (var entry in entries)
        {
            if (string.Equals(entry.PrefixedFilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private void InvalidatePreferredEntryHints(string hash)
    {
        hash = FileCacheKey.NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        _preferredGeneralEntriesByHash.TryRemove(hash, out _);
        _preferredCacheEntriesByHash.TryRemove(hash, out _);
        _validatedGeneralEntriesByHash.TryRemove(hash, out _);
        _validatedCacheEntriesByHash.TryRemove(hash, out _);
        _preferredMutableManagedPathsByHash.TryRemove(hash, out _);
    }

    internal void InvalidateFileCachePath(string? path, bool invalidateEntry = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        FileCachePathInvalidated?.Invoke(path);
        if (!invalidateEntry)
            return;

        var prefixedPath = NormalizeToPrefixedPath(path);
        if (string.IsNullOrEmpty(prefixedPath))
        {
            return;
        }

        lock (GetKeyStripe(_pathLocks, prefixedPath))
        {
            if (!_fileCacheIndex.TryGetByPath(prefixedPath, out var entry))
            {
                return;
            }

            entry.VerifiedFileLength = null;
            InvalidatePreferredEntryHints(entry.Hash);
        }
    }

    internal void InvalidateExternalFileCacheVerification()
    {
        foreach (var entry in GetAllFileCaches())
        {
            if (!entry.IsCacheEntry)
            {
                lock (GetKeyStripe(_pathLocks, entry.PrefixedFilePath))
                {
                    if (_fileCacheIndex.TryGetByPath(entry.PrefixedFilePath, out var current))
                    {
                        current.VerifiedFileLength = null;
                    }
                }
            }
        }

        _validatedGeneralEntriesByHash.Clear();
    }

    private ConcurrentDictionary<string, string> GetPreferredEntryHintDictionary(bool cacheOnly)
        => cacheOnly ? _preferredCacheEntriesByHash : _preferredGeneralEntriesByHash;

    private ConcurrentDictionary<string, ValidatedLookupCacheEntry> GetValidatedLookupHintDictionary(bool cacheOnly)
        => cacheOnly ? _validatedCacheEntriesByHash : _validatedGeneralEntriesByHash;

    internal void PruneExpiredValidatedLookupHints(long nowUtcTicks)
    {
        Prune(_validatedCacheEntriesByHash);
        Prune(_validatedGeneralEntriesByHash);

        void Prune(ConcurrentDictionary<string, ValidatedLookupCacheEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (entry.Value.ExpiresAtUtcTicks <= nowUtcTicks)
                    entries.TryRemove(entry);
            }
        }
    }

    private static bool IsEligiblePreferredEntry(FileCacheEntity entry, bool cacheOnly)
    {
        if (entry.IsWrappedLz4)
        {
            return false;
        }

        return !cacheOnly || entry.IsCacheEntry;
    }

    public Dictionary<string, FileCacheEntity?> LookupFileCachesByPaths(string[] paths)
        => ResolveFileCachesByPaths(paths, FileCachePathResolveMode.None);

    internal void RefreshConvertedFile(string path, bool allowPenumbraMutation)
    {
        if (!CanMutateManagedFilePath(path, allowPenumbraMutation))
            return;

        try
        {
            string key = NormalizeToPrefixedPath(path);
            string? lookup = FileCacheKey.TryGetFileNameHash(path, out var hash) ? hash : null;
            lock (GetKeyStripe(_pathLocks, key))
            {
                if (_fileCacheIndex.TryGetByPath(key, out var entry))
                {
                    if (RefreshFileContent(entry, lookup, CancellationToken.None) != FileCacheRefreshResult.Unavailable)
                        return;
                }
                else if (CreateEntryForPath(path, key, CancellationToken.None, lookup) is not null)
                    return;
            }
            _logger.LogDebug("Deferring cache refresh for converted file {Path}", path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh converted file {Path}", path);
        }
        ReportCacheInventoryDirty();
    }

    public Dictionary<string, FileCacheEntity?> GetValidatedFileCachesByPaths(string[] paths)
        => ResolveFileCachesByPaths(paths, FileCachePathResolveMode.ValidateExisting);

    public Dictionary<string, FileCacheEntity?> SyncFileCachesByPaths(string[] paths)
        => ResolveFileCachesByPaths(paths, FileCachePathResolveMode.ValidateExisting | FileCachePathResolveMode.CreateMissing);

    public Dictionary<string, FileCacheEntity?> RefreshFileCachesByPaths(string[] paths)
        => ResolveFileCachesByPaths(paths, FileCachePathResolveMode.CreateMissing | FileCachePathResolveMode.RefreshExisting);

    private Dictionary<string, FileCacheEntity?> ResolveFileCachesByPaths(string[] paths, FileCachePathResolveMode mode)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCachePathResolution);
        var result = new Dictionary<string, FileCacheEntity?>(paths.Length, FileCacheKey.LookupPathComparer);
        var validateExisting = mode.HasFlag(FileCachePathResolveMode.ValidateExisting);
        var createMissing = mode.HasFlag(FileCachePathResolveMode.CreateMissing);
        var refreshExisting = mode.HasFlag(FileCachePathResolveMode.RefreshExisting);

        foreach (var originalPath in paths)
        {
            if (result.ContainsKey(originalPath))
                continue;

            if (string.IsNullOrEmpty(originalPath))
            {
                result[originalPath] = null;
                continue;
            }

            var normalized = NormalizeToPrefixedPath(originalPath);
            if (string.IsNullOrEmpty(normalized))
            {
                result[originalPath] = null;
                continue;
            }

            if (_fileCacheIndex.TryGetByPath(normalized, out var existing))
            {
                result[originalPath] = ResolveExistingFileCache(existing, validateExisting, refreshExisting);
                continue;
            }

            if (!createMissing)
            {
                result[originalPath] = null;
                continue;
            }

            var pathLock = GetKeyStripe(_pathLocks, normalized);
            lock (pathLock)
            {
                if (_fileCacheIndex.TryGetByPath(normalized, out existing))
                {
                    result[originalPath] = ResolveExistingFileCache(existing, validateExisting, refreshExisting);
                    continue;
                }

                result[originalPath] = CreateEntryForPath(originalPath, normalized, CancellationToken.None);
            }
        }

        return result;
    }

    private FileCacheEntity? ResolveExistingFileCache(FileCacheEntity existing, bool validate, bool refresh)
    {
        if (!refresh)
        {
            return validate ? GetValidatedFileCache(existing) : existing;
        }

        if (!File.Exists(existing.ResolvedFilepath))
        {
            RemoveIndexedEntry(existing);
            return null;
        }

        if (RefreshFileContent(existing) == FileCacheRefreshResult.Unavailable)
            return null;
        return _fileCacheIndex.TryGetByPath(existing.PrefixedFilePath, out var refreshed)
            ? GetValidatedFileCache(refreshed)
            : null;
    }

    public string GetFileHashByPath(string path, CancellationToken cancellationToken = default)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCachePathHashing);
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = NormalizeToPrefixedPath(path);
        return string.IsNullOrEmpty(normalized)
            ? string.Empty
            : GetFileHashByPrefixedPath(path, normalized, cancellationToken);
    }

    public Dictionary<string, string> GetFileHashesByPaths(
        string[] paths,
        CancellationToken cancellationToken = default)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCachePathHashing);
        VerifyExistingExternalEntries(paths, cancellationToken);
        var result = new Dictionary<string, string>(paths.Length, FileCacheKey.LookupPathComparer);
        var hashesByNormalizedPath = new Dictionary<string, string>(paths.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var originalPath in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(originalPath))
            {
                result[originalPath] = string.Empty;
                continue;
            }

            var normalized = NormalizeToPrefixedPath(originalPath);
            if (string.IsNullOrEmpty(normalized))
            {
                result[originalPath] = string.Empty;
                continue;
            }

            if (hashesByNormalizedPath.TryGetValue(normalized, out var existingHash))
            {
                result[originalPath] = existingHash;
                continue;
            }

            var hash = GetFileHashByPrefixedPath(originalPath, normalized, cancellationToken);
            hashesByNormalizedPath[normalized] = hash;
            result[originalPath] = hash;
        }

        return result;
    }

    private string GetFileHashByPrefixedPath(string originalPath, string normalized, CancellationToken cancellationToken)
    {
        if (_fileCacheIndex.TryGetByPath(normalized, out var existing))
        {
            return GetCurrentIdentityHash(existing, originalPath, cancellationToken);
        }

        var pathLock = GetKeyStripe(_pathLocks, normalized);
        lock (pathLock)
        {
            if (_fileCacheIndex.TryGetByPath(normalized, out existing))
            {
                return GetCurrentIdentityHash(existing, originalPath, cancellationToken);
            }

            return CreateEntryForPath(originalPath, normalized, cancellationToken)?.Hash ?? string.Empty;
        }
    }

    private FileCacheEntity? CreateEntryForPath(string path, string normalized, CancellationToken cancellationToken, string? managedLookupHash = null)
    {
        if (normalized.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase))
            return CreateCacheEntry(path, managedLookupHash, cancellationToken);
        if (normalized.StartsWith(PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
            return CreateFileEntry(path, cancellationToken);
        return CreateFileEntry(path, cancellationToken) ?? CreateCacheEntry(path, managedLookupHash, cancellationToken);
    }

    private void VerifyExistingExternalEntries(string[] paths, CancellationToken cancellationToken)
    {
        if (paths.Length < MinimumParallelHashPathCount || FileCacheHashService.MaximumIdentityCheckConcurrency == 1)
        {
            return;
        }

        var entries = new Dictionary<string, (FileCacheEntity Entity, bool RefreshIdentity)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            var normalized = NormalizeToPrefixedPath(path);
            if (string.IsNullOrEmpty(normalized)
                || !_fileCacheIndex.TryGetByPath(normalized, out var entry)
                || entry.IsCacheEntry)
            {
                continue;
            }

            var refreshIdentity = ShouldRefreshToPrimaryIdentity(entry);
            if (refreshIdentity || !entry.ContentHashVerified)
            {
                entries.TryAdd(normalized, (entry, refreshIdentity));
            }
        }

        if (entries.Count < MinimumParallelHashPathCount)
        {
            return;
        }

        Parallel.ForEach(
            entries.Values,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = FileCacheHashService.MaximumIdentityCheckConcurrency,
            },
            item =>
            {
                try
                {
                    if (item.RefreshIdentity)
                    {
                        TryRefreshExternalFileIdentity(item.Entity, out _, cancellationToken);
                    }
                    else
                    {
                        _ = GetValidatedFileCache(item.Entity, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogTrace(ex, "Could not verify external cache entry {Path} before result collection", item.Entity.ResolvedFilepath);
                }
            });
    }

    private string GetCurrentIdentityHash(
        FileCacheEntity existing,
        string originalPath,
        CancellationToken cancellationToken)
    {
        if (ShouldRefreshToPrimaryIdentity(existing)
            && TryRefreshExternalFileIdentity(existing, out var refreshedHash, cancellationToken))
        {
            return refreshedHash;
        }

        var fileCache = _fileCacheIndex.TryGetByPath(existing.PrefixedFilePath, out var current)
            ? GetValidatedFileCache(current, cancellationToken)
            : null;
        if (fileCache == null)
        {
            fileCache = CreateEntryForPath(originalPath, existing.PrefixedFilePath, cancellationToken);
        }

        if (fileCache == null)
        {
            return string.Empty;
        }

        if (!ShouldRefreshToPrimaryIdentity(fileCache))
        {
            return fileCache.Hash;
        }

        return RefreshFileContent(fileCache, cancellationToken: cancellationToken) == FileCacheRefreshResult.Unavailable ? string.Empty : fileCache.Hash;
    }

    private bool TryRefreshExternalFileIdentity(
        FileCacheEntity fileCache,
        out string hash,
        CancellationToken cancellationToken)
    {
        var pathLock = GetKeyStripe(_pathLocks, fileCache.PrefixedFilePath);
        lock (pathLock)
        {
            if (!_fileCacheIndex.TryGetByPath(fileCache.PrefixedFilePath, out var current))
            {
                hash = string.Empty;
                return false;
            }

            if (!ShouldRefreshToPrimaryIdentity(current))
            {
                hash = string.Empty;
                return false;
            }

            current = ReplacePathPrefixes(current);
            var resolvedPath = current.ResolvedFilepath;
            if (string.IsNullOrEmpty(resolvedPath))
            {
                hash = string.Empty;
                return false;
            }

            try
            {
                if (!FileCacheHashService.TryComputeStableRawFileHashes(resolvedPath, out var hashes, out var file, cancellationToken))
                {
                    _logger.LogDebug(
                        "Deferring file cache identity refresh while Penumbra file is changing: {Path}",
                        resolvedPath);
                    RemoveIndexedEntry(current);
                    hash = string.Empty;
                    return false;
                }

                var expectedHash = hashes.Get(Crypto.DetectAlgo(current.EffectiveContentHash));
                if (!string.Equals(expectedHash, current.EffectiveContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Penumbra file {Path} no longer matches cached hash {Hash}; updating its file cache entry",
                        resolvedPath,
                        current.Hash);
                }

                var result = ApplyComputedFileMetadata(current, new(hashes.Get(_fileTransferOrchestrator.PreferredFileHashAlgorithm), file));
                hash = result == FileCacheRefreshResult.Unavailable ? string.Empty : current.Hash;
                return hash.Length != 0;
            }
            catch (FileNotFoundException)
            {
                _logger.LogDebug("Removing stale Penumbra file cache entry for missing file: {Path}", resolvedPath);
                RemoveIndexedEntry(current);
                hash = string.Empty;
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not refresh Penumbra file identity for {Path}", resolvedPath);
                RemoveIndexedEntry(current);
                hash = string.Empty;
                return false;
            }
        }
    }

    public void RemoveHashedFile(string hash, string prefixedFilePath, bool removeDerivedFiles = true)
    {
        lock (_mutationSync)
        {
            RemoveHashedFileInternal(hash, prefixedFilePath, removeDerivedFiles, persistMutation: true);
        }
    }

    internal bool RemoveIndexedEntry(FileCacheEntity entry)
    {
        lock (_mutationSync)
        {
            if (!IsIndexedEntry(entry))
                return false;
            RemoveHashedFileInternal(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: false, persistMutation: true);
            return true;
        }
    }

    internal bool MoveFileCachePath(FileCacheEntity entry, string newPath)
        => RelocateIndexedEntry(entry, newPath) is not null;

    private FileCacheEntity? RelocateIndexedEntry(FileCacheEntity entry, string newPath, string? sourceToRename = null)
    {
        var prefix = entry.IsCacheEntry ? CachePrefix : PenumbraPrefix;
        var root = entry.IsCacheEntry ? CacheFolder : _getModDirectory();
        if (!FileCacheKey.TryBuildPrefixedPath(newPath, root, prefix, out var newPrefixedPath, out _)
            || string.Equals(entry.PrefixedFilePath, newPrefixedPath, StringComparison.Ordinal))
        {
            return null;
        }

        return WithPathLocks(entry.PrefixedFilePath, newPrefixedPath, () =>
        {
            lock (_mutationSync)
            {
                if (!_fileCacheIndex.TryGetByPath(entry.PrefixedFilePath, out var current)
                    || !ReferenceEquals(current, entry))
                {
                    return null;
                }

                var replacement = ReplacePathPrefixes(new FileCacheEntity(
                    current.Hash,
                    newPrefixedPath,
                    current.LastModifiedTicks,
                    current.Size,
                    current.CompressedSize,
                    current.ContentHash,
                    current.Generation));
                replacement.VerifiedFileLength = current.VerifiedFileLength;

                using var reservation = sourceToRename is null ? null : _cacheLeaseRegistry.BeginEvictionBatch();
                if (reservation is not null && (_fileCacheIndex.ContainsPath(newPrefixedPath) || File.Exists(newPath)
                    || !TryReserveCacheArtifact(reservation, sourceToRename!, current.Hash)))
                    return null;

                if (!string.Equals(replacement.ResolvedFilepath, Path.GetFullPath(newPath), CachePathUtils.LocalPathComparison)
                    || !string.Equals(root, entry.IsCacheEntry ? CacheFolder : _getModDirectory(), CachePathUtils.LocalPathComparison))
                    return null;

                if (sourceToRename is not null)
                    File.Move(sourceToRename, newPath);
                else if (_fileCacheIndex.TryGetByPath(newPrefixedPath, out var existing)
                    && !ReferenceEquals(existing, current))
                {
                    RemoveHashedFileInternal(
                        existing.Hash,
                        existing.PrefixedFilePath,
                        removeDerivedFiles: false,
                        persistMutation: true);
                }

                if (!_fileCacheIndex.ReplacePath(entry.PrefixedFilePath, replacement))
                {
                    return null;
                }

                InvalidatePreferredEntryHints(current.Hash);
                MarkMutation(_mutationPersistenceService.AppendDelete(current.Hash, current.PrefixedFilePath));
                MarkMutation(_mutationPersistenceService.AppendUpsert(replacement));
                if (sourceToRename is not null)
                {
                    ReportCachePathRemoved(sourceToRename);
                    ReportCachePathAddedOrUpdated(newPath);
                }
                return replacement;
            }
        });
    }

    private void RemoveHashedFileInternal(
        string hash,
        string prefixedFilePath,
        bool removeDerivedFiles,
        bool persistMutation,
        CacheInventoryNotificationBatch? notificationBatch = null)
    {
        hash = FileCacheKey.NormalizeHash(hash);
        var normalizedPath = FileCacheKey.NormalizePath(prefixedFilePath);
        var removedHash = false;
        var removedEntry = false;
        FileCacheEntity? removedEntity = null;
        string? removedResolvedPath = null;

        if (_fileCacheIndex.TryGetByPath(normalizedPath, out var existingByPath))
        {
            hash = existingByPath.Hash;
            prefixedFilePath = existingByPath.PrefixedFilePath;
        }

        InvalidatePreferredEntryHints(hash);

        if (_fileCacheIndex.Remove(normalizedPath, out removedEntity, out removedHash))
        {
            removedEntry = true;
            if (removedEntity is { IsCacheEntry: true } && !string.IsNullOrWhiteSpace(removedEntity.ResolvedFilepath))
            {
                removedResolvedPath = removedEntity.ResolvedFilepath;
            }
            _logger.LogTrace("Removed entry from DB for hash {hash}", hash);
        }

        if (removedEntry && !string.IsNullOrWhiteSpace(removedResolvedPath))
        {
            if (notificationBatch is null)
            {
                NotifyCachePathRemoved(removedResolvedPath);
            }
            else
            {
                notificationBatch.CompleteWithDirty();
            }
        }

        if (removedEntry && persistMutation)
        {
            MarkMutation(_mutationPersistenceService.AppendDelete(hash, prefixedFilePath));
        }

        if (removeDerivedFiles && removedHash)
        {
            RemoveDerivedCacheFiles(hash, notificationBatch);
        }

        if (removedHash)
        {
            NotifyHashRemoved(hash);
        }
    }

    private void NotifyHashRemoved(string hash)
    {
        try
        {
            HashRemoved?.Invoke(hash);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying hash removal for {hash}", hash);
        }
    }

    internal bool RegisterOptimizedFile(string hash, string sourcePath, string destination, bool keepOriginal)
    {
        var published = false;
        try
        {
            var root = CacheFolder;
            if (keepOriginal || !FileCacheKey.TryBuildPrefixedPath(Path.GetFullPath(sourcePath), root, CachePrefix, out var sourceKey, out _)
                || !FileCacheKey.TryBuildPrefixedPath(Path.GetFullPath(destination), root, CachePrefix, out var destinationKey, out _)
                || string.Equals(sourceKey, destinationKey, StringComparison.OrdinalIgnoreCase)
                || !_fileCacheIndex.TryGetByPath(sourceKey, out var source)
                || !MatchesIndexedPath(source, sourceKey)
                || !CanMutateCacheFilePath(sourcePath) || !CanMutateCacheFilePath(destination))
                return false;

            if (!FileCacheHashService.TryComputeStableRawFileHash(destination, Crypto.DetectAlgo(hash), out var output, CancellationToken.None))
                return false;

            lock (_mutationSync)
            {
                if (!string.Equals(root, CacheFolder, StringComparison.Ordinal) || !IsIndexedEntry(source)
                    || !string.Equals(source.Hash, hash, StringComparison.OrdinalIgnoreCase)
                    || (_fileCacheIndex.TryGetByPath(destinationKey, out var existing)
                        && !MatchesIndexedPath(existing, destinationKey)))
                    return false;

                var generation = source.Generation;
                var found = generation is null
                    ? FileCacheHashService.TryReadFileMetadata(new FileInfo(sourcePath), out var original)
                    : FileGenerationIdentityReader.TryRead(sourcePath, out original, generation);
                if (!found || original.Identity != generation || HasFileMetadataChanged(source, original))
                    return false;

                var originalSize = source.Size ?? original.Length;
                if (TryStoreVerifiedFileCacheEntity(destination, hash, destinationKey, output, (originalSize, source.CompressedSize)) is null)
                    return false;
                published = true;
                UpdateSizeInfo(hash, original: originalSize);
                return TryDeleteManagedCacheArtifact(sourcePath, "original optimized asset", contentHash: hash,
                    onDeleted: () => RemoveHashedFileInternal(hash, sourceKey, removeDerivedFiles: false, persistMutation: true));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not replace original cache file {Path}", sourcePath);
            return false;
        }
        finally
        {
            if (!published)
                ReportCachePathAddedOrUpdated(destination);
        }

        bool MatchesIndexedPath(FileCacheEntity entry, string key)
            => string.Equals(entry.Hash, hash, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.PrefixedFilePath, key, CachePathUtils.LocalPathComparison);
    }

    public FileCacheRefreshResult RefreshFileMetadata(FileCacheEntity fileCache, bool computeProperties = true)
    {
        if (!computeProperties)
        {
            PersistFileCacheMetadata(fileCache);
            return FileCacheRefreshResult.Unchanged;
        }

        return RefreshFileContent(fileCache);
    }

    internal FileCacheRefreshResult RefreshFileContent(FileCacheEntity fileCache, string? managedLookupHash = null, CancellationToken cancellationToken = default)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheMetadataRefresh);
        lock (GetKeyStripe(_pathLocks, fileCache.PrefixedFilePath))
        {
            if (!IsIndexedEntry(fileCache))
                return FileCacheRefreshResult.Unavailable;

            ReplacePathPrefixes(fileCache);
            if (fileCache.IsWrappedLz4 && fileCache.IsCacheEntry)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return FileCacheHashService.ReadWrappedUploadMetadata(fileCache.ResolvedFilepath) is { } wrapped
                    ? ApplyComputedFileMetadata(fileCache, new(fileCache.Hash, wrapped.File), wrappedRawSize: wrapped.RawSize)
                    : FileCacheRefreshResult.Unavailable;
            }
            if (string.Equals(managedLookupHash, fileCache.Hash, StringComparison.OrdinalIgnoreCase))
                managedLookupHash = null;
            var algorithm = fileCache.IsCacheEntry
                ? Crypto.DetectAlgo(managedLookupHash ?? fileCache.EffectiveContentHash)
                : _fileTransferOrchestrator.PreferredFileHashAlgorithm;
            if (FileCacheHashService.TryComputeStableRawFileHash(fileCache.ResolvedFilepath, algorithm, out var snapshot, cancellationToken))
                return ApplyComputedFileMetadata(fileCache, snapshot, managedLookupHash);

            _logger.LogDebug("Deferring file cache refresh while the file is changing: {Path}", fileCache.ResolvedFilepath);
            if (!fileCache.IsCacheEntry)
                RemoveIndexedEntry(fileCache);
            return FileCacheRefreshResult.Unavailable;
        }
    }

    private FileCacheRefreshResult ApplyComputedFileMetadata(
        FileCacheEntity fileCache,
        FileCacheHashService.RawFileHashSnapshot snapshot,
        string? managedLookupHash = null, int? wrappedRawSize = null)
    {
        var oldHash = fileCache.LookupHash;
        var oldContentHash = fileCache.EffectiveContentHash;
        var computedHash = FileCacheKey.NormalizeHash(snapshot.Hash);
        var refreshedHash = fileCache.IsCacheEntry ? managedLookupHash ?? oldHash : computedHash;
        var lookupChanged = !string.Equals(oldHash, refreshedHash, StringComparison.OrdinalIgnoreCase);
        var changed = lookupChanged || !string.Equals(oldContentHash, computedHash, StringComparison.OrdinalIgnoreCase);

        lock (_mutationSync)
        {
            if (!IsIndexedEntry(fileCache) || !snapshot.File.IsCurrent(fileCache.ResolvedFilepath))
                return FileCacheRefreshResult.Unavailable;

            if (lookupChanged)
            {
                RemoveHashedFileInternal(oldHash, fileCache.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false);
            }

            fileCache.Hash = refreshedHash;
            fileCache.ContentHash = computedHash;
            if (wrappedRawSize.HasValue)
            {
                fileCache.Size = wrappedRawSize.Value;
                fileCache.CompressedSize = snapshot.File.Length;
            }
            else if (changed || fileCache.Size is null || !fileCache.HasSeparateTransferSize)
            {
                fileCache.Size = snapshot.File.Length;
                if (changed)
                    fileCache.CompressedSize = null;
            }
            fileCache.LastModifiedTicks = snapshot.File.LastModifiedTicks;
            fileCache.Generation = snapshot.File.Identity;
            fileCache.VerifiedFileLength = snapshot.File.Length;
            if (changed)
            {
                AddHashedFileInternal(fileCache, persistMutation: false);
            }
            else
            {
                _fileCacheIndex.Upsert(fileCache);
            }

            MarkMutation(_mutationPersistenceService.AppendUpsert(fileCache));
        }

        if (!changed)
        {
            return FileCacheRefreshResult.Unchanged;
        }

        return fileCache.PreservesLookupHashOnContentChange
            ? FileCacheRefreshResult.ContentChangedManagedEntry
            : FileCacheRefreshResult.ContentChangedExternalEntry;
    }

    private bool IsIndexedEntry(FileCacheEntity entry)
        => _fileCacheIndex.TryGetByPath(entry.PrefixedFilePath, out var indexed) && ReferenceEquals(indexed, entry);

    private void PersistFileCacheMetadata(FileCacheEntity fileCache)
    {
        lock (_mutationSync)
        {
            _fileCacheIndex.Upsert(fileCache);
            if (fileCache.IsCacheEntry)
            {
                ReportCachePathAddedOrUpdated(fileCache.ResolvedFilepath);
            }

            MarkMutation(_mutationPersistenceService.AppendUpsert(fileCache));
        }
    }

    public (FileState State, FileCacheEntity FileCache) ValidateFileCacheEntity(FileCacheEntity fileCache)
    {
        fileCache = ReplacePathPrefixes(fileCache);
        FileInfo fi = new(fileCache.ResolvedFilepath);

        if (!fi.Exists)
        {
            return (FileState.RequireDeletion, fileCache);
        }

        if (!FileCacheHashService.TryReadFileMetadata(fi, out var metadata) || HasFileMetadataChanged(fileCache, metadata))
        {
            return (FileState.RequireUpdate, fileCache);
        }

        return (FileState.Valid, fileCache);
    }

    private async Task<bool> WriteCheckpointAsync(
        CancellationToken cancellationToken = default,
        bool allowLegacyReplacement = false)
    {
        if (_legacyImportPending && !allowLegacyReplacement)
        {
            return false;
        }

        await _fileWriteSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var (entries, snapshotMutationVersion) = CaptureCheckpoint();
            try
            {
                await Task.Run(() => WriteSnapshot(entries, cancellationToken), cancellationToken).ConfigureAwait(false);
                TryFinalizeCheckpoint(snapshotMutationVersion);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to write file cache checkpoint");
                return false;
            }
        }
        finally
        {
            _fileWriteSemaphore.Release();
        }
    }

    private (FileCacheSnapshotEntry[] Entries, long MutationVersion) CaptureCheckpoint()
    {
        lock (_mutationSync)
        {
            return (_fileCacheIndex.GetPersistenceSnapshot(), _mutationVersion);
        }
    }

    private void WriteSnapshot(FileCacheSnapshotEntry[] entries, CancellationToken cancellationToken)
    {
        try
        {
            using (var stream = new FileStream(
                       SnapshotTempPath,
                       FileMode.Create,
                       FileAccess.ReadWrite,
                       FileShare.Read,
                       bufferSize: 1,
                       FileOptions.SequentialScan))
            {
                FileCacheSnapshot.Write(stream, entries, cancellationToken);
            }

            if (File.Exists(_snapshotPath))
            {
                File.Replace(SnapshotTempPath, _snapshotPath, SnapshotBackupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(SnapshotTempPath, _snapshotPath);
            }

            DeleteCheckpointArtifact(SnapshotBackupPath);
        }
        finally
        {
            DeleteCheckpointArtifact(SnapshotTempPath);
        }
    }

    private void DeleteCheckpointArtifact(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove file cache checkpoint artifact {Path}", path);
        }
    }

    private void TryFinalizeCheckpoint(long snapshotMutationVersion)
    {
        lock (_mutationSync)
        {
            if (_mutationVersion != snapshotMutationVersion)
            {
                _checkpointDirty = true;
                return;
            }

            _mutationPersistenceService.Clear();
            Interlocked.Exchange(ref _mutationCountSinceCheckpoint, 0);
            _checkpointDirty = false;
            _lastCheckpointUtc = DateTime.UtcNow;
        }
    }

    private void OnDownloadStarted(DownloadStartedMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.DownloadKey))
            _activeDownloads[message.DownloadKey] = 0;

        Volatile.Write(ref _lastDownloadActivityUtcTicks, DateTime.UtcNow.Ticks);
        NotifyCacheInventoryDirty();
    }

    private void OnDownloadFinished(DownloadFinishedMessage message)
    {
        Volatile.Write(ref _lastDownloadActivityUtcTicks, DateTime.UtcNow.Ticks);
        if (!string.IsNullOrWhiteSpace(message.DownloadKey))
            _activeDownloads.TryRemove(message.DownloadKey, out _);

        CacheDownloadFinished?.Invoke();
    }

    private void OnDownloadCleared(DownloadClearedMessage _)
    {
        Volatile.Write(ref _lastDownloadActivityUtcTicks, DateTime.UtcNow.Ticks);
        _activeDownloads.Clear();
        CacheDownloadFinished?.Invoke();
    }

    internal bool HasDownloadActivity(bool ignoreIdleDelay = false)
        => !_activeDownloads.IsEmpty || (!ignoreIdleDelay
            && DateTime.UtcNow.Ticks - Volatile.Read(ref _lastDownloadActivityUtcTicks) < DownloadIdleDelay.Ticks);

    public void RequestCheckpoint()
        => _checkpointDirty = true;

    private void RequestCheckpointAfterReplay()
    {
        Interlocked.Increment(ref _mutationVersion);
        Interlocked.Exchange(
            ref _mutationCountSinceCheckpoint,
            GetCheckpointMutationThreshold(_fileCacheIndex.Count));
        _checkpointDirty = true;
    }

    public Task ForceCheckpointAsync(CancellationToken cancellationToken = default)
        => TryCheckpointAsync(cancellationToken, force: true);

    private async Task TryCheckpointAsync(CancellationToken cancellationToken, bool force)
    {
        if (_legacyImportPending || !_checkpointDirty || (!force && !ShouldCheckpoint()))
        {
            return;
        }

        if (force)
        {
            await _checkpointSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!await _checkpointSemaphore.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (!_checkpointDirty || (!force && !ShouldCheckpoint()))
            {
                return;
            }

            if (!force && HasDownloadActivity())
            {
                return;
            }

            _lastCheckpointAttemptUtc = DateTime.UtcNow;
            await WriteCheckpointAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to checkpoint file cache");
        }
        finally
        {
            _checkpointSemaphore.Release();
        }
    }

    private bool ShouldCheckpoint()
    {
        if (!_checkpointDirty)
        {
            return false;
        }

        var mutationCount = Interlocked.Read(ref _mutationCountSinceCheckpoint);
        if (mutationCount >= GetCheckpointMutationThreshold(_fileCacheIndex.Count))
        {
            return DateTime.UtcNow - _lastCheckpointAttemptUtc >= CheckpointAttemptInterval;
        }

        return DateTime.UtcNow - _lastCheckpointUtc >= CheckpointStaleness;
    }

    internal static int GetCheckpointMutationThreshold(int entryCount)
        => Math.Max(MinimumCheckpointMutationThreshold, entryCount / CheckpointMutationEntryDivisor);

    public readonly record struct CacheRebuildResult(
        bool Success,
        string? Error,
        long OldFileSize,
        int OldEntryCount);

    public async Task<CacheRebuildResult> RebuildFromCacheFolderAsync(
        IProgress<(int current, int total, string? currentFile)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        long oldFileSize = 0;
        int oldEntryCount = 0;

        try
        {
            await _fileWriteSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            using (var notificationBatch = BeginCacheInventoryNotificationBatch(CacheInventoryBatchCompletion.Reset))
            {
                try
                {
                    oldEntryCount = _fileCacheIndex.Count;
                    var persistedPath = File.Exists(_snapshotPath) ? _snapshotPath : _legacyCsvPath;
                    if (File.Exists(persistedPath))
                    {
                        try
                        {
                            var oldFileInfo = new FileInfo(persistedPath);
                            oldFileSize = oldFileInfo.Length;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to read old file cache stats before rebuild");
                        }
                    }

                    File.Delete(_snapshotPath);
                    File.Delete(SnapshotBackupPath);
                    File.Delete(SnapshotTempPath);
                    File.Delete(_legacyCsvPath);
                    File.Delete(_legacyCsvPath + ".bak");
                    File.Delete(_legacyCsvPath + ".tmp");

                    _fileCacheIndex.Clear();
                    _preferredGeneralEntriesByHash.Clear();
                    _preferredCacheEntriesByHash.Clear();
                    _validatedGeneralEntriesByHash.Clear();
                    _validatedCacheEntriesByHash.Clear();
                    _preferredMutableManagedPathsByHash.Clear();
                    _sizeCache.Clear();
                    _mutationPersistenceService.Clear();
                    Interlocked.Exchange(ref _mutationCountSinceCheckpoint, 0);
                    _checkpointDirty = false;
                    NotifyCacheInventoryReset();

                    if (!string.IsNullOrWhiteSpace(CacheFolder) && Directory.Exists(CacheFolder))
                    {
                        var compressedFiles = new DirectoryInfo(CacheFolder).EnumerateFiles("*" + WrappedUploadExtension, SearchOption.TopDirectoryOnly)
                            .ToList();

                        var total = compressedFiles.Count;
                        var current = 0;

                        foreach (var fi in compressedFiles)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var filePath = fi.FullName;
                            current++;
                            progress?.Report((current, total, fi.Name));

                            try
                            {
                                if (!fi.Exists)
                                    continue;

                                if (!FileCacheKey.TryGetFileNameHash(fi.Name, out var hash))
                                {
                                    _logger.LogWarning("Skipping file with invalid hash name: {file}", filePath);
                                    continue;
                                }

                                var prefixedPath = CachePrefix + "\\" + fi.Name;
                                var entity = new FileCacheEntity(
                                    hash,
                                    prefixedPath,
                                    fi.LastWriteTimeUtc.Ticks,
                                    size: null,
                                    compressedSize: fi.Length,
                                    contentHash: hash);

                                entity.SetResolvedFilePath(filePath);
                                AddHashedFileInternal(entity, persistMutation: false, notificationBatch);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Failed to process cache file during rebuild: {file}", filePath);
                            }
                        }
                    }
                }
                finally
                {
                    _fileWriteSemaphore.Release();
                }

                if (!await WriteCheckpointAsync(cancellationToken, allowLegacyReplacement: true).ConfigureAwait(false))
                {
                    throw new IOException("Failed to save the rebuilt file cache index.");
                }

                if (_legacyImportPending)
                {
                    _legacyImportPending = false;
                }
            }

            _logger.LogInformation(
                "Cache rebuild complete. Replaced old index: {oldSize} bytes/{oldCount} entries.",
                oldFileSize, oldEntryCount);

            return new CacheRebuildResult(
                Success: true,
                Error: null,
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
        catch (OperationCanceledException)
        {
            return new CacheRebuildResult(
                Success: false,
                Error: "Operation was cancelled",
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rebuild file cache from folder");
            return new CacheRebuildResult(
                Success: false,
                Error: ex.Message,
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
    }

    public async Task<ClearLocalCacheResult> ClearLocalCacheStorageAsync(CancellationToken cancellationToken = default)
    {
        using var scanPause = PauseFileScanning(nameof(ClearLocalCacheStorageAsync));
        // Ignore cache leases for the manual storage clear function, since it's mostly used for testing things
        using var deletionBatch = _cacheLeaseRegistry.BeginEvictionBatch(ignoreLeases: true);
        var removedEntries = 0;
        var deletedFiles = 0;
        var deletedDirectories = 0;
        var cacheFolder = CacheFolder;
        HashSet<string> protectedPaths = new(StringComparer.OrdinalIgnoreCase);

        using var notificationBatch = BeginCacheInventoryNotificationBatch();
        FileCacheEntity[] cacheEntries;
        lock (_mutationSync)
        {
            cacheEntries = _fileCacheIndex.GetCacheSnapshot();

            foreach (var entry in cacheEntries)
            {
                if (!deletionBatch.TryReserve(entry.Hash)
                    || !deletionBatch.TryReserve(entry.EffectiveContentHash))
                {
                    if (!string.IsNullOrWhiteSpace(entry.ResolvedFilepath))
                    {
                        protectedPaths.Add(FileCacheKey.NormalizePath(entry.ResolvedFilepath));
                    }

                    continue;
                }

                RemoveHashedFileInternal(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false, notificationBatch);
                removedEntries++;
            }

            if (removedEntries > 0)
            {
                _sizeCache.Clear();
                Interlocked.Increment(ref _mutationVersion);
                Interlocked.Increment(ref _mutationCountSinceCheckpoint);
                _checkpointDirty = true;
                notificationBatch.CompleteWithDirty();
            }
        }

        if (!string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(cacheFolder, "*", SearchOption.AllDirectories);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not enumerate all files while clearing cache storage {directory}", cacheFolder);
                files = [];
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (protectedPaths.Contains(FileCacheKey.NormalizePath(file)))
                {
                    continue;
                }

                if (FileCacheKey.TryGetFileNameHash(file, out var hash)
                    && !deletionBatch.TryReserve(hash))
                {
                    protectedPaths.Add(FileCacheKey.NormalizePath(file));
                    continue;
                }

                if (!CanMutateCacheFilePath(file))
                {
                    _logger.LogWarning("Refusing to delete file outside managed cache roots: {path}", file);
                    continue;
                }

                try
                {
                    File.Delete(file);
                    deletedFiles++;
                    notificationBatch.CompleteWithDirty();
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Could not delete file {file} because it is in use.", file);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Could not delete file {file} due to access restrictions.", file);
                }
            }

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(cacheFolder, "*", SearchOption.AllDirectories)
                    .OrderByDescending(static directory => directory.Length)
                    .ToArray();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not enumerate all directories while clearing cache storage {directory}", cacheFolder);
                directories = [];
            }

            foreach (var directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!CanMutateCacheFilePath(directory))
                {
                    _logger.LogWarning("Refusing to delete directory outside managed cache roots: {path}", directory);
                    continue;
                }

                try
                {
                    if (Directory.EnumerateFileSystemEntries(directory).Any())
                    {
                        continue;
                    }

                    Directory.Delete(directory, recursive: false);
                    deletedDirectories++;
                    notificationBatch.CompleteWithDirty();
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Could not delete directory {directory} because it is in use.", directory);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Could not delete directory {directory} due to access restrictions.", directory);
                }
            }
        }

        var skippedProtectedHashes = deletionBatch.SkippedHashCount;
        if (skippedProtectedHashes > 0)
        {
            _logger.LogWarning(
                "Skipped {count} concurrently deleted cache hash(es) while clearing local storage",
                skippedProtectedHashes);
        }

        if (!await WriteCheckpointAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("Failed to save the updated file cache index.");
        }

        if (!string.IsNullOrWhiteSpace(cacheFolder))
        {
            try
            {
                DownloadArtifactPaths.EnsureDirectory(CacheFolder);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not recreate the download artifact directory after clearing cache storage");
            }
        }

        return new ClearLocalCacheResult(
            removedEntries,
            deletedFiles,
            deletedDirectories,
            skippedProtectedHashes);
    }

    private FileScanPause PauseFileScanning(string source)
    {
        _lightlessMediator.Publish(new HaltScanMessage(source));
        return new FileScanPause(this, source);
    }

    private void BackupUnsupportedCache(string suffix)
    {
        var sanitizedSuffix = string.IsNullOrWhiteSpace(suffix) ? "unsupported" : $"{suffix}.unsupported";
        var backupPath = _legacyCsvPath + "." + sanitizedSuffix;

        try
        {
            File.Move(_legacyCsvPath, backupPath, overwrite: true);
            _logger.LogWarning("Backed up unsupported file cache to {path}", backupPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to back up unsupported file cache to {path}", backupPath);
        }
    }

    internal FileCacheEntity? MigrateFileHashToExtension(FileCacheEntity fileCache, string extension)
    {
        var source = fileCache.ResolvedFilepath;
        if (!fileCache.IsCacheEntry || Path.HasExtension(source)
            || !ManagedAssetPathUtils.TryNormalizeExtension(extension, out var suffix))
            return null;

        var destination = source + suffix;
        if (!CanMutateCacheFilePath(source) || !CanMutateCacheFilePath(destination))
            return null;

        try
        {
            return RelocateIndexedEntry(fileCache, destination, source);
        }
        catch (Exception ex) when (IsUnavailableInventoryFileException(ex))
        {
            _logger.LogWarning(ex, "Failed to migrate entity {entity}", fileCache.PrefixedFilePath);
            return null;
        }
    }

    private void RemoveDerivedCacheFiles(string hash, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrWhiteSpace(cacheFolder))
        {
            return;
        }

        try
        {
            foreach (var path in TextureDownscaleService.EnumerateDownscaledCachePaths(cacheFolder, hash).ToArray())
                TryDeleteDerivedCacheFile(path, notificationBatch);
            foreach (var path in TextureDerivedCacheService.EnumerateXubc7CachePaths(cacheFolder, hash).ToArray())
                TryDeleteDerivedCacheFile(path, notificationBatch);
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to enumerate derived textures for {Hash}", hash);
            ReportCacheInventoryDirty(notificationBatch);
        }

        TryDeleteDerivedCacheFile(ModelDecimationCache.GetPath(cacheFolder, hash), notificationBatch);
    }

    private void TryDeleteDerivedCacheFile(string path, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        if (!CanMutateCacheFilePath(path))
        {
            _logger.LogWarning("Refusing to delete derived cache file outside managed cache roots: {path}", path);
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                if (notificationBatch is null)
                {
                    NotifyCachePathRemoved(path);
                }
                else
                {
                    notificationBatch.CompleteWithDirty();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to delete derived cache file {path}", path);
            ReportCacheInventoryDirty(notificationBatch);
        }
    }

    public bool CanMutateCacheFilePath(string? path)
        => CachePathUtils.IsCacheMutationAllowed(
            path,
            _configService.Current.CacheFolder,
            _getModDirectory());

    public bool CanMutateManagedFilePath(string? path, bool allowPenumbraMutations = false)
    {
        if (CanMutateCacheFilePath(path))
        {
            return true;
        }

        if (!allowPenumbraMutations)
        {
            return false;
        }

        return CachePathUtils.TryResolveMutationPath(
            path,
            _getModDirectory(),
            out _,
            out _);
    }

    public string? ResolveMutableManagedPath(
        string hash,
        string? preferredPath,
        string extension,
        bool allowPenumbraMutations = false)
    {
        hash = FileCacheKey.NormalizeHash(hash);
        if (!ManagedAssetPathUtils.TryNormalizeExtension(extension, out var normalizedExtension))
        {
            return null;
        }

        if (TryUseMutableManagedCandidate(preferredPath, normalizedExtension, allowPenumbraMutations, out var resolvedPath))
        {
            SetMutableManagedPathHint(hash, normalizedExtension, allowPenumbraMutations, resolvedPath);
            return resolvedPath;
        }

        if (!string.IsNullOrWhiteSpace(hash))
        {
            var directCachePath = GetCacheFilePath(hash, normalizedExtension.TrimStart('.'));
            if (TryUseMutableManagedCandidate(directCachePath, normalizedExtension, allowPenumbraMutations, out resolvedPath))
            {
                SetMutableManagedPathHint(hash, normalizedExtension, allowPenumbraMutations, resolvedPath);
                return resolvedPath;
            }

            if (TryGetMutableManagedPathHint(hash, normalizedExtension, allowPenumbraMutations, out resolvedPath))
            {
                return resolvedPath;
            }

            if (_fileCacheIndex.TryGetByHash(hash, out var fileCacheEntities))
            {
                foreach (var cacheEntry in fileCacheEntities)
                {
                    if (!allowPenumbraMutations && !cacheEntry.IsCacheEntry)
                    {
                        continue;
                    }

                    if (TryUseMutableManagedCandidate(cacheEntry.ResolvedFilepath, normalizedExtension, allowPenumbraMutations, out resolvedPath))
                    {
                        SetMutableManagedPathHint(hash, normalizedExtension, allowPenumbraMutations, resolvedPath);
                        return resolvedPath;
                    }
                }
            }
        }

        return null;
    }

    public string? ResolveBestCachePathByHash(string hash, string extension, bool includeDerivedCacheEntries = true)
    {
        if (!FileCacheKey.TryNormalizeHash(hash, out hash)
            || !ManagedAssetPathUtils.TryNormalizeExtension(extension, out var normalizedExtension))
        {
            return null;
        }

        var directCachePath = GetCacheFilePath(hash, normalizedExtension.TrimStart('.'));
        if (TryUseCachePathCandidate(directCachePath, normalizedExtension))
        {
            return directCachePath;
        }

        if (!_fileCacheIndex.TryGetByHash(hash, out var fileCacheEntities))
        {
            return null;
        }

        var (preferred, checkedPath) = GetPreferredFileCacheHint(hash, fileCacheEntities, cacheOnly: true);
        if (GetResolvedCacheCandidate(preferred, normalizedExtension, includeDerivedCacheEntries, checkedPath) is { } preferredPath)
            return preferredPath;

        foreach (var cacheEntry in fileCacheEntities)
        {
            if (GetResolvedCacheCandidate(cacheEntry, normalizedExtension, includeDerivedCacheEntries) is { } resolvedPath)
                return resolvedPath;
        }

        return null;
    }

    private bool TryUseMutableManagedCandidate(
        string? candidatePath,
        string normalizedExtension,
        bool allowPenumbraMutations,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!ManagedAssetPathUtils.HasExtension(candidatePath, normalizedExtension)
            || string.IsNullOrWhiteSpace(candidatePath)
            || !File.Exists(candidatePath)
            || !CanMutateManagedFilePath(candidatePath, allowPenumbraMutations))
        {
            return false;
        }

        resolvedPath = candidatePath;
        return true;
    }

    private string? GetResolvedCacheCandidate(FileCacheEntity? entry, string extension, bool includeDerived, string? checkedPath = null)
    {
        if (!IsEligible(entry))
            return null;

        var path = entry.ResolvedFilepath;
        var candidatePath = string.IsNullOrWhiteSpace(path) ? entry.PrefixedFilePath : path;
        if (!IsCachePathForExtension(candidatePath, extension))
            return null;

        if (checkedPath is not null && string.Equals(path, checkedPath, StringComparison.Ordinal))
            return checkedPath;

        var validated = GetValidatedFileCache(entry);
        return IsEligible(validated) && IsCachePathForExtension(validated.ResolvedFilepath, extension)
            ? validated.ResolvedFilepath : null;

        bool IsEligible([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] FileCacheEntity? candidate)
            => candidate is { IsCacheEntry: true } && (includeDerived || !IsDerivedCachePath(candidate.PrefixedFilePath));
    }

    private static bool TryUseCachePathCandidate(string? candidatePath, string normalizedExtension)
        => IsCachePathForExtension(candidatePath, normalizedExtension) && File.Exists(candidatePath);

    private static bool IsCachePathForExtension(string? path, string extension)
        => !string.IsNullOrWhiteSpace(path) && ManagedAssetPathUtils.HasExtension(path, extension)
            && !path.EndsWith(WrappedUploadExtension, StringComparison.OrdinalIgnoreCase);

    private bool TryGetMutableManagedPathHint(
        string hash,
        string normalizedExtension,
        bool allowPenumbraMutations,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        hash = FileCacheKey.NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (!_preferredMutableManagedPathsByHash.TryGetValue(hash, out var hintsByKey))
        {
            return false;
        }

        var hintKey = GetMutableManagedPathHintKey(normalizedExtension, allowPenumbraMutations);
        if (!hintsByKey.TryGetValue(hintKey, out var hintedPath))
        {
            return false;
        }

        if (!TryUseMutableManagedCandidate(hintedPath, normalizedExtension, allowPenumbraMutations, out resolvedPath))
        {
            hintsByKey.TryRemove(new KeyValuePair<string, string>(hintKey, hintedPath));

            return false;
        }

        return true;
    }

    private void SetMutableManagedPathHint(
        string hash,
        string normalizedExtension,
        bool allowPenumbraMutations,
        string resolvedPath)
    {
        hash = FileCacheKey.NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(resolvedPath))
        {
            return;
        }

        var hintsByKey = _preferredMutableManagedPathsByHash.GetOrAdd(
            hash,
            static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        hintsByKey[GetMutableManagedPathHintKey(normalizedExtension, allowPenumbraMutations)] = resolvedPath;
    }

    private static string GetMutableManagedPathHintKey(string normalizedExtension, bool allowPenumbraMutations)
        => normalizedExtension.ToLowerInvariant() + "|" + (allowPenumbraMutations ? "1" : "0");

    private void AddHashedFileInternal(
        FileCacheEntity fileCache,
        bool persistMutation,
        CacheInventoryNotificationBatch? notificationBatch = null,
        bool invalidateLookupHints = true,
        bool notifyCacheAddition = true)
    {
        fileCache.Hash = FileCacheKey.NormalizeHash(fileCache.Hash);
        var normalizedContentHash = string.IsNullOrWhiteSpace(fileCache.ContentHash)
            ? fileCache.Hash
            : FileCacheKey.NormalizeHash(fileCache.ContentHash);
        fileCache.ContentHash = string.Equals(normalizedContentHash, fileCache.Hash, StringComparison.Ordinal)
            ? fileCache.Hash
            : normalizedContentHash;

        if (invalidateLookupHints)
        {
            InvalidatePreferredEntryHints(fileCache.Hash);
        }

        var normalizedPath = FileCacheKey.NormalizePath(fileCache.PrefixedFilePath);
        if (_fileCacheIndex.TryGetByPath(normalizedPath, out var existingByPath)
            && !string.Equals(existingByPath.Hash, fileCache.Hash, StringComparison.OrdinalIgnoreCase))
        {
            RemoveHashedFileInternal(
                existingByPath.Hash,
                existingByPath.PrefixedFilePath,
                removeDerivedFiles: false,
                persistMutation: false,
                notificationBatch);
        }

        using (LightlessProfiler.Measure(ProfileZone.FileCacheIndexUpdate))
        {
            _fileCacheIndex.Upsert(fileCache);
        }

        if (notifyCacheAddition && fileCache.IsCacheEntry)
        {
            if (notificationBatch is not null)
            {
                notificationBatch.CompleteWithDirty();
            }
            else
            {
                ReportCachePathAddedOrUpdated(fileCache.ResolvedFilepath);
            }
        }

        if (persistMutation)
        {
            MarkMutation(_mutationPersistenceService.AppendUpsert(fileCache));
        }
    }

    private enum IndexIdentity { Content, SourceAlias, RequireMatch }

    private FileCacheEntity? IndexHashedFile(string path, string prefixedPath, CancellationToken cancellationToken,
        string? sourceHash = null, IndexIdentity identity = IndexIdentity.Content)
    {
        var algorithm = sourceHash is null ? _fileTransferOrchestrator.PreferredFileHashAlgorithm : Crypto.DetectAlgo(sourceHash);
        if (!FileCacheHashService.TryComputeStableRawFileHash(path, algorithm, out var snapshot, cancellationToken))
        {
            _logger.LogDebug("Deferring file cache entry while the file is changing: {Path}", path);
            return null;
        }

        if (identity == IndexIdentity.RequireMatch && !string.Equals(sourceHash, snapshot.Hash, StringComparison.OrdinalIgnoreCase))
            return null;

        var lookupHash = identity == IndexIdentity.SourceAlias ? sourceHash! : snapshot.Hash;
        return TryStoreVerifiedFileCacheEntity(path, lookupHash, prefixedPath, snapshot);
    }

    private FileCacheEntity? TryStoreVerifiedFileCacheEntity(string path, string lookupHash, string prefixedPath, FileCacheHashService.RawFileHashSnapshot snapshot,
        (long Original, long? Compressed)? transferSizes = null, bool knownCacheEntry = false)
    {
        var entity = new FileCacheEntity(lookupHash, prefixedPath, snapshot.File.LastModifiedTicks, transferSizes?.Original ?? snapshot.File.Length,
            transferSizes?.Compressed, contentHash: snapshot.Hash, generation: snapshot.File.Identity);
        entity.VerifiedFileLength = snapshot.File.Length;
        lock (_mutationSync)
        {
            entity = ReplacePathPrefixes(entity);
            if (!string.Equals(Path.GetFullPath(path), entity.ResolvedFilepath, CachePathUtils.LocalPathComparison)
                || !snapshot.File.IsCurrent(entity.ResolvedFilepath, preferAttributeAccess: knownCacheEntry))
                return null;

            AddHashedFileInternal(entity, persistMutation: true, notifyCacheAddition: !knownCacheEntry);
        }

        if (knownCacheEntry && entity.IsCacheEntry)
            ReportCachePathAddedOrUpdated(path);

        return entity;
    }

    private FileCacheEntity ReplacePathPrefixes(FileCacheEntity fileCache)
    {
        if (fileCache.PrefixedFilePath.StartsWith(PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            fileCache.SetResolvedPathRoot(_getModDirectory(), PenumbraPrefix.Length);
        }
        else if (fileCache.PrefixedFilePath.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase))
        {
            fileCache.SetResolvedPathRoot(_configService.Current.CacheFolder, CachePrefix.Length);
        }

        return fileCache;
    }

    private FileCacheEntity? GetValidatedFileCache(
        FileCacheEntity fileCache,
        CancellationToken cancellationToken = default)
        => GetValidatedFileCache(fileCache, out _, cancellationToken);

    private FileCacheEntity? GetValidatedFileCache(
        FileCacheEntity fileCache,
        out string? checkedPath,
        CancellationToken cancellationToken = default)
    {
        checkedPath = null;
        ReplacePathPrefixes(fileCache);
        var path = fileCache.ResolvedFilepath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!fileCache.IsCacheEntry
            && !fileCache.ContentHashVerified
            && TryVerifyIndexedFileGeneration(fileCache, out var verified))
        {
            return verified;
        }

        var fileInfo = new FileInfo(path);
        if (!fileInfo.Exists)
        {
            RemoveIndexedEntry(fileCache);
            return null;
        }

        if (!FileCacheHashService.TryReadFileMetadata(fileInfo, out var metadata)
            || TryRemoveAscfDecodedAsWrappedLz4CacheEntry(fileCache, metadata))
        {
            return null;
        }

        if (HasFileMetadataChanged(fileCache, metadata))
        {
            if (TryRestoreOptimizedFileLength(fileCache, out var restored))
                return restored;
            var refreshResult = RefreshFileContent(fileCache, cancellationToken: cancellationToken);
            if (refreshResult is FileCacheRefreshResult.ContentChangedExternalEntry or FileCacheRefreshResult.Unavailable)
                return null;
        }
        else if (fileCache.IsCacheEntry || fileCache.ContentHashVerified)
        {
            // Keep the exact path observed by this lookup. A cached hint carries no observation.
            checkedPath = path;
        }

        if (!fileCache.IsCacheEntry && !fileCache.ContentHashVerified)
        {
            return VerifyExternalFileCache(fileCache, cancellationToken);
        }

        return fileCache;
    }

    private bool TryRestoreOptimizedFileLength(FileCacheEntity entry, out FileCacheEntity? verified)
    {
        verified = null;
        return !entry.ContentHashVerified && entry.HasSeparateTransferSize && entry.Generation is not null
            && TryVerifyIndexedFileGeneration(entry, out verified);
    }

    private bool TryVerifyIndexedFileGeneration(FileCacheEntity fileCache, out FileCacheEntity? verified)
    {
        verified = null;
        var pathLock = GetKeyStripe(_pathLocks, fileCache.PrefixedFilePath);
        lock (pathLock)
        {
            if (!_fileCacheIndex.TryGetByPath(fileCache.PrefixedFilePath, out var current)
                || !string.Equals(current.Hash, fileCache.Hash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (current.ContentHashVerified)
            {
                verified = current;
                return true;
            }

            var persisted = current.Generation;
            if (current.IsCacheEntry && persisted is null)
                return false;

            if (!FileGenerationIdentityReader.TryRead(current.ResolvedFilepath, out var snapshot, persisted)
                && (persisted is not null || !FileCacheHashService.TryReadFileMetadata(new FileInfo(current.ResolvedFilepath), out snapshot)))
                return false;

            lock (_mutationSync)
            {
                if (!IsIndexedEntry(current) || current.Generation != persisted
                    || (persisted is not null && persisted != snapshot.Identity)
                    || current.LastModifiedTicks != snapshot.LastModifiedTicks
                    || (!current.HasSeparateTransferSize && current.Size != snapshot.Length))
                    return false;

                // Legacy external entries can adopt a generation when their persisted metadata still matches.
                if (persisted is null && snapshot.Identity is not null)
                {
                    current.Generation = snapshot.Identity;
                    MarkMutation(_mutationPersistenceService.AppendUpsert(current));
                }
                current.VerifiedFileLength = snapshot.Length;
                verified = current;
                return true;
            }
        }
    }

    private static bool HasFileMetadataChanged(FileCacheEntity fileCache, FileGenerationSnapshot metadata)
    {
        if (fileCache.LastModifiedTicks != metadata.LastModifiedTicks)
            return true;

        if (fileCache.ExpectedFileLength is { } length)
            return metadata.Length != length;

        return fileCache.HasSeparateTransferSize && (metadata.Identity is null || metadata.Identity != fileCache.Generation);
    }

    private FileCacheEntity? VerifyExternalFileCache(
        FileCacheEntity fileCache,
        CancellationToken cancellationToken)
    {
        var pathLock = GetKeyStripe(_pathLocks, fileCache.PrefixedFilePath);
        lock (pathLock)
        {
            if (!_fileCacheIndex.TryGetByPath(fileCache.PrefixedFilePath, out var current)
                || !string.Equals(current.Hash, fileCache.Hash, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (current.ContentHashVerified)
            {
                return current;
            }

            try
            {
                var algorithm = Crypto.DetectAlgo(current.EffectiveContentHash);
                if (!FileCacheHashService.TryComputeStableRawFileHash(
                        current.ResolvedFilepath,
                        algorithm,
                        out var snapshot,
                        cancellationToken))
                {
                    _logger.LogDebug("Deferring file cache verification while Penumbra file is changing: {Path}", current.ResolvedFilepath);
                    RemoveIndexedEntry(current);
                    return null;
                }

                if (string.Equals(snapshot.Hash, current.EffectiveContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    if (current.LastModifiedTicks != snapshot.File.LastModifiedTicks
                        || current.Size != snapshot.File.Length
                        || current.Generation != snapshot.File.Identity)
                    {
                        if (ApplyComputedFileMetadata(current, snapshot) == FileCacheRefreshResult.Unavailable)
                            return null;
                    }
                    else
                    {
                        current.VerifiedFileLength = snapshot.File.Length;
                    }

                    return current;
                }

                _logger.LogWarning(
                    "Penumbra file {Path} no longer matches cached hash {Hash}; updating its file cache entry",
                    current.ResolvedFilepath,
                    current.Hash);
                ApplyComputedFileMetadata(current, snapshot);
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not verify Penumbra file {Path}", current.ResolvedFilepath);
                return null;
            }
        }
    }

    private bool TryRemoveAscfDecodedAsWrappedLz4CacheEntry(FileCacheEntity fileCache, FileGenerationSnapshot file)
    {
        if (!fileCache.IsCacheEntry || file.Length != AscfMagicAsWrappedLz4RawSize)
            return false;

        _logger.LogWarning(
            "Cache file {file} for {hash} is invalid because its size matches the ASCF magic value",
            fileCache.ResolvedFilepath,
            fileCache.Hash);
        RemoveInvalidCacheFile(fileCache, fileCache.IntegrityHash, file);
        return true;
    }

    private void RemoveInvalidCacheFile(FileCacheEntity entry, string expectedHash, FileGenerationSnapshot file, bool ignoreLeases = false)
    {
        lock (_mutationSync)
        {
            if (!IsIndexedEntry(entry) || !string.Equals(entry.IntegrityHash, expectedHash, StringComparison.OrdinalIgnoreCase)
                || !file.IsCurrent(entry.ResolvedFilepath))
                return;

            if (TryDeleteManagedCacheArtifact(entry.ResolvedFilepath, "invalid cache file", contentHash: expectedHash,
                    onDeleted: () => RemoveHashedFileInternal(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: true, persistMutation: true),
                    ignoreLeases: ignoreLeases))
                _sizeCache.TryRemove(entry.Hash, out _);
        }
    }

    private async Task EnforceCacheLimitAsync(long maxBytes, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(CacheFolder) || maxBytes <= 0) return;

        await _evictSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(CacheFolder);

            var files = new DirectoryInfo(CacheFolder).EnumerateFiles("*" + WrappedUploadExtension, SearchOption.TopDirectoryOnly)
                .Where(fi => fi.Exists)
                .ToList();

            long total = files.Sum(f => f.Length);
            if (total <= maxBytes) return;

            foreach (var fi in files.OrderBy(fi => fi.LastWriteTimeUtc))
            {
                token.ThrowIfCancellationRequested();
                if (total <= maxBytes) break;

                var hash = Path.GetFileNameWithoutExtension(fi.Name);

                try
                {
                    var len = fi.Length;
                    if (TryDeleteManagedCacheArtifact(fi.FullName, "compressed upload cache limit entry", contentHash: hash))
                    {
                        total -= len;
                        _sizeCache.TryRemove(hash, out _);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to inspect compressed cache file {file}", fi.FullName);
                }
            }
        }
        finally
        {
            _evictSemaphore.Release();
        }
    }

    private static long GiBToBytes(double gib)
    {
        if (double.IsNaN(gib) || double.IsInfinity(gib) || gib <= 0)
            return 0;

        var bytes = gib * 1024d * 1024d * 1024d;

        if (bytes >= long.MaxValue) return long.MaxValue;

        return (long)Math.Round(bytes, MidpointRounding.AwayFromZero);
    }

    private void CleanupOrphanCompressedCache(IEnumerable<FileInfo> rootFiles, bool loadedIndex, CacheInventoryNotificationBatch notificationBatch)
    {
        foreach (var file in rootFiles)
        {
            if (GetWrappedUploadTempHash(file.Name) is not null)
            {
                TryDeleteManagedCacheArtifact(file.FullName, "abandoned compressed upload", notificationBatch);
            }
            else if (loadedIndex && file.Name.EndsWith(WrappedUploadExtension, StringComparison.OrdinalIgnoreCase))
            {
                var name = Path.GetFileNameWithoutExtension(file.Name);
                if (!_fileCacheIndex.ContainsHash(name))
                    TryDeleteManagedCacheArtifact(file.FullName, "orphan compressed cache file", notificationBatch, contentHash: name);
            }
        }
    }

    private void CleanupStaleDirectDownloadArtifacts(IReadOnlyCollection<FileInfo> rootFiles, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        var filesByPath = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in rootFiles)
        {
            filesByPath.TryAdd(file.FullName, file);
        }

        foreach (var file in rootFiles)
        {
            if (!file.Name.EndsWith(".etag", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var etagPath = file.FullName;
            if (!CanMutateCacheFilePath(etagPath))
            {
                _logger.LogWarning("Refusing to delete stale download metadata outside managed cache roots: {file}", etagPath);
                continue;
            }

            var binPath = etagPath[..^".etag".Length];
            if (!binPath.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                || !filesByPath.TryGetValue(binPath, out var binFile))
            {
                TryDeleteManagedCacheArtifact(etagPath, "stale direct download metadata", notificationBatch);
                continue;
            }

            if (ShouldPreserveBinCacheFile(binFile))
            {
                TryDeleteManagedCacheArtifact(etagPath, "stale direct download metadata for preserved payload", notificationBatch);
                continue;
            }

            TryDeleteManagedCacheArtifact(binPath, "stale direct download payload", notificationBatch);
            TryDeleteManagedCacheArtifact(etagPath, "stale direct download metadata", notificationBatch);
        }

        foreach (var file in rootFiles)
        {
            if (!file.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var binPath = file.FullName;
            if (filesByPath.ContainsKey(binPath + ".etag"))
            {
                continue;
            }

            if (ShouldPreserveBinCacheFile(file))
            {
                continue;
            }

            TryDeleteManagedCacheArtifact(binPath, "stale direct download payload without metadata", notificationBatch);
        }
    }

    private void CleanupDownloadArtifactDirectory()
    {
        if (string.IsNullOrWhiteSpace(CacheFolder))
            return;

        var directory = DownloadArtifactPaths.GetDirectoryPath(CacheFolder);
        try
        {
            if (!CanMutateCacheFilePath(directory))
            {
                _logger.LogWarning("Refusing to delete download artifact directory outside managed cache roots: {directory}", directory);
                return;
            }

            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
                _logger.LogDebug("Deleted stale download artifact directory: {directory}", directory);
            }

            DownloadArtifactPaths.EnsureDirectory(CacheFolder);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed resetting stale download artifact directory: {directory}", directory);
        }
    }

    private void CleanupZeroByteCacheArtifacts(IEnumerable<FileInfo> rootFiles, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        if (string.IsNullOrWhiteSpace(CacheFolder) || !Directory.Exists(CacheFolder))
            return;

        CleanupZeroByteArtifacts(rootFiles, notificationBatch);

        var derivedDirectories = new[]
        {
            Path.Combine(CacheFolder, TextureDerivedCacheService.Xubc7FolderName),
            Path.Combine(CacheFolder, TextureDownscaleService.FolderName),
            Path.Combine(CacheFolder, ModelDecimationCache.FolderName),
        };

        foreach (var directory in derivedDirectories)
        {
            CleanupZeroByteArtifacts(GetTopLevelCacheFiles(directory), notificationBatch);
        }
    }

    private void CleanupZeroByteArtifacts(IEnumerable<FileInfo> files, CacheInventoryNotificationBatch? notificationBatch)
    {
        foreach (var fileInfo in files)
        {
            try
            {
                if (fileInfo.Length != 0)
                    continue;

                lock (_mutationSync)
                {
                    fileInfo.Refresh();
                    if (fileInfo.Exists && fileInfo.Length == 0)
                        TryDeleteManagedCacheArtifact(fileInfo.FullName, "zero byte cache artifact", notificationBatch,
                            onDeleted: () => RemoveTrackedCacheEntryForArtifact(fileInfo, notificationBatch));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed while checking zero byte cache artifact {file}", fileInfo.FullName);
            }
        }
    }

    private FileInfo[] GetStartupCacheRootFiles()
        => GetTopLevelCacheFiles(CacheFolder);

    private FileInfo[] GetTopLevelCacheFiles(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not enumerate cache directory {Path}", directory);
            return [];
        }
    }

    private void RemoveTrackedCacheEntryForArtifact(FileInfo fileInfo, CacheInventoryNotificationBatch? notificationBatch)
    {
        string path = fileInfo.FullName;
        var prefixedPath = NormalizeToPrefixedPath(path);
        if (!_fileCacheIndex.TryGetByPath(prefixedPath, out var entry) && FileCacheKey.TryGetFileNameHash(fileInfo.Name, out var hash))
        {
            entry = GetAllFileCachesByHash(hash, validate: false).FirstOrDefault(MatchesArtifact);
        }

        if (entry is not null && MatchesArtifact(entry))
            RemoveHashedFileInternal(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: true, persistMutation: true, notificationBatch);
        else
            ReportCachePathRemoved(path, notificationBatch);

        bool MatchesArtifact(FileCacheEntity candidate)
            => candidate.IsCacheEntry && string.Equals(candidate.ResolvedFilepath, path, CachePathUtils.LocalPathComparison);
    }

    private bool ShouldPreserveBinCacheFile(FileInfo file)
    {
        var binPath = file.FullName;
        var prefixedPath = NormalizeToPrefixedPath(binPath);
        if (_fileCacheIndex.ContainsPath(prefixedPath))
        {
            return true;
        }

        if (!FileCacheKey.TryGetFileNameHash(file.Name, out var sourceHash))
        {
            return false;
        }

        try
        {
            var contentAlgo = Crypto.DetectAlgo(sourceHash);
            var contentHash = FileCacheKey.NormalizeHash(Crypto.ComputeFileHash(file.FullName, contentAlgo));
            return string.Equals(contentHash, sourceHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to validate direct download payload while checking stale cleanup for {file}", binPath);
            return false;
        }
    }

    private bool TryReserveCacheArtifact(CacheLeaseRegistry.CacheEvictionBatch reservations, string path, string? contentHash)
    {
        var fileNameHash = FileCacheKey.TryGetFileNameHash(path, out var hash) ? hash : null;
        var reserved = reservations.TryReserve(contentHash) && reservations.TryReserve(fileNameHash);
        foreach (var indexedHash in GetManagedCacheHashesForPath(path))
            reserved &= reservations.TryReserve(indexedHash);
        return reserved;
    }

    private bool TryDeleteManagedCacheArtifact(
        string path,
        string reason,
        CacheInventoryNotificationBatch? notificationBatch = null,
        string? contentHash = null,
        Action? onDeleted = null,
        bool ignoreLeases = false)
    {
        if (!CanMutateCacheFilePath(path))
        {
            _logger.LogWarning("Refusing to delete {reason} outside managed cache roots: {file}", reason, path);
            return false;
        }

        using var deletionBatch = _cacheLeaseRegistry.BeginEvictionBatch(ignoreLeases);
        if (!TryReserveCacheArtifact(deletionBatch, path, contentHash))
        {
            _logger.LogWarning(
                "Deferring deletion of {reason} {file} for protected cache hash(es) {hashes}",
                reason,
                path,
                string.Join(", ", deletionBatch.SkippedHashes));
            return false;
        }

        try
        {
            var existed = File.Exists(path);
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException)
            {
                existed = false;
            }

            if (onDeleted is not null)
                onDeleted();
            else if (existed)
                ReportCachePathRemoved(path, notificationBatch);

            if (existed)
                _logger.LogDebug("Deleted {reason}: {file}", reason, path);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed deleting {reason}: {file}", reason, path);
            ReportCacheInventoryDirty(notificationBatch);
            return false;
        }
    }

    private int ReplayMutationLog(CacheInventoryNotificationBatch notificationBatch)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheMutationReplay);
        List<FileCacheMutationOperation> operations;
        try
        {
            operations = _mutationPersistenceService.ReadAll();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read file cache mutation log");
            return 0;
        }

        if (operations.Count == 0)
        {
            return 0;
        }

        var applied = 0;
        foreach (var operation in operations)
        {
            switch (operation.Type)
            {
                case FileCacheMutationType.Upsert:
                    {
                        var entity = operation.Entity;
                        if (entity is null)
                        {
                            continue;
                        }

                        var normalizedPath = FileCacheKey.NormalizePath(entity.PrefixedFilePath);
                        if (_fileCacheIndex.TryGetByPath(normalizedPath, out var existingByPath))
                        {
                            RemoveHashedFileInternal(existingByPath.Hash, existingByPath.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false, notificationBatch);
                        }

                        AddHashedFileInternal(ReplacePathPrefixes(entity), persistMutation: false, notificationBatch, invalidateLookupHints: false);
                        applied++;
                        notificationBatch.CompleteWithDirty();
                        break;
                    }
                case FileCacheMutationType.Delete:
                    RemoveHashedFileInternal(operation.Hash, operation.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false, notificationBatch);
                    applied++;
                    notificationBatch.CompleteWithDirty();
                    break;
            }
        }

        if (applied > 0)
        {
            _logger.LogInformation("Applied {Count} file cache mutation operations", applied);
        }

        return applied;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Queueing FileCacheManager startup");
        _initializationTask ??= Task.Run(() => InitializeAsync(_startupCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            _maintenanceTask = RunMaintenanceAsync(_maintenanceCts.Token);
            _initializationCompleted.TrySetResult();
            _lightlessMediator.Publish(new FileCacheInitializedMessage());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("FileCacheManager startup canceled");
            _initializationCompleted.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FileCacheManager startup failed");
            _initializationCompleted.TrySetException(ex);
        }
    }

    private readonly record struct FileCacheLoadResult(
        bool HasIncompatibleVersion,
        int LoadedEntries,
        int DuplicateEntries);

    private readonly record struct FileCacheSnapshotLoadResult(int LoadedEntries, int DuplicateEntries);

    private readonly record struct FileCacheLineLoadResult(bool Loaded, bool Duplicate);

    private async Task<FileCacheSnapshotLoadResult?> LoadSnapshotAsync(
        CacheInventoryNotificationBatch notificationBatch,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Loading file cache from {Path}", _snapshotPath);
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    _snapshotPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete,
                    64 * 1024,
                    FileOptions.SequentialScan);

                var duplicateEntries = 0;
                FileCacheIndex.LoadSession? loadSession = null;
                int totalEntries;
                try
                {
                    totalEntries = FileCacheSnapshot.Read(
                        stream,
                        expectedEntries => loadSession = _fileCacheIndex.BeginLoad(expectedEntries),
                        AddEntry,
                        cancellationToken);
                    loadSession?.Commit();
                }
                finally
                {
                    loadSession?.Dispose();
                }

                return new FileCacheSnapshotLoadResult(totalEntries - duplicateEntries, duplicateEntries);

                void AddEntry(FileCacheEntity entity)
                {
                    entity = ReplacePathPrefixes(entity);
                    if (loadSession is null || !loadSession.TryAdd(entity))
                    {
                        duplicateEntries++;
                        return;
                    }

                    if (entity.IsCacheEntry)
                    {
                        notificationBatch.CompleteWithDirty();
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                _fileCacheIndex.Clear();
                _sizeCache.Clear();
                _logger.LogWarning(ex, "File cache snapshot {Path} is invalid", _snapshotPath);
                return null;
            }
            catch (Exception ex)
            {
                _fileCacheIndex.Clear();
                _sizeCache.Clear();
                _logger.LogWarning(ex, "Could not load {Path}, trying again ({Attempt}/10)", _snapshotPath, attempt);
                if (attempt < 10)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return null;
    }

    private async Task<FileCacheLoadResult?> LoadFileCacheCsvAsync(
        CacheInventoryNotificationBatch notificationBatch,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            try
            {
                _logger.LogInformation("Importing legacy file cache from {Path}", _legacyCsvPath);
                using var stream = OpenFileCacheCsvStream();
                return ReadFileCacheCsv(stream, notificationBatch, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _fileCacheIndex.Clear();
                _sizeCache.Clear();
                _logger.LogWarning(ex, "Could not import {Path}, trying again ({Attempt}/10)", _legacyCsvPath, attempt);
                if (attempt < 10)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return null;
    }

    private FileStream OpenFileCacheCsvStream()
        => new(
            _legacyCsvPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.SequentialScan);

    private unsafe FileCacheLoadResult ReadFileCacheCsv(
        FileStream stream,
        CacheInventoryNotificationBatch notificationBatch,
        CancellationToken cancellationToken)
    {
        if (stream.Length == 0)
        {
            return default;
        }

        if (stream.Length > int.MaxValue)
        {
            throw new InvalidDataException($"File cache CSV is too large to load: {stream.Length} bytes");
        }

        var length = (int)stream.Length;
        var buffer = (byte*)NativeMemory.Alloc((nuint)length);
        char* characters = null;

        try
        {
            var csv = new Span<byte>(buffer, length);
            stream.ReadExactly(csv);
            var characterCount = Encoding.UTF8.GetCharCount(csv);
            characters = (char*)NativeMemory.Alloc((nuint)characterCount, (nuint)sizeof(char));

            var decodedCsv = new Span<char>(characters, characterCount);
            Encoding.UTF8.GetChars(csv, decodedCsv);
            NativeMemory.Free(buffer);
            buffer = null;
            return ReadFileCacheCsv(decodedCsv, notificationBatch, cancellationToken);
        }
        finally
        {
            NativeMemory.Free(buffer);
            NativeMemory.Free(characters);
        }
    }

    private FileCacheLoadResult ReadFileCacheCsv(
        ReadOnlySpan<char> csv,
        CacheInventoryNotificationBatch notificationBatch,
        CancellationToken cancellationToken)
    {
        if (!csv.IsEmpty && csv[0] == '\uFEFF')
        {
            csv = csv[1..];
        }

        _fileCacheIndex.PrepareForLoad(CountFileCacheLines(csv));

        if (!TryReadFileCacheLine(ref csv, out var firstLine))
        {
            return default;
        }

        var processedEntries = 0;
        var loadedEntries = 0;
        var duplicateEntries = 0;
        var header = firstLine.ToString();

        if (FileCacheCsv.IsVersionHeader(header))
        {
            if (!FileCacheCsv.TryParseVersion(header, out var version))
            {
                _logger.LogWarning("Failed to parse file cache version header \"{Header}\". Backing up existing cache.", header);
                BackupUnsupportedCache("invalid-version");
                return new FileCacheLoadResult(true, 0, 0);
            }

            if (version != FileCacheCsv.Version)
            {
                _logger.LogWarning(
                    "Unsupported file cache version {Version} detected (expected {Expected}). Backing up existing cache.",
                    version,
                    FileCacheCsv.Version);
                BackupUnsupportedCache($"v{version}");
                return new FileCacheLoadResult(true, 0, 0);
            }
        }
        else
        {
            _logger.LogInformation("Importing legacy file cache without a version header");
            AccumulateLoadResult(LoadFileCacheLine(firstLine, notificationBatch));
        }

        while (TryReadFileCacheLine(ref csv, out var line))
        {
            if ((processedEntries & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            AccumulateLoadResult(LoadFileCacheLine(line, notificationBatch));
        }

        return new FileCacheLoadResult(false, loadedEntries, duplicateEntries);

        void AccumulateLoadResult(FileCacheLineLoadResult result)
        {
            processedEntries++;
            loadedEntries += result.Loaded ? 1 : 0;
            duplicateEntries += result.Duplicate ? 1 : 0;
        }
    }

    private static bool TryReadFileCacheLine(ref ReadOnlySpan<char> csv, out ReadOnlySpan<char> line)
    {
        if (csv.IsEmpty)
        {
            line = default;
            return false;
        }

        var newlineIndex = csv.IndexOf('\n');
        if (newlineIndex < 0)
        {
            line = csv;
            csv = [];
        }
        else
        {
            line = csv[..newlineIndex];
            csv = csv[(newlineIndex + 1)..];
        }

        if (!line.IsEmpty && line[^1] == '\r')
        {
            line = line[..^1];
        }

        return true;
    }

    private static int CountFileCacheLines(ReadOnlySpan<char> csv)
    {
        var count = csv.IsEmpty || csv[^1] == '\n' ? 0 : 1;
        foreach (var character in csv)
        {
            count += character == '\n' ? 1 : 0;
        }

        return count;
    }

    private FileCacheLineLoadResult LoadFileCacheLine(
        ReadOnlySpan<char> line,
        CacheInventoryNotificationBatch notificationBatch)
    {
        if (IsBlankFileCacheLine(line))
        {
            return new FileCacheLineLoadResult(false, false);
        }

        if (!FileCacheCsv.TryParseEntry(line, out var parsed, out var error))
        {
            _logger.LogWarning(
                "Failed to initialize file cache entry ({Error}), ignoring: {Entry}",
                error,
                line.ToString());
            return new FileCacheLineLoadResult(false, false);
        }

        var entity = parsed.Entity;
        if (_fileCacheIndex.ContainsPath(entity.PrefixedFilePath))
        {
            return new FileCacheLineLoadResult(false, true);
        }

        if (parsed.HasInvalidContentHash)
        {
            _logger.LogWarning(
                "Unsupported content hash length for {Path}, defaulting content hash to source hash",
                entity.PrefixedFilePath);
        }

        entity = ReplacePathPrefixes(NormalizeImportedCachePath(entity));
        if (!parsed.HasPersistedContentHash
            && IsDerivedCachePath(entity.PrefixedFilePath)
            && !string.IsNullOrWhiteSpace(entity.ResolvedFilepath)
            && File.Exists(entity.ResolvedFilepath))
        {
            try
            {
                var derivedAlgorithm = Crypto.DetectAlgo(entity.Hash);
                entity.ContentHash = FileCacheKey.NormalizeHash(Crypto.ComputeFileHash(entity.ResolvedFilepath, derivedAlgorithm));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fill content hash for {Path}; using source hash fallback", entity.ResolvedFilepath);
            }
        }

        AddHashedFileInternal(entity, persistMutation: false, notificationBatch, invalidateLookupHints: false);
        return new FileCacheLineLoadResult(true, false);
    }

    private static FileCacheEntity NormalizeImportedCachePath(FileCacheEntity entity)
    {
        if (!entity.IsCacheEntry)
        {
            return entity;
        }

        var correctedPath = CachePrefix + "\\" + entity.Hash + Path.GetExtension(entity.PrefixedFilePath);
        if (!string.Equals(entity.PrefixedFilePath, correctedPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entity.PrefixedFilePath, correctedPath, StringComparison.Ordinal))
        {
            return entity;
        }

        return new FileCacheEntity(
            entity.Hash,
            correctedPath,
            entity.LastModifiedTicks,
            entity.Size,
            entity.CompressedSize,
            entity.ContentHash);
    }

    private static bool IsBlankFileCacheLine(ReadOnlySpan<char> line)
    {
        foreach (var character in line)
        {
            if (!char.IsWhiteSpace(character))
            {
                return false;
            }
        }

        return true;
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting FileCacheManager");
        TryRestoreCheckpointBackup(_snapshotPath, SnapshotBackupPath);
        TryRestoreCheckpointBackup(_legacyCsvPath, _legacyCsvPath + ".bak");

        using var startupNotificationBatch = BeginCacheInventoryNotificationBatch(CacheInventoryBatchCompletion.Reset);
        var hasSnapshot = File.Exists(_snapshotPath);
        var hasLegacyCsv = File.Exists(_legacyCsvPath);

        var loadedPersistentIndex = false;
        var importedLegacyCsv = false;
        if (hasSnapshot)
        {
            var snapshotResult = await LoadSnapshotAsync(startupNotificationBatch, cancellationToken).ConfigureAwait(false);
            if (snapshotResult is null)
            {
                BackupUnreadableSnapshot();
                if (TryRestoreCheckpointBackup(_snapshotPath, SnapshotBackupPath))
                {
                    snapshotResult = await LoadSnapshotAsync(startupNotificationBatch, cancellationToken).ConfigureAwait(false);
                }
            }

            if (snapshotResult is { } loaded)
            {
                loadedPersistentIndex = true;
                _logger.LogInformation("Loaded {Count} file cache entries from {Path}", loaded.LoadedEntries, _snapshotPath);
                LogDuplicateEntries(loaded.DuplicateEntries);
                DeleteCheckpointArtifact(SnapshotBackupPath);
            }
            else if (File.Exists(_snapshotPath))
            {
                BackupUnreadableSnapshot();
            }
        }

        if (!loadedPersistentIndex && hasLegacyCsv)
        {
            var legacyResult = await LoadFileCacheCsvAsync(startupNotificationBatch, cancellationToken).ConfigureAwait(false);
            if (legacyResult is { HasIncompatibleVersion: false } loaded)
            {
                loadedPersistentIndex = true;
                importedLegacyCsv = true;
                _logger.LogInformation("Imported {Count} legacy file cache entries from {Path}", loaded.LoadedEntries, _legacyCsvPath);
                LogDuplicateEntries(loaded.DuplicateEntries);
            }
            else if (legacyResult is null)
            {
                _logger.LogWarning("Could not import file cache entries from {Path}", _legacyCsvPath);
            }
        }

        _legacyImportPending = HasUnresolvedLegacyCache(loadedPersistentIndex, hasLegacyCsv);
        if (_legacyImportPending)
        {
            _logger.LogWarning(
                "Deferring file cache mutation replay and checkpoints because the legacy cache could not be imported");
        }
        else
        {
            var replayedMutations = ReplayMutationLog(startupNotificationBatch);
            if (replayedMutations > 0)
            {
                RequestCheckpointAfterReplay();
            }

            var checkpointWritten = !importedLegacyCsv
                || await WriteCheckpointAsync(cancellationToken).ConfigureAwait(false);
            if (loadedPersistentIndex && hasLegacyCsv && checkpointWritten)
            {
                DeleteLegacyCacheFiles();
            }
        }

        var rootFiles = GetStartupCacheRootFiles();
        CleanupOrphanCompressedCache(rootFiles, loadedPersistentIndex, startupNotificationBatch);

        CleanupDownloadArtifactDirectory();
        CleanupStaleDirectDownloadArtifacts(rootFiles, startupNotificationBatch);
        CleanupZeroByteCacheArtifacts(rootFiles, startupNotificationBatch);

        _logger.LogInformation("Started FileCacheManager");
    }

    internal static bool HasUnresolvedLegacyCache(bool loadedPersistentIndex, bool legacyCsvExists)
        => !loadedPersistentIndex && legacyCsvExists;

    private bool TryRestoreCheckpointBackup(string path, string backupPath)
    {
        if (File.Exists(path) || !File.Exists(backupPath))
        {
            return false;
        }

        try
        {
            _logger.LogInformation("Restoring interrupted file cache checkpoint from {Path}", backupPath);
            File.Move(backupPath, path);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not restore file cache checkpoint from {Path}", backupPath);
            return false;
        }
    }

    private void BackupUnreadableSnapshot()
    {
        if (!File.Exists(_snapshotPath))
        {
            return;
        }

        var backupPath = _snapshotPath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        try
        {
            File.Move(_snapshotPath, backupPath);
            _logger.LogWarning("Moved unreadable file cache snapshot to {Path}", backupPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not preserve unreadable file cache snapshot {Path}", _snapshotPath);
        }
    }

    private void DeleteLegacyCacheFiles()
    {
        foreach (var path in new[] { _legacyCsvPath, _legacyCsvPath + ".bak", _legacyCsvPath + ".tmp" })
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove imported legacy file cache {Path}", path);
            }
        }
    }

    private void LogDuplicateEntries(int duplicateEntries)
    {
        if (duplicateEntries > 0)
        {
            _logger.LogWarning("Ignored {Count} duplicate file cache entries", duplicateEntries);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await ShutdownSequence.RunAsync(
            _recoveries.ShutdownAsync,
            () => ShutdownSequence.CancelAndDrainAsync(_startupCts, _initializationTask),
            () => ShutdownSequence.CancelAndDrainAsync(_maintenanceCts, _maintenanceTask),
            () =>
            {
                _lightlessMediator.UnsubscribeAll(this);
                return Task.CompletedTask;
            },
            () => IsInitialized ? TryCheckpointAsync(cancellationToken, force: true) : Task.CompletedTask,
            () => CloseCacheUsageAsync(cancellationToken),
            () =>
            {
                try
                {
                    _fileCacheIndex.Dispose();
                }
                finally
                {
                    _recoveries.Dispose();
                    _startupCts.Dispose();
                    _maintenanceCts.Dispose();
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
    }
}
