using ASCF;

namespace LightlessSync.FileFormats.Ascf;

internal static class ClientAscfResumeValidator
{
    public static async Task<AscfPartialValidationResult> ValidateLocalAsync(
        string path,
        long length,
        string expectedHash,
        bool allowPartial,
        CancellationToken token)
    {
        AscfFileMetadata metadata;
        try
        {
            metadata = await AscfFileReader.ReadPartialMetadataAsync(path, ClientAscfOptions.Reader, token)
                .ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("The partial ASCF download has an incomplete header.", ex);
        }

        var storedHash = metadata.StoredHashes.GetHash(ClientAscfOptions.GetRawHashAlgorithm(expectedHash));
        if (storedHash is not null && !string.Equals(storedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The ASCF download does not match the requested hash.");

        if (!allowPartial && metadata.EncodedSize > length)
            return default;

        var partial = await AscfFileReader
            .ValidatePartialFileAsync(path, ClientAscfOptions.Reader, token)
            .ConfigureAwait(false);
        if (!partial.HeaderValid || partial.IsCorrupt)
            throw new InvalidDataException("The partial ASCF download is invalid.");

        return partial.IsComplete || allowPartial ? partial : default;
    }
}
