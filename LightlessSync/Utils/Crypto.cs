using ASCF;
using Blake3;
using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LightlessSync.Utils;

public static class Crypto
{
    private const int _bufferSize = 65536;
    private const int LargeFileHashBufferSize = 256 * 1024;
    internal const int Blake3HashSize = 32;
    internal const int Blake3HexLength = Blake3HashSize * 2;
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789ABCDEFabcdef");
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

    internal static bool HasOnlyHexDigits(ReadOnlySpan<char> text) => !text.ContainsAnyExcept(HexDigits);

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

    internal static string ComputeStreamHash(Stream stream, HashAlgo algo, CancellationToken cancellationToken = default, long? lengthHint = null)
    {
        var compute = GetStreamHasher(algo);
        long length = lengthHint ?? (stream is FileStream { CanSeek: true } file ? file.Length : 0);
        return compute(stream, length, cancellationToken);
    }

    internal static Func<Stream, long, CancellationToken, string> GetStreamHasher(HashAlgo algo)
        => algo switch
        {
            HashAlgo.Blake3 => ComputeStreamHashBlake3,
            HashAlgo.Sha1 => ComputeStreamHashSha1,
            _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, null),
        };

    internal static FileHashes ComputeStreamHashes(Stream stream, long lengthHint, CancellationToken cancellationToken)
    {
        using var hasher = new AscfRawContentHasher(AscfRawHashAlgorithms.Sha1 | AscfRawHashAlgorithms.Blake3, preferNativeBlake3: true);
        AppendStreamHashData(stream, lengthHint, cancellationToken, hasher);
        return new FileHashes(GetHashHex(hasher, AscfRawHashAlgorithms.Sha1), GetHashHex(hasher, AscfRawHashAlgorithms.Blake3));
    }

    /// <summary>
    /// Compute file hash asynchronously with given algorithm, supports BLAKE3 and SHA1 for file hashing
    /// </summary>
    /// <param name="filePath">Filepath for the hashing</param>
    /// <param name="algo">BLAKE3 or Sha1</param>
    /// <returns>Hashed file hash</returns>
    /// <exception cref="ArgumentOutOfRangeException">Not a valid HashAlgo or Filepath</exception>
    public static Task<string> ComputeFileHashAsync(string filePath, HashAlgo algo, CancellationToken cancellationToken = default)
        => ComputeFileHashAsync(filePath, algo, 0, cancellationToken);

    internal static async Task<string> ComputeFileHashAsync(string filePath, HashAlgo algo, long lengthHint, CancellationToken cancellationToken)
    {
        if (algo is not (HashAlgo.Blake3 or HashAlgo.Sha1))
            throw new ArgumentOutOfRangeException(nameof(algo), algo, message: null);
        var stream = OpenFileForHashing(filePath, asynchronous: true);
        await using (stream.ConfigureAwait(false))
            return await ComputeStreamHashAsync(stream, algo, lengthHint, cancellationToken).ConfigureAwait(false);
    }

    internal static Task<string> ComputeStreamHashAsync(Stream stream, HashAlgo algo, long lengthHint, CancellationToken cancellationToken)
    {
        int bufferSize = GetHashBufferSize(lengthHint);
        return algo switch
        {
            HashAlgo.Blake3 => ComputeStreamHashBlake3Async(stream, bufferSize, cancellationToken),
            HashAlgo.Sha1 => ComputeStreamHashSha1Async(stream, bufferSize, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, null)
        };
    }

    private static async Task<string> ComputeStreamHashSha1Async(Stream stream, int bufferSize, CancellationToken cancellationToken)
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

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

    private static async Task<string> ComputeStreamHashBlake3Async(Stream stream, int bufferSize, CancellationToken cancellationToken)
    {
        using var hasher = new AscfRawContentHasher(AscfRawHashAlgorithms.Blake3, preferNativeBlake3: true);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        try
        {
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer.AsSpan(0, bytesRead));
            }

            return GetHashHex(hasher, AscfRawHashAlgorithms.Blake3);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Computes a stream hash with SHA-1
    /// </summary>
    private static string ComputeStreamHashSha1(Stream stream, long lengthHint, CancellationToken cancellationToken)
    {
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        AppendStreamHashData(stream, lengthHint, cancellationToken, hasher: null, sha1);
        return FinalizeSha1(sha1);
    }

    /// <summary>
    /// Computes a stream hash with BLAKE3
    /// </summary>
    private static string ComputeStreamHashBlake3(Stream stream, long lengthHint, CancellationToken cancellationToken)
    {
        using var hasher = new AscfRawContentHasher(AscfRawHashAlgorithms.Blake3, preferNativeBlake3: true);
        AppendStreamHashData(stream, lengthHint, cancellationToken, hasher);
        return GetHashHex(hasher, AscfRawHashAlgorithms.Blake3);
    }

    private static void AppendStreamHashData(Stream stream, long lengthHint, CancellationToken cancellationToken,
        AscfRawContentHasher? hasher, IncrementalHash? sha1 = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(GetHashBufferSize(lengthHint));
        try
        {
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sha1 is null)
                    hasher!.AppendData(buffer.AsSpan(0, bytesRead));
                else
                    sha1.AppendData(buffer, 0, bytesRead);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static string GetHashHex(AscfRawContentHasher hasher, AscfRawHashAlgorithms algorithm)
    {
        bool blake3 = algorithm == AscfRawHashAlgorithms.Blake3;
        Span<byte> digest = stackalloc byte[blake3 ? Blake3HashSize : 20];
        hasher.GetCurrentHash(algorithm, digest);
        return blake3 ? Convert.ToHexStringLower(digest) : Convert.ToHexString(digest);
    }

    private static int GetHashBufferSize(long length)
        => length >= LargeFileHashBufferSize ? LargeFileHashBufferSize : _bufferSize;

    internal static FileStream OpenFileForHashing(string filePath, bool asynchronous = false)
        => new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            _bufferSize,
            FileOptions.SequentialScan | (asynchronous ? FileOptions.Asynchronous : FileOptions.None));

    internal static string FinalizeSha1(IncrementalHash sha1)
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
        => ComputeBlake3(Encoding.UTF8.GetBytes(input));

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
