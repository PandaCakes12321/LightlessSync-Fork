using ASCF.Lz4;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.FileFormats.Shared;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Utils;
using System.Runtime.CompilerServices;

namespace LightlessSync.FileCache;

/// <summary> computes and validates hashes for cached file content </summary>
public static class FileCacheHashService
{
    private static readonly ConditionalWeakTable<FileCacheEntity, VerifiedAlias> VerifiedAliases = new();

    internal static int MaximumIdentityCheckConcurrency { get; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    internal static int MaximumRecoveryWorkers { get; } = Environment.ProcessorCount >= 8 ? 2 : 1;

    internal readonly struct HashSlot : IDisposable
    {
        private static readonly SemaphoreSlim _ordinary = new(1, 1);
        private static readonly SemaphoreSlim _all = new(MaximumRecoveryWorkers, MaximumRecoveryWorkers);
        private readonly bool _holdsOrdinary;

        private HashSlot(bool holdsOrdinary) => _holdsOrdinary = holdsOrdinary;

        public static HashSlot Enter(CancellationToken token)
        {
            using var wait = OperationTimingProfile.MeasureCurrent("work.raw_hash_wait");
            _ordinary.Wait(token);
            try
            {
                _all.Wait(token);
                return new(true);
            }
            catch
            {
                _ordinary.Release();
                throw;
            }
        }

        public static async ValueTask<HashSlot> EnterRecoveryAsync(bool batch, CancellationToken token)
        {
            using var wait = OperationTimingProfile.MeasureCurrent("work.raw_hash_wait");

            if (!batch)
                await _ordinary.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await _all.WaitAsync(token).ConfigureAwait(false);
                return new(!batch);
            }
            catch
            {
                if (!batch)
                    _ordinary.Release();
                throw;
            }
        }

        public void Dispose()
        {
            _all.Release();
            if (_holdsOrdinary)
                _ordinary.Release();
        }
    }

    public readonly record struct HashValidationResult(bool IsValid, string ComputedHash, Exception? Error);
    internal readonly record struct RawFileHashSnapshot(string Hash, FileGenerationSnapshot File);

    private sealed record VerifiedAlias(string Hash, FileGenerationSnapshot File)
    {
        public bool Matches(string path, string expectedHash)
            => string.Equals(Hash, expectedHash, StringComparison.OrdinalIgnoreCase) && File.IsCurrent(path);
    }

    internal static bool TryComputeStableRawFileHash(
        string filePath,
        Crypto.HashAlgo algorithm,
        out RawFileHashSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        using var slot = HashSlot.Enter(cancellationToken);
        return TryReadRawFileHash(filePath, algorithm, out snapshot, cancellationToken);
    }

    internal static async ValueTask<RawFileHashSnapshot?> ReadRecoveryHashAsync(
        string path, string expectedHash, bool batch, CancellationToken token)
    {
        using var slot = await HashSlot.EnterRecoveryAsync(batch, token).ConfigureAwait(false);
        return TryReadRawFileHash(path, Crypto.DetectAlgo(expectedHash), out var snapshot, token) ? snapshot : null;
    }

