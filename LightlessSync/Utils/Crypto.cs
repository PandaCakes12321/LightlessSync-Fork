using ASCF;
using Blake3;
using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LightlessSync.Utils;

public static class Crypto
{
    //This buffersize seems to be the best sweetpoint for Linux and Windows
    private const int _bufferSize = 65536;
    internal const int Blake3HashSize = 32;
    private static readonly ConcurrentDictionary<(string, ushort), string> _hashListPlayersSHA256 = new();
    private static readonly ConcurrentDictionary<string, string> _hashListSHA256 = new(StringComparer.Ordinal);

    // BLAKE3 hash caches
    private static readonly ConcurrentDictionary<(string, ushort), string> _hashListPlayersBlake3 = new();
    private static readonly ConcurrentDictionary<string, string> _hashListBlake3 = new(StringComparer.Ordinal);

    /// <summary>
    /// Supports Blake3 or SHA1 for file transfers, no SHA256 supported on it
    /// </summary>
    public enum HashAlgo
    {
        Blake3,
        Sha1
    }

    internal readonly record struct FileHashes(string Sha1, string Blake3)
    {
        public string Get(HashAlgo algorithm)
            => algorithm == HashAlgo.Sha1 ? Sha1 : Blake3;
    }

    /// <summary>
    /// Detects which algo is being used for the file
    /// </summary>
    /// <param name="hashHex">Hashed string</param>
    /// <returns>HashAlgo</returns>
    public static HashAlgo DetectAlgo(string hashHex)
    {
        if (hashHex.Length == 40)
            return HashAlgo.Sha1;

        return HashAlgo.Blake3;
    }

    #region File Hashing

