using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.WebAPI.Files.Models;
using System.Collections.ObjectModel;

namespace LightlessSync.WebAPI.Files;

internal enum FileResourceMaterializationStatus
{
    Ready,
    Missing,
    Forbidden,
}

internal interface IFileResourceDownloader
{
    Task<DownloadExecutionResult> DownloadHashesAsync(IReadOnlyList<string> hashes, string? ownerUid, DownloadPriority priority,
        CancellationToken cancellationToken);

    bool IsForbidden(string hash);
}

internal sealed class FileResourceDownloader(FileDownloadManager downloads) : IFileResourceDownloader
{
    public Task<DownloadExecutionResult> DownloadHashesAsync(IReadOnlyList<string> hashes, string? ownerUid, DownloadPriority priority,
        CancellationToken cancellationToken)
    {
        if (hashes.Count == 0)
        {
            return Task.FromResult(DownloadExecutionResult.Completed);
        }

        var replacements = hashes.Select(static hash => new FileReplacementData { Hash = hash, GamePaths = [], }).ToList();
        return downloads.DownloadFiles(null, replacements, cancellationToken, skipDownscale: true, skipDecimation: true,
            ownerUid: ownerUid, priority: priority);
    }

    public bool IsForbidden(string hash) => downloads.IsForbiddenHash(hash);
}

/// <summary>
/// Local file paths and download results. Keeps the files from being evicted until disposed.
/// </summary>
internal sealed class FileResourceMaterialization : IDisposable, IAsyncDisposable
{
    private CacheLeaseRegistry.CacheLease? _lease;

    internal FileResourceMaterialization(Dictionary<string, string> pathsByHash,
        Dictionary<string, FileResourceMaterializationStatus> statusByHash, CacheLeaseRegistry.CacheLease lease,
        DownloadExecutionFailureKind failureKind = DownloadExecutionFailureKind.None)
    {
        PathsByHash = new ReadOnlyDictionary<string, string>(pathsByHash);
        StatusByHash = new ReadOnlyDictionary<string, FileResourceMaterializationStatus>(statusByHash);
        FailureKind = failureKind;
        _lease = lease;
    }

    public IReadOnlyDictionary<string, string> PathsByHash { get; }
    public IReadOnlyDictionary<string, FileResourceMaterializationStatus> StatusByHash { get; }
    public DownloadExecutionFailureKind FailureKind { get; }
    public bool IsComplete => StatusByHash.Values.All(static status => status == FileResourceMaterializationStatus.Ready);

    public void Dispose()
    {
        Interlocked.Exchange(ref _lease, null)?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Finds cached files or downloads them by hash, without needing a character or game paths.
/// Callers must check access before supplying hashes: the file service can retrieve a file
/// by hash alone. Layout catalogs therefore leave out hashes; authorized snapshot reads supply them.
/// </summary>
internal sealed class FileResourceMaterializer(
    IManagedCacheFileStore cache,
    IFileResourceDownloader downloader,
    CacheLeaseRegistry cacheLeases)
{
    public async Task<FileResourceMaterialization> MaterializeAsync(IEnumerable<string> hashes, string? ownerUid,
        DownloadPriority priority, CancellationToken cancellationToken)
    {
        var lease = await cacheLeases.AcquireAsync(hashes, cancellationToken).ConfigureAwait(false);

        try
        {
            var orderedHashes = lease.Hashes.ToArray();
            Array.Sort(orderedHashes, StringComparer.Ordinal);
            var pathsByHash = new Dictionary<string, string>(StringComparer.Ordinal);
            var statusByHash =
                new Dictionary<string, FileResourceMaterializationStatus>(orderedHashes.Length, StringComparer.Ordinal);
            var missingHashes = ResolvePaths(collectMissing: true);
            var downloadResult = DownloadExecutionResult.Completed;
            if (missingHashes is not null)
            {
                downloadResult = await downloader.DownloadHashesAsync(missingHashes, ownerUid, priority, cancellationToken)
                    .ConfigureAwait(false);
                pathsByHash.Clear();
                statusByHash.Clear();
                ResolvePaths(collectMissing: false);
            }

            foreach (var path in pathsByHash.Values)
                cache.Touch(path);

            cancellationToken.ThrowIfCancellationRequested();
            if (pathsByHash.Count != orderedHashes.Length)
            {
                var retained = await cacheLeases.AcquireAsync(pathsByHash.Keys, cancellationToken).ConfigureAwait(false);
                lease.Dispose();
                lease = retained;
            }

            return new FileResourceMaterialization(pathsByHash, statusByHash, lease, downloadResult.FailureKind);

            List<string>? ResolvePaths(bool collectMissing)
            {
                List<string>? missing = null;
                foreach (var hash in orderedHashes)
                {
                    var path = cache.ResolveVerifiedPath(hash);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        pathsByHash.Add(hash, path);
                        statusByHash.Add(hash, FileResourceMaterializationStatus.Ready);
                        continue;
                    }

                    bool forbidden = downloader.IsForbidden(hash);
                    statusByHash.Add(hash, forbidden ? FileResourceMaterializationStatus.Forbidden : FileResourceMaterializationStatus.Missing);
                    if (collectMissing && !forbidden)
                        (missing ??= []).Add(hash);
                }

                return missing;
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
}
