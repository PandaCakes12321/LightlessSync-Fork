using ASCF;
using ASCF.Lz4;
using LightlessSync.Utils;

namespace LightlessSync.FileFormats.Ascf;

internal static class ClientAscfOptions
{
    private const AscfRawHashAlgorithms StoredIdentityHash = AscfRawHashAlgorithms.Blake3;
    private const int DownloadDecodeWorkerCount = 1;
    private static int UploadCompressionWorkerCount { get; } = Math.Clamp(Environment.ProcessorCount - 1, 1, 8);

    public static AscfWriterOptions UploadWriter { get; } = new()
    {
        RawHashAlgorithms = StoredIdentityHash,
        ResultHashAlgorithms = StoredIdentityHash,
        CompressionWorkerCount = UploadCompressionWorkerCount,
    };

    public static AscfReaderOptions Reader { get; } = new()
    {
        ResultHashAlgorithms = AscfRawHashAlgorithms.None,
        RequiredStoredHashAlgorithms = StoredIdentityHash,
        ParallelDecodeWorkerCount = DownloadDecodeWorkerCount,
        MaxParallelDecodeWorkerCount = DownloadDecodeWorkerCount,
        ParallelDecodeMode = AscfParallelDecodeMode.OrderedWrite,
    };

    public static Lz4FormatOptions Lz4 { get; } = Lz4FormatOptions.Default;

    public static Lz4FormatOptions Lz4FileHashing { get; } = Lz4 with
    {
        CopyBufferSize = 256 * 1024,
        PreferNativeBlake3 = true,
    };

    public static AscfReaderOptions CreateHashingReader(string expectedHash, long expectedRawSize = 0)
        => Reader with
        {
            ResultHashAlgorithms = GetRawHashAlgorithm(expectedHash),
            PreferNativeBlake3 = true,
            VerifyAdditionalStoredHashes = false,
            MaxRawFileBytes = expectedRawSize > 0 ? Math.Min(Reader.MaxRawFileBytes, expectedRawSize) : Reader.MaxRawFileBytes,
        };

    public static AscfWriterOptions CreateUploadWriter(string expectedHash)
    {
        var expectedAlgorithm = GetRawHashAlgorithm(expectedHash);
        return UploadWriter with
        {
            RawHashAlgorithms = StoredIdentityHash | expectedAlgorithm,
            ResultHashAlgorithms = StoredIdentityHash | expectedAlgorithm
        };
    }

    public static AscfRawHashAlgorithms GetRawHashAlgorithm(string hash)
        => GetRawHashAlgorithm(Crypto.DetectAlgo(hash));

    public static AscfRawHashAlgorithms GetRawHashAlgorithm(Crypto.HashAlgo algo)
        => algo switch
        {
            Crypto.HashAlgo.Blake3 => AscfRawHashAlgorithms.Blake3,
            Crypto.HashAlgo.Sha1 => AscfRawHashAlgorithms.Sha1,
            _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, null)
        };

    public static string GetExpectedRawHash(AscfRawHashes hashes, string expectedHash)
        => hashes.RequireHash(GetRawHashAlgorithm(expectedHash));
}