    /// <summary>
    /// Compute hash of a byte buffer with given algorithm, supports BLAKE3 and SHA1
    /// </summary>
    /// <param name="data">Byte data to hash</param>
    /// <param name="algo">BLAKE3 or Sha1</param>
    /// <returns>Hex-encoded hash string</returns>
    public static string ComputeHash(ReadOnlySpan<byte> data, HashAlgo algo)
    {
        return algo switch
        {
            HashAlgo.Blake3 => ComputeBlake3(data),
            HashAlgo.Sha1 => ComputeSha1(data),
            _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, null)
        };
    }

    private static string ComputeSha1(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[20]; // SHA1 is 20 bytes
        SHA1.HashData(data, hash);
        return Convert.ToHexString(hash);
    }

    private static string ComputeBlake3(ReadOnlySpan<byte> data)
    {
        using var hasher = CreateBlake3Hasher();
        hasher.Update(data);
        Span<byte> hash = stackalloc byte[Blake3HashSize];
        hasher.Finalize(hash);
        return Convert.ToHexString(hash);
    }

    internal static Hasher CreateBlake3Hasher()
        => AscfBlake3.CreateHasher();

    /// <summary>
    /// Compute file hash with given algorithm, supports BLAKE3 and Sha1 for file hashing
    /// </summary>
    /// <param name="filePath">Filepath for the hashing</param>
    /// <param name="algo">BLAKE3 or Sha1</param>
    /// <returns>Hashed file hash</returns>
    /// <exception cref="ArgumentOutOfRangeException">Not a valid HashAlgo or Filepath</exception>
    public static string ComputeFileHash(string filePath, HashAlgo algo)
    {
        using var stream = OpenFileForHashing(filePath);
        return ComputeStreamHash(stream, algo);
    }

    internal static FileHashes ComputeFileHashes(string filePath)
    {
        using var stream = OpenFileForHashing(filePath);
        return ComputeStreamHashes(stream);
    }

    internal static string ComputeStreamHash(Stream stream, HashAlgo algo, CancellationToken cancellationToken = default)
        => algo switch
        {
            HashAlgo.Blake3 => ComputeStreamHashBlake3(stream, cancellationToken),
            HashAlgo.Sha1 => ComputeStreamHashSha1(stream, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, null),
        };

    internal static FileHashes ComputeStreamHashes(Stream stream, CancellationToken cancellationToken = default)
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var blake3 = CreateBlake3Hasher();
        var buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);

        try
        {
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var data = buffer.AsSpan(0, bytesRead);
                sha1.AppendData(data);
                blake3.Update(data);
            }

            Span<byte> sha1Hash = stackalloc byte[20];
            if (!sha1.TryGetHashAndReset(sha1Hash, out var written) || written != sha1Hash.Length)
            {
                throw new CryptographicException("Could not compute the SHA-1 file hash.");
            }

            return new FileHashes(Convert.ToHexString(sha1Hash), blake3.Finalize().ToString());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Compute file hash asynchronously with given algorithm, supports BLAKE3 and SHA1 for file hashing
    /// </summary>
    /// <param name="filePath">Filepath for the hashing</param>
    /// <param name="algo">BLAKE3 or Sha1</param>
    /// <returns>Hashed file hash</returns>
    /// <exception cref="ArgumentOutOfRangeException">Not a valid HashAlgo or Filepath</exception>
    public static async Task<string> ComputeFileHashAsync(string filePath, HashAlgo algo, CancellationToken cancellationToken = default)
    {
        return algo switch
        {
            HashAlgo.Blake3 => await ComputeFileHashBlake3Async(filePath, cancellationToken).ConfigureAwait(false),
            HashAlgo.Sha1 => await ComputeFileHashSha1Async(filePath, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, message: null)
        };
    }

    /// <summary>
    /// Computes an file hash with SHA1
    /// </summary>
    /// <param name="filePath">Filepath that has to be computed</param>
    /// <returns>Hashed file in hex string</returns>
    private static string ComputeStreamHashSha1(Stream stream, CancellationToken cancellationToken)
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = RentHashBuffer(stream);

        try
        {
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sha1.AppendData(buffer, 0, bytesRead);
            }

            return FinalizeSha1(sha1);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Computes an file hash with SHA1 asynchronously
    /// </summary>
    /// <param name="filePath">Filepath that has to be computed</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Hashed file in hex string hashed in SHA1</returns>
    private static async Task<string> ComputeFileHashSha1Async(string filePath, CancellationToken cancellationToken)
    {
        var stream = OpenFileForHashing(filePath, asynchronous: true);
        await using (stream.ConfigureAwait(false))
        {
            using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);

            try
            {
                int bytesRead;
                while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    sha1.AppendData(buffer, 0, bytesRead);
                }

                return FinalizeSha1(sha1);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>
    /// Computes an file hash with Blake3
    /// </summary>
    /// <param name="filePath">Filepath that has to be computed</param>
    /// <returns>Hashed file in hex string hashed in Blake3</returns>
    private static string ComputeStreamHashBlake3(Stream stream, CancellationToken cancellationToken)
    {
        using var hasher = CreateBlake3Hasher();
        var buffer = RentHashBuffer(stream);

        try
        {
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hasher.Update(buffer.AsSpan(0, bytesRead));
            }

            return hasher.Finalize().ToString();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static byte[] RentHashBuffer(Stream stream)
    {
        const int largeFileBufferSize = 256 * 1024;
        return ArrayPool<byte>.Shared.Rent(stream is FileStream { CanSeek: true, Length: >= largeFileBufferSize }
            ? largeFileBufferSize : _bufferSize);
    }

    /// <summary>
    /// Computes an file hash with Blake3 asynchronously
    /// </summary>
    /// <param name="filePath">Filepath that has to be computed</param>
    /// <returns>Hashed file in hex string hashed in Blake3</returns>
    private static async Task<string> ComputeFileHashBlake3Async(string filePath, CancellationToken cancellationToken)
    {
        var stream = OpenFileForHashing(filePath, asynchronous: true);
        await using (stream.ConfigureAwait(false))
        {
            using var hasher = CreateBlake3Hasher();
            var buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);

            try
            {
                int bytesRead;
                while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hasher.Update(buffer.AsSpan(0, bytesRead));
                }

                return hasher.Finalize().ToString();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    internal static FileStream OpenFileForHashing(string filePath, bool asynchronous = false)
        => new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            _bufferSize,
            FileOptions.SequentialScan | (asynchronous ? FileOptions.Asynchronous : FileOptions.None));

    private static string FinalizeSha1(IncrementalHash sha1)
    {
        Span<byte> hash = stackalloc byte[20];
        if (!sha1.TryGetHashAndReset(hash, out var written) || written != hash.Length)
        {
            throw new CryptographicException("Could not compute the SHA-1 file hash.");
        }

        return Convert.ToHexString(hash);
    }
    #endregion


    #region String hashing

    public static string GetBlake3Hash(this (string, ushort) playerToHash)
    {
        return _hashListPlayersBlake3.GetOrAdd(playerToHash, static key => ComputeBlake3Hex(key.Item1 + key.Item2.ToString()));
    }

    /// <summary>
    /// Computes or gets an Blake3 hash(ed) string.
    /// </summary>
    /// <param name="stringToHash">String that needs to be hashsed</param>
    /// <returns>Hashed string</returns>
    public static string GetBlake3Hash(this string stringToHash)
    {
        return GetOrComputeBlake3(stringToHash);
    }

    private static string GetOrComputeBlake3(string stringToCompute)
    {
        return _hashListBlake3.GetOrAdd(stringToCompute, ComputeBlake3Hex);
    }

    private static string ComputeBlake3Hex(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);

        using var hasher = CreateBlake3Hasher();
        hasher.Update(bytes);
        Span<byte> hash = stackalloc byte[Blake3HashSize];
        hasher.Finalize(hash);
        return Convert.ToHexString(hash);
    }

    public static string GetHash256(this (string, ushort) playerToHash)
    {
        return _hashListPlayersSHA256.GetOrAdd(playerToHash, static value =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Item1 + value.Item2.ToString()))));
    }

    /// <summary>
    /// Computes or gets an SHA256 hash(ed) string.
    /// </summary>
    /// <param name="stringToHash">String that needs to be hashsed</param>
    /// <returns>Hashed string</returns>
    public static string GetHash256(this string stringToHash)
    {
        return _hashListSHA256.GetOrAdd(stringToHash, ComputeHashSHA256);
    }

    private static string ComputeHashSHA256(string stringToCompute)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stringToCompute)));
    }

    #endregion
}