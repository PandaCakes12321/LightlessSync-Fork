using ASCF;

namespace LightlessSync.FileFormats.Ascf;

internal static class ClientAscfResumeValidator
{
    public static async Task<AscfPartialValidationResult> ValidateLocalAsync(
        FileStream input,
        long length,
        string expectedHash,
        bool allowPartial,
        CancellationToken token)
    {
        var partial = await AscfFileReader
            .ValidatePartialFileAsync(input, ClientAscfOptions.Reader, ShouldValidateChunks, token)
            .ConfigureAwait(false);
        if (!partial.HeaderValid && !partial.IsCorrupt)
            throw new InvalidDataException("The partial ASCF download has an incomplete header.");
        if (!partial.HeaderValid || partial.IsCorrupt)
            throw new InvalidDataException("The partial ASCF download is invalid.");

        return partial.IsComplete || allowPartial ? partial : default;

        bool ShouldValidateChunks(AscfFileMetadata metadata)
        {
            var storedHash = metadata.StoredHashes.GetHash(ClientAscfOptions.GetRawHashAlgorithm(expectedHash));
            if (storedHash is not null && !string.Equals(storedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The ASCF download does not match the requested hash.");

            return allowPartial || metadata.EncodedSize <= length;
        }
    }
}
