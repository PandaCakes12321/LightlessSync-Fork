using LightlessSync.Services.Diagnostics;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.FileCache;

public sealed partial class FileCacheManager
{
    private readonly RuntimeScopeWorkTracker _recoveries = new();
    private readonly Dictionary<string, PendingRecovery> _pendingRecoveries = new(CachePathUtils.LocalPathComparer);

    private sealed class PendingRecovery
    {
        public readonly SemaphoreSlim Worker = new(1, 1);
        public int Callers;
        public string? Hash;
        public FileGenerationSnapshot? Verified;
    }

    internal bool HasDownloadAliasCandidate(string candidateHash, string? requiredExtension)
    {
        if (_fileCacheIndex.TryGetByHash(FileCacheKey.NormalizeHash(candidateHash), out var entries))
            foreach (var entry in entries)
                if (IsDownloadAliasCandidate(entry, requiredExtension))
                    return true;
        return false;
    }

    internal async ValueTask<(string Path, FileGenerationSnapshot File)?> FindVerifiedDownloadSourceAsync(
        string requestedHash, string candidateHash, string? requiredExtension, CancellationToken token, bool batch = false)
    {
        if (!_fileCacheIndex.TryGetByHash(FileCacheKey.NormalizeHash(candidateHash), out var entries))
            return null;

        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (!IsDownloadAliasCandidate(entry, requiredExtension))
                continue;

            var path = ReplacePathPrefixes(entry).ResolvedFilepath;
            if (string.IsNullOrEmpty(path))
                continue;
            try
            {
                // In-place writes can retain all Windows generation fields. Verify the current bytes.
                if (await FileCacheHashService.ReadRecoveryHashAsync(path, requestedHash, batch, token).ConfigureAwait(false) is { } verified
                    && string.Equals(verified.Hash, requestedHash, StringComparison.OrdinalIgnoreCase))
                    return (path, verified.File);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not verify cached download source {Path}", path);
            }
        }
        return null;
    }

    private static bool IsDownloadAliasCandidate(FileCacheEntity entry, string? requiredExtension)
        => IsEligiblePreferredEntry(entry, cacheOnly: true) && !entry.HasSeparateTransferSize
            && (requiredExtension is null || ManagedAssetPathUtils.HasExtension(entry.PrefixedFilePath, requiredExtension)
                || AssetPathClassifier.IsNeutralOriginal(entry.PrefixedFilePath, requiredExtension))
            && !IsDerivedCachePath(entry.PrefixedFilePath);

    /// <summary> Verifies unindexed files and returns the file generations that were indexed, in candidate order. </summary>
    internal Task<FileGenerationSnapshot?[]> RecoverCacheEntriesAsync((string Path, string Hash)[] candidates, CancellationToken token)
    {
        _recoveries.TryRun(async cancellation =>
        {
            var verified = new FileGenerationSnapshot?[candidates.Length];
            var parallel = candidates.Length > 1 && FileCacheHashService.MaximumRecoveryWorkers > 1;
            if (parallel)
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = FileCacheHashService.MaximumRecoveryWorkers, CancellationToken = cancellation };
                await Parallel.ForAsync(0, candidates.Length, options, RecoverAtAsync).ConfigureAwait(false);
            }
            else
            {
                for (var i = 0; i < candidates.Length; i++)
                    await RecoverAtAsync(i, cancellation).ConfigureAwait(false);
            }
            return verified;

            async ValueTask RecoverAtAsync(int i, CancellationToken ct)
            {
                var (path, hash) = candidates[i];
                verified[i] = await RecoverCandidateAsync(path, hash, parallel, ct).ConfigureAwait(false);
            }
        }, token, out Task<FileGenerationSnapshot?[]> worker);
        return worker;
    }

    private async ValueTask<FileGenerationSnapshot?> RecoverCandidateAsync(string path, string hash, bool recoveryBatch, CancellationToken token)
    {
        PendingRecovery pending;
        lock (_pendingRecoveries)
        {
            if (!_pendingRecoveries.TryGetValue(path, out pending!))
            {
                pending = new();
                _pendingRecoveries.Add(path, pending);
            }
            if (++pending.Callers > 1)
                OperationTimingProfile.CountCurrent("recovery.shared_path");
        }
        try
        {
            await pending.Worker.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (pending.Verified is { Identity: not null } verified
                    && string.Equals(pending.Hash, hash, StringComparison.OrdinalIgnoreCase) && verified.IsCurrent(path))
                    return verified;

                pending.Hash = hash;
                pending.Verified = null;
                return pending.Verified = await RecoverCacheEntryAsync(path, hash, recoveryBatch, token).ConfigureAwait(false);
            }
            finally
            {
                pending.Worker.Release();
            }
        }
        finally
        {
            lock (_pendingRecoveries)
            {
                if (--pending.Callers == 0)
                {
                    _pendingRecoveries.Remove(path);
                    pending.Worker.Dispose();
                }
            }
        }
    }

    private async ValueTask<FileGenerationSnapshot?> RecoverCacheEntryAsync(string path, string expectedHash, bool recoveryBatch, CancellationToken token)
    {
        var cacheFolder = _configService.Current.CacheFolder;
        if (!FileCacheKey.TryNormalizeHash(expectedHash, out expectedHash)
            || string.IsNullOrEmpty(cacheFolder)
            || !FileCacheKey.TryBuildPrefixedPath(path, cacheFolder, CachePrefix, out var prefixedPath, out _))
        {
            return null;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            _fileCacheIndex.TryGetByPath(prefixedPath, out var previous);
            if (await FileCacheHashService.ReadRecoveryHashAsync(path, expectedHash, recoveryBatch, token).ConfigureAwait(false) is not { } snapshot)
                return null;

            lock (GetKeyStripe(_pathLocks, prefixedPath))
            lock (_mutationSync)
            {
                token.ThrowIfCancellationRequested();
                _fileCacheIndex.TryGetByPath(prefixedPath, out var indexed);
                if (!ReferenceEquals(previous, indexed) || !string.Equals(cacheFolder, _configService.Current.CacheFolder, StringComparison.Ordinal))
                    return null;

                if (!string.Equals(snapshot.Hash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    if (!snapshot.File.IsCurrent(path))
                        return null;
                    if (indexed is not null && (Crypto.DetectAlgo(indexed.EffectiveContentHash) != Crypto.DetectAlgo(expectedHash)
                        || string.Equals(indexed.EffectiveContentHash, snapshot.Hash, StringComparison.OrdinalIgnoreCase)))
                        return null;
                    _logger.LogWarning(
                        "Discarding cache file {Path} because its content does not match hash {Hash}",
                        path,
                        expectedHash);
                    TryDeleteManagedCacheArtifact(
                        path,
                        "cache file with an invalid content hash",
                        contentHash: expectedHash,
                        onDeleted: indexed is null ? null : () =>
                            RemoveHashedFileInternal(indexed.Hash, indexed.PrefixedFilePath, removeDerivedFiles: false, persistMutation: true));
                    return null;
                }

                return TryStoreVerifiedFileCacheEntity(path, expectedHash, prefixedPath, snapshot) is null ? null : snapshot.File;
            }
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not verify cache file {Path} for hash {Hash}", path, expectedHash);
            return null;
        }
    }
}
