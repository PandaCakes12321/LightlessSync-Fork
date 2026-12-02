using ASCF;
using LightlessSync.API.Dto.Files;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;

namespace LightlessSync.Services.TextureCompression;

public sealed class Xubc7TextureDecodePipeline
{
    private static ReadOnlySpan<byte> Ktx2Magic =>
    [
        0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A
    ];

    private static readonly AscfReaderOptions Reader = ClientAscfOptions.Reader with
    {
        MaxRawFileBytes = Math.Min(ClientAscfOptions.Reader.MaxRawFileBytes, ClientAscfOptions.Reader.MaxInMemoryDecodeBytes),
        PreferNativeBlake3 = true,
    };

    private readonly ILogger<Xubc7TextureDecodePipeline> _logger;
    private readonly TextureProcessingMemory _memory;
    private readonly DownloadDecodeLimiter _decodeLimiter;

    public Xubc7TextureDecodePipeline(
        ILogger<Xubc7TextureDecodePipeline> logger,
        TextureProcessingMemory memory,
        DownloadDecodeLimiter decodeLimiter)
    {
        _logger = logger;
        _memory = memory;
        _decodeLimiter = decodeLimiter;
    }

    public bool IsAvailable(out string? failureReason)
        => Xubc7NativeModule.TryGetBindings(out _, out failureReason);

    public async Task<Xubc7TextureDecodeResult> TryDecodeAscfToTexFileAsync(
        Stream encodedAscf,
        string decodedKtx2Path,
        string outputTexPath,
        string profile,
        int maxDimension,
        CancellationToken token,
        IAscfStreamDecodeScheduler? scheduler = null,
        long? encodedLength = null)
    {
        try
        {
            if (scheduler is not null)
            {
                return await DecodeReadyTextureAsync(encodedAscf, encodedLength, scheduler,
                    outputTexPath, profile, maxDimension, token).ConfigureAwait(false);
            }

            if (maxDimension == 0)
            {
                byte[] ktx2;
                await using (await _decodeLimiter.AcquireAsync(token).ConfigureAwait(false))
                {
                    ktx2 = encodedLength is { } payloadLength
                        ? await AscfFileReader.DecodeStreamToArrayAsync(encodedAscf, payloadLength, Reader, token).ConfigureAwait(false)
                        : await AscfFileReader.DecodeStreamToArrayAsync(encodedAscf, Reader, token).ConfigureAwait(false);
                }
                if (!TryEstimateWorkingSet(ktx2, ktx2.Length, out long bytes))
                    return Xubc7TextureDecodeResult.Failed("decoded payload is not a supported KTX2 texture");

                await using IAsyncDisposable fullMemoryLease = await _memory.AcquireAsync(bytes, token).ConfigureAwait(false);
                await using IAsyncDisposable decodeLease = await _decodeLimiter.AcquireAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Xubc7TextureDecodeResult fullResult = TranscodeToFile(ktx2, outputTexPath, 0);
                if (!fullResult.Succeeded)
                    return fullResult;

                token.ThrowIfCancellationRequested();
                LogDecoded(profile, ktx2.Length, outputTexPath, 0);
                return fullResult;
            }

            await using (await _decodeLimiter.AcquireAsync(token).ConfigureAwait(false))
            {
                await AscfFileReader.DecodeStreamToFileAsync(
                    encodedAscf, decodedKtx2Path, transform: null, Reader, token)
                    .ConfigureAwait(false);
            }
        }
        catch (InvalidDataException ex)
        {
            _logger.LogDebug(ex, "Rejected invalid XUBC7 derived texture payload");
            return Xubc7TextureDecodeResult.Failed("invalid ASCF or XUBC7 payload");
        }

        using FileStream input = new(decodedKtx2Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] header = new byte[80];
        int headerBytes = await input.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, token)
            .ConfigureAwait(false);
        if (!TryEstimateWorkingSet(header.AsSpan(0, headerBytes), input.Length, maxDimension, out int firstMip, out long workingSetBytes))
        {
            return Xubc7TextureDecodeResult.Failed("decoded payload is not a supported KTX2 texture");
        }