    internal static async ValueTask<FileGenerationSnapshot?> VerifyDownloadAliasAsync(
        FileCacheEntity entry, string path, string expectedHash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        VerifiedAliases.TryGetValue(entry, out var known);
        if (known?.Matches(path, expectedHash) == true)
            return known.File;

        using var slot = await HashSlot.EnterRecoveryAsync(batch: false, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (VerifiedAliases.TryGetValue(entry, out var fresh) && !ReferenceEquals(known, fresh) && fresh.Matches(path, expectedHash))
            return fresh.File;

        if (!TryReadRawFileHash(path, Crypto.DetectAlgo(expectedHash), out var snapshot, token)
            || !string.Equals(snapshot.Hash, expectedHash, StringComparison.OrdinalIgnoreCase))
            return null;

        if (snapshot.File.Identity is not null)
            VerifiedAliases.AddOrUpdate(entry, new(snapshot.Hash, snapshot.File));
        return snapshot.File;
    }

    private static bool TryReadRawFileHash(string filePath, Crypto.HashAlgo algorithm, out RawFileHashSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (TryReadStableFile(
                filePath,
                stream => Crypto.ComputeStreamHash(stream, algorithm, cancellationToken),
                out var hash,
                out var file,
                cancellationToken))
        {
            snapshot = new(hash, file);
            return true;
        }

        snapshot = default;
        return false;
    }

    internal static bool TryValidateStableRawFileHash(
        string filePath,
        string expectedHash,
        out bool matches,
        CancellationToken cancellationToken = default)
    {
        if (!TryComputeStableRawFileHash(filePath, Crypto.DetectAlgo(expectedHash), out var snapshot, cancellationToken))
        {
            matches = false;
            return false;
        }

        matches = string.Equals(snapshot.Hash, expectedHash, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    internal static bool TryComputeStableRawFileHashes(
        string filePath,
        out Crypto.FileHashes hashes,
        out FileGenerationSnapshot file,
        CancellationToken cancellationToken = default)
    {
        using var slot = HashSlot.Enter(cancellationToken);
        return TryReadStableFile(filePath, stream => Crypto.ComputeStreamHashes(stream, cancellationToken),
            out hashes, out file, cancellationToken);
    }

    internal static bool TryReadFileMetadata(FileInfo file, out FileGenerationSnapshot snapshot)
    {
        try
        {
            if (!file.Exists)
            {
                snapshot = default;
                return false;
            }

            snapshot = FileGenerationSnapshot.ReadMetadata(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            snapshot = default;
            return false;
        }
    }

    internal static (FileGenerationSnapshot File, int RawSize)? ReadWrappedUploadMetadata(string path)
    {
        using var stream = Crypto.OpenFileForHashing(path);
        var file = FileGenerationSnapshot.Read(stream.SafeFileHandle);
        Span<byte> header = stackalloc byte[WrappedLz4FileFormat.HeaderSize];
        return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
            && WrappedLz4FileFormat.TryReadHeader(file.Length, header, ClientAscfOptions.Lz4) is { } wrapped
                ? (file, wrapped.OutputLength) : null;
    }

    internal static bool TryReadStableFile<T>(
        string filePath,
        Func<Stream, T> compute,
        out T result,
        out FileGenerationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        using var hashTiming = OperationTimingProfile.MeasureCurrent("work.raw_hash");
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheContentHashing);
        const int attempts = 2;

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = Crypto.OpenFileForHashing(filePath);
            var before = FileGenerationSnapshot.Read(stream.SafeFileHandle);

            result = compute(stream);

            // Check the current path while the original handle is still open.
            if (before.IsCurrent(filePath))
            {
                snapshot = before;
                return true;
            }
        }

        result = default!;
        snapshot = default;
        return false;
    }

    /// <summary> validate wrapped lz4 upload bytes against the expected content hash </summary>
    public static bool TryValidateWrappedLz4Bytes(string expectedHash, byte[] compressed, out string computedHash, out Exception? error)
    {
        computedHash = string.Empty;
        error = null;

        try
        {
            var algo = Crypto.DetectAlgo(expectedHash);
            computedHash = ComputeWrappedLz4BufferHash(compressed, algo);
            return string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    /// <summary> validate a wrapped lz4 upload file against the expected content hash </summary>
    public static async Task<HashValidationResult> TryValidateWrappedLz4FileAsync(string expectedHash, string compressedFilePath, CancellationToken token)
    {
        try
        {
            var algo = Crypto.DetectAlgo(expectedHash);
            var computedHash = await ComputeWrappedLz4FileHashAsync(compressedFilePath, algo, token).ConfigureAwait(false);
            return new HashValidationResult(
                string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase),
                computedHash,
                null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new HashValidationResult(false, string.Empty, ex);
        }
    }

    /// <summary> compute the raw content hash from a wrapped lz4 file </summary>
    public static async Task<string> ComputeWrappedLz4FileHashAsync(string compressedFilePath, Crypto.HashAlgo algo, CancellationToken token)
    {
        var info = new FileInfo(compressedFilePath);
        var header = await WrappedLz4FileFormat
            .TryReadHeaderAsync(compressedFilePath, info.Length, ClientAscfOptions.Lz4.BufferSize, ClientAscfOptions.Lz4, token)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("Wrapped LZ4 header is invalid.");
        var algorithm = ClientAscfOptions.GetRawHashAlgorithm(algo);
        var result = await WrappedLz4FileFormat
            .ComputeRawHashesAsync(
                compressedFilePath,
                header,
                algorithm,
                ClientAscfOptions.Lz4.BufferSize,
                ClientAscfOptions.Lz4.CopyBufferSize,
                token)
            .ConfigureAwait(false);

        return result.Hashes.RequireHash(algorithm);
    }

    /// <summary> compute the raw content hash from wrapped lz4 bytes </summary>
    public static string ComputeWrappedLz4BufferHash(ReadOnlySpan<byte> compressed, Crypto.HashAlgo algo)
    {
        var algorithm = ClientAscfOptions.GetRawHashAlgorithm(algo);
        var result = WrappedLz4FileFormat.ComputeRawHashes(compressed, algorithm, ClientAscfOptions.Lz4);
        return result.Hashes.RequireHash(algorithm);
    }

    /// <summary> compute the hash for raw file content bytes </summary>
    public static string ComputeRawBufferHash(ReadOnlySpan<byte> data, Crypto.HashAlgo algo)
        => FileContentHash.ComputeBufferHash(data, algo);
}
