using LightlessSync.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.FileCache;

internal enum FileCacheIngestionFailureReason
{
    SourceMissing,
    SourceChanged,
    HashMismatch,
}

internal sealed class FileCacheIngestionException : IOException
{
    public FileCacheIngestionException(
        FileCacheIngestionFailureReason reason,
        string message,
        string sourcePath,
        string expectedHash,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
        SourcePath = sourcePath;
        ExpectedHash = expectedHash;
    }

    public FileCacheIngestionFailureReason Reason { get; }
    public string SourcePath { get; }
    public string ExpectedHash { get; }
}

internal readonly record struct ManagedCacheFile(string Hash, string Path);

internal sealed class LeasedManagedCacheFile(
    ManagedCacheFile file,
    CacheLeaseRegistry.CacheLease lease) : IDisposable, IAsyncDisposable
{
    private CacheLeaseRegistry.CacheLease? _lease = lease;

    internal ManagedCacheFile File { get; } = file;

    public void Dispose()
        => Interlocked.Exchange(ref _lease, null)?.Dispose();

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Copies a supplied file into the managed cache. Checks that the source didn't change
/// during the copy and that the copied bytes match the expected hash.
/// </summary>
internal sealed class FileCacheIngestionService(
    ILogger<FileCacheIngestionService> logger,
    IManagedCacheFileStore cache,
    AssetReadinessService assetReadiness,
    CacheLeaseRegistry cacheLeases)
{
    private const int CopyBufferSize = 128 * 1024;

    public async Task<ManagedCacheFile> IngestVerifiedAsync(
        string sourcePath,
        string expectedHash,
        string? extension,
        CancellationToken cancellationToken)
    {
        if (!FileCacheKey.TryNormalizeHash(expectedHash, out var normalizedHash))
        {
            throw new ArgumentException(
                "Expected content hash must contain 40 or 64 hexadecimal characters.",
                nameof(expectedHash));
        }

        var normalizedSourcePath = Path.GetFullPath(sourcePath);
        var normalizedExtension = NormalizeExtension(extension, normalizedSourcePath);
        var initialSource = ReadStableSourceSnapshot(normalizedSourcePath, normalizedHash, cancellationToken);
        if (!string.Equals(initialSource.Hash, normalizedHash, StringComparison.Ordinal))
        {
            throw CreateFailure(
                FileCacheIngestionFailureReason.HashMismatch,
                normalizedSourcePath,
                normalizedHash,
                $"Source file content hash {initialSource.Hash} does not match expected hash {normalizedHash}.");
        }

        await using var leased = await IngestStableSourceLeasedAsync(
                normalizedSourcePath,
                normalizedHash,
                normalizedExtension,
                initialSource,
                cancellationToken)
            .ConfigureAwait(false);
        return leased.File;
    }

    private async Task<LeasedManagedCacheFile> IngestStableSourceLeasedAsync(
        string sourcePath,
        string hash,
        string extension,
        FileCacheHashService.RawFileHashSnapshot initialSource,
        CancellationToken cancellationToken)
    {
        var cacheLease = await cacheLeases
            .AcquireAsync([hash], cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (cache.ResolveVerifiedPath(hash) is { } existingPath)
            {
                cache.Touch(existingPath);
                return new LeasedManagedCacheFile(new ManagedCacheFile(hash, existingPath), cacheLease);
            }

            var stagingPath = cache.GetPrivateStagingPath(hash);
            try
            {
                try
                {
                    await CopyToPrivateStagingAsync(sourcePath, stagingPath, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw CreateFailure(
                        FileCacheIngestionFailureReason.SourceMissing,
                        sourcePath,
                        hash,
                        "Source file was removed before it could be copied into the managed cache.",
                        ex);
                }

                var finalSource = ReadStableSourceSnapshot(sourcePath, hash, cancellationToken);
                if (initialSource != finalSource)
                {
                    throw CreateFailure(
                        FileCacheIngestionFailureReason.SourceChanged,
                        sourcePath,
                        hash,
                        "Source file changed while it was being copied into the managed cache.");
                }

                ValidatePrivateStaging(stagingPath, sourcePath, hash, cancellationToken);
                var file = await PublishVerifiedStagingAsync(
                        stagingPath,
                        hash,
                        extension,
                        cancellationToken)
                    .ConfigureAwait(false);
                return new LeasedManagedCacheFile(file, cacheLease);
            }
            finally
            {
                TryDeletePrivateStaging(stagingPath);
            }
        }
        catch
        {
            cacheLease.Dispose();
            throw;
        }
    }

    private async Task<ManagedCacheFile> PublishVerifiedStagingAsync(
        string stagingPath,
        string hash,
        string extension,
        CancellationToken cancellationToken)
    {
        await using var mutationLease = await assetReadiness
            .AcquireMutationLeaseAsync(hash, extension, cancellationToken)
            .ConfigureAwait(false);

        if (cache.ResolveVerifiedPath(hash) is { } concurrentlyPublishedPath)
        {
            cache.Touch(concurrentlyPublishedPath);
            return new ManagedCacheFile(hash, concurrentlyPublishedPath);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var destinationPath = cache.GetCachePath(hash, extension);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException("The managed cache destination has no parent directory."));

        using (cache.BeginManagedWrite(destinationPath))
        {
            File.Move(stagingPath, destinationPath, overwrite: true);
        }

        var registeredPath = cache.RegisterVerifiedFile(destinationPath, hash)
            ?? throw new IOException("The verified managed cache copy could not be registered.");
        cache.Touch(registeredPath);
        return new ManagedCacheFile(hash, registeredPath);
    }

    private static void ValidatePrivateStaging(
        string stagingPath,
        string sourcePath,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        if (!FileCacheHashService.TryValidateStableRawFileHash(
                stagingPath,
                expectedHash,
                out var matches,
                cancellationToken))
        {
            throw CreateFailure(
                FileCacheIngestionFailureReason.SourceChanged,
                sourcePath,
                expectedHash,
                "The private cache copy was not stable during verification.");
        }

        if (!matches)
        {
            throw CreateFailure(
                FileCacheIngestionFailureReason.HashMismatch,
                sourcePath,
                expectedHash,
                "The private cache copy does not match the expected content hash.");
        }
    }

    private static FileCacheHashService.RawFileHashSnapshot ReadStableSourceSnapshot(
        string sourcePath,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        try
        {
            if (FileCacheHashService.TryComputeStableRawFileHash(
                    sourcePath,
                    Crypto.DetectAlgo(expectedHash),
                    out var snapshot,
                    cancellationToken))
            {
                return snapshot with { Hash = FileCacheKey.NormalizeHash(snapshot.Hash) };
            }

            throw CreateFailure(
                FileCacheIngestionFailureReason.SourceChanged,
                sourcePath,
                expectedHash,
                "Source file changed while its content hash was being computed.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw CreateFailure(
                FileCacheIngestionFailureReason.SourceMissing,
                sourcePath,
                expectedHash,
                "Source file does not exist.",
                ex);
        }
    }

    private static async Task CopyToPrivateStagingAsync(
        string sourcePath,
        string stagingPath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(stagingPath)
            ?? throw new InvalidOperationException("The cache staging path has no parent directory."));

        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(
            stagingPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, CopyBufferSize, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string NormalizeExtension(string? extension, string sourcePath)
    {
        var candidate = string.IsNullOrWhiteSpace(extension)
            ? Path.GetExtension(sourcePath).TrimStart('.')
            : extension.Trim().TrimStart('.');
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return "bin";
        }

        if (candidate.Length > 32 || candidate.Any(static character => !char.IsAsciiLetterOrDigit(character)))
        {
            throw new ArgumentException(
                "Cache file extensions may contain only ASCII letters and digits and must be at most 32 characters.",
                nameof(extension));
        }

        return candidate.ToLowerInvariant();
    }

    private static FileCacheIngestionException CreateFailure(
        FileCacheIngestionFailureReason reason,
        string sourcePath,
        string expectedHash,
        string message,
        Exception? innerException = null)
        => new(reason, message, sourcePath, expectedHash, innerException);

    private void TryDeletePrivateStaging(string stagingPath)
    {
        try
        {
            File.Delete(stagingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete private cache ingestion staging file {Path}", stagingPath);
        }
    }
}