        await using IAsyncDisposable memoryLease = await _memory.AcquireAsync(workingSetBytes, token).ConfigureAwait(false);
        await using var transcodeLease = await _decodeLimiter.AcquireAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Xubc7TextureDecodeResult result = TranscodeMappedFile(input, outputTexPath, firstMip);
        if (!result.Succeeded)
        {
            return result;
        }

        token.ThrowIfCancellationRequested();
        LogDecoded(profile, (int)input.Length, outputTexPath, firstMip);
        return result;
    }

    internal async Task<Xubc7TextureDecodeResult> DecodePrefixAsync(
        Stream spool, Xubc7TexturePrefix range, string outputPath, string profile, int maxDimension, CancellationToken token)
    {
        await using var context = await _decodeLimiter.AcquireContextAsync(token).ConfigureAwait(false);
        return await DecodeReadyTextureAsync(spool, range.EncodedSize, null, outputPath, profile, maxDimension, token, range)
            .ConfigureAwait(false);
    }

    private async Task<Xubc7TextureDecodeResult> DecodeReadyTextureAsync(
        Stream encoded, long? encodedLength, IAscfStreamDecodeScheduler? scheduler,
        string outputPath, string profile, int maxDimension, CancellationToken token, Xubc7TexturePrefix? range = null)
    {
        Xubc7NativeModule.StreamingDecoder? decoder = null;
        IAsyncDisposable? memoryLease = null;
        int firstMip = 0;
        try
        {
            long rawSize = range is { } prefix
                ? await AscfFileReader.DecodeVerifiedStoredRawPrefixAsync(encoded, prefix.EncodedSize,
                    prefix.Cutoff.RawBytes, prefix.Cutoff.PrefixBlake3, Reader, DecodeChunkAsync, token).ConfigureAwait(false)
                : await AscfFileReader.DecodeReadyStreamAsync(encoded, encodedLength, Reader, scheduler!, DecodeChunkAsync, token)
                    .ConfigureAwait(false);
            if (range is null && encodedLength is long length && encoded is ProgressiveFileReadStream spool
                && (spool.Position != length || await spool.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0))
                throw new InvalidDataException("XUBC7 download did not end at the advertised archive length.");

            token.ThrowIfCancellationRequested();
            if (decoder is null)
                return Xubc7TextureDecodeResult.Failed("incomplete KTX2 header");

            var outputHash = TexFileHelper.SaveBc7(outputPath, decoder.Output);
            LogDecoded(profile, checked((int)rawSize), outputPath, firstMip);
            return Xubc7TextureDecodeResult.Success((int)rawSize) with { OutputHash = outputHash };
        }
        finally
        {
            decoder?.Dispose();
            if (memoryLease is not null)
                await memoryLease.DisposeAsync().ConfigureAwait(false);
        }

        async ValueTask DecodeChunkAsync(ReadOnlyMemory<byte> chunk, long rawSize, CancellationToken cancellation)
        {
            if (decoder is null)
            {
                int? prefixLength = range?.Cutoff.RawBytes;
                if (!TryEstimateWorkingSet(chunk.Span, rawSize, maxDimension, out firstMip, out long bytes, prefixLength))
                    throw new InvalidDataException("Unsupported KTX2 texture header.");
                if (range is { } prefix && (rawSize != prefix.RawSize || firstMip != prefix.Cutoff.FirstMip))
                    throw new InvalidDataException("XUBC7 prefix metadata does not match its decoded header.");

                memoryLease = await _memory.AcquireAsync(bytes, cancellation).ConfigureAwait(false);
                decoder = new Xubc7NativeModule.StreamingDecoder(checked((int)rawSize), firstMip, prefixLength);
            }

            await using IAsyncDisposable lease = scheduler is null
                ? await _decodeLimiter.AcquireAsync(cancellation).ConfigureAwait(false)
                : await scheduler.AcquireAsync(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            await using var helper = decoder.CanAssist ? _decodeLimiter.TryAcquireHelper() : null;
            decoder.Append(chunk.Span, assist: helper is not null);
        }
    }

    private void LogDecoded(string profile, int bytes, string outputTexPath, int firstMip)
        => _logger.LogTrace(
            "Decoded XUBC7 derived texture payload ({Profile}, {Bytes} bytes, first mip {FirstMip}) to {Path}",
            string.IsNullOrWhiteSpace(profile) ? "default" : profile,
            bytes,
            firstMip,
            outputTexPath);

    internal static bool TryEstimateWorkingSet(ReadOnlySpan<byte> header, long inputBytes, out long workingSetBytes)
        => TryEstimateWorkingSet(header, inputBytes, 0, out _, out workingSetBytes);

    internal static bool TryEstimateWorkingSet(ReadOnlySpan<byte> header, long inputBytes, int maxDimension,
        out int firstMip, out long workingSetBytes, int? prefixLength = null)
    {
        firstMip = 0;
        workingSetBytes = 0;
        if (inputBytes is < 80 or > int.MaxValue || header.Length < 80 || !header.StartsWith(Ktx2Magic))
            return false;

        uint width = BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
        uint depth = BinaryPrimitives.ReadUInt32LittleEndian(header[28..]);
        uint layers = BinaryPrimitives.ReadUInt32LittleEndian(header[32..]);
        uint faces = BinaryPrimitives.ReadUInt32LittleEndian(header[36..]);
        uint levels = BinaryPrimitives.ReadUInt32LittleEndian(header[40..]);
        if (width is 0 or > ushort.MaxValue || height is 0 or > ushort.MaxValue
            || depth > 1 || layers > 1 || faces != 1 || levels is 0 or > 13
            || inputBytes < 80 + levels * 24)
            return false;

        firstMip = SelectFirstMip((int)width, (int)height, (int)levels, maxDimension);
        long outputBytes = 0;
        for (int mip = firstMip; mip < levels; ++mip)
        {
            long mipWidth = Math.Max(1, (int)width >> mip);
            long mipHeight = Math.Max(1, (int)height >> mip);
            outputBytes += ((mipWidth + 3) / 4) * ((mipHeight + 3) / 4) * 16;
        }
        if (outputBytes > int.MaxValue)
            return false;

        workingSetBytes = TextureProcessingMemory.EstimateWorkingSetBytes(
            Math.Max(1, (int)width >> firstMip), Math.Max(1, (int)height >> firstMip), 1, prefixLength ?? inputBytes);
        return true;
    }

    internal static int SelectFirstMip(int width, int height, int levels, int maxDimension)
    {
        var firstMip = TextureMipSelection.SelectFirstMip(width, height, levels, maxDimension);
        return firstMip == 0 || TextureCompressionCapabilities.SupportsBlockCompressedDimensions(
            Math.Max(1, width >> firstMip), Math.Max(1, height >> firstMip)) ? firstMip : 0;
    }

    private static unsafe Xubc7TextureDecodeResult TranscodeMappedFile(FileStream input, string outputTexPath, int firstMip)
    {
        using MemoryMappedFile mapping = MemoryMappedFile.CreateFromFile(
            input, mapName: null, capacity: 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using MemoryMappedViewAccessor view = mapping.CreateViewAccessor(0, input.Length, MemoryMappedFileAccess.Read);
        byte* data = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref data);
        try
        {
            ReadOnlySpan<byte> ktx2 = new(data + view.PointerOffset, checked((int)input.Length));
            return TranscodeToFile(ktx2, outputTexPath, firstMip);
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static Xubc7TextureDecodeResult TranscodeToFile(ReadOnlySpan<byte> ktx2, string outputTexPath, int firstMip)
    {
        if (!Xubc7NativeModule.TryTranscodeKtx2ToBc7(ktx2, firstMip, out var bc7, out var failureReason) || bc7 is null)
            return Xubc7TextureDecodeResult.Failed(failureReason ?? "native transcode failed");

        using (bc7)
            return Xubc7TextureDecodeResult.Success(ktx2.Length) with { OutputHash = TexFileHelper.SaveBc7(outputTexPath, bc7) };
    }
}

internal readonly record struct Xubc7TexturePrefix(long EncodedSize, int RawSize, Xubc7MipCutoffDto Cutoff);

public readonly record struct Xubc7TextureDecodeResult(bool Succeeded, int Ktx2Bytes, string? FailureReason)
{
    internal string? OutputHash { get; init; }

    public static Xubc7TextureDecodeResult Success(int ktx2Bytes)
        => new(true, ktx2Bytes, null);

    public static Xubc7TextureDecodeResult Failed(string failureReason)
        => new(false, 0, failureReason);
}
