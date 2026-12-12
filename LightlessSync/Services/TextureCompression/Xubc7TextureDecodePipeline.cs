using ASCF;
using LightlessSync.API.Dto.Files;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;

namespace LightlessSync.Services.TextureCompression;

public sealed class Xubc7TextureDecodePipeline
{
    private const int MinimumBufferedReplayBytes = 2 * 1024 * 1024;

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
    private int _replayingBufferedPrefix;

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
        => Xubc7NativeModule.IsAvailable(out failureReason);

    public Task<Xubc7TextureDecodeResult> TryDecodeAscfToTexFileAsync(
        Stream encodedAscf,
        string? decodedKtx2Path,
        string outputTexPath,
        string profile,
        int maxDimension,
        CancellationToken token,
        IAscfStreamDecodeScheduler? scheduler = null,
        long? encodedLength = null)
        => DecodeFullAsync(new(encodedAscf, scheduler, encodedLength), decodedKtx2Path, outputTexPath, profile, maxDimension, token);

    internal Task<Xubc7TextureDecodeResult> DecodeAsync(Xubc7TextureInput source, string? decodedKtx2Path,
        string outputTexPath, string profile, int maxDimension, CancellationToken token, string? expectedSourceHash = null)
        => source.Prefix is not null
            ? DecodePrefixAsync(source, outputTexPath, profile, maxDimension, token)
            : DecodeFullAsync(source, decodedKtx2Path, outputTexPath, profile, maxDimension, token, expectedSourceHash);

    private async Task<Xubc7TextureDecodeResult> DecodeFullAsync(Xubc7TextureInput source, string? decodedKtx2Path,
        string outputTexPath, string profile, int maxDimension, CancellationToken token, string? expectedSourceHash = null)
    {
        try
        {
            if (source.Scheduler is not null)
                return await DecodeReadyTextureAsync(source, outputTexPath, profile, maxDimension, token, expectedSourceHash).ConfigureAwait(false);

            Stream encodedAscf = source.EncodedStream!;
            if (!source.NeedsKtx2Staging(maxDimension, expectedSourceHash))
            {
                byte[] ktx2;
                await using (await _decodeLimiter.AcquireAsync(token).ConfigureAwait(false))
                {
                    ktx2 = source.EncodedLength is { } payloadLength
                        ? await AscfFileReader.DecodeStreamToArrayAsync(encodedAscf, payloadLength, Reader, token).ConfigureAwait(false)
                        : await AscfFileReader.DecodeStreamToArrayAsync(encodedAscf, Reader, token).ConfigureAwait(false);
                }
                if (!TryReadKtx2Layout(ktx2, ktx2.Length, out var layout) || !layout.TryEstimateWorkingSet(ktx2.Length, 0, out long bytes))
                    return Xubc7TextureDecodeResult.Failed("decoded payload is not a supported KTX2 texture");

                await using IAsyncDisposable fullMemoryLease = await _memory.AcquireAsync(bytes, token).ConfigureAwait(false);
                await using IAsyncDisposable decodeLease = await _decodeLimiter.AcquireAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                int outputMip = layout.SelectFirstMip(maxDimension);
                Xubc7TextureDecodeResult fullResult = TranscodeToFile(ktx2, outputTexPath, profile, outputMip,
                    expectedSourceHash: expectedSourceHash);
                if (!fullResult.Succeeded)
                    return fullResult;

                token.ThrowIfCancellationRequested();
                LogDecoded(profile, ktx2.Length, outputTexPath, outputMip);
                return fullResult;
            }

            ArgumentNullException.ThrowIfNull(decodedKtx2Path);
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
        Xubc7TextureDecodeResult result = TranscodeMappedFile(input, outputTexPath, profile, firstMip);
        if (!result.Succeeded)
        {
            return result;
        }

        token.ThrowIfCancellationRequested();
        LogDecoded(profile, (int)input.Length, outputTexPath, firstMip);
        return result;
    }

    internal async Task<Xubc7TextureDecodeResult> DecodePrefixAsync(
        Xubc7TextureInput input, string outputPath, string profile, int maxDimension, CancellationToken token)
    {
        await using var releaseBuffer = input.BufferOwner;
        await using var context = await _decodeLimiter.AcquireContextAsync(token).ConfigureAwait(false);
        return input.PrefixPath is { } path && input.Prefix is { } prefix
            ? await DecodeSpooledPrefixAsync(path, prefix, outputPath, profile, maxDimension, token).ConfigureAwait(false)
            : await DecodeReadyTextureAsync(input, outputPath, profile, maxDimension, token).ConfigureAwait(false);
    }

    private async Task<Xubc7TextureDecodeResult> DecodeSpooledPrefixAsync(string path, Xubc7TexturePrefix prefix,
        string outputPath, string profile, int maxDimension, CancellationToken token)
    {
        await using var spool = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        int length = prefix.EncodedBytes;
        if (length is < MinimumBufferedReplayBytes or > AscfDownloadBufferPool.MaximumXubc7PrefixBytes
            || Interlocked.CompareExchange(ref _replayingBufferedPrefix, 1, 0) != 0)
            return await DecodeReadyTextureAsync(new(spool, prefix), outputPath, profile, maxDimension, token).ConfigureAwait(false);

        byte[]? body = null;
        try
        {
            if (spool.Length != length)
                throw new InvalidDataException("XUBC7 spool length does not match the selected mip cutoff.");

            body = AscfDownloadBufferPool.Xubc7Prefixes.Rent(length);
            var bytes = body.AsMemory(0, length);
            await spool.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (spool.Position != spool.Length)
                throw new InvalidDataException("XUBC7 spool contained trailing bytes.");

            return await DecodeReadyTextureAsync(new(bytes, prefix), outputPath, profile, maxDimension, token).ConfigureAwait(false);
        }
        finally
        {
            if (body is not null)
                AscfDownloadBufferPool.Xubc7Prefixes.Return(body);
            Volatile.Write(ref _replayingBufferedPrefix, 0);
        }
    }

    private async Task<Xubc7TextureDecodeResult> DecodeReadyTextureAsync(
        Xubc7TextureInput input, string outputPath, string profile, int maxDimension, CancellationToken token,
        string? expectedSourceHash = null)
    {
        var range = input.Prefix;
        var scheduler = input.Scheduler;
        Xubc7NativeModule.StreamingDecoder? decoder = null;
        byte[]? rented = null;
        Memory<byte> preserved = default;
        int written = 0;
        ByteBudgetLimiter.Lease? memoryLease = null;
        int firstMip = 0;
        try
        {
            AscfDecodedChunkConsumer consume = DecodeChunkAsync;
            Task<long> decode;
            if (range is { } prefix)
            {
                decode = input.EncodedStream is { } stream
                    ? AscfFileReader.DecodeVerifiedStoredRawPrefixAsync(stream, prefix.EncodedSize,
                        prefix.RawBytes, prefix.Blake3, Reader, consume, token)
                    : AscfFileReader.DecodeVerifiedStoredRawPrefixAsync(input.BufferedPrefix, prefix.EncodedSize,
                        prefix.RawBytes, prefix.Blake3, Reader, consume, token);
            }
            else
            {
                decode = AscfFileReader.DecodeReadyStreamAsync(input.EncodedStream!, input.EncodedLength, Reader, scheduler!, consume, token);
            }

            long rawSize = await decode.ConfigureAwait(false);
            if (range is null && input.EncodedLength is long length && input.EncodedStream is ProgressiveFileReadStream spool
                && !await spool.TryFinishAtAsync(length, token).ConfigureAwait(false))
                throw new InvalidDataException("XUBC7 download did not end at the advertised archive length.");

            token.ThrowIfCancellationRequested();
            if (!preserved.IsEmpty)
            {
                await using var nativeLease = await _decodeLimiter.AcquireAsync(token).ConfigureAwait(false);
                var result = TranscodeToFile(preserved.Span[..written], outputPath, profile, firstMip,
                    checked((int)rawSize), expectedSourceHash);
                if (result.Succeeded)
                    LogDecoded(profile, checked((int)rawSize), outputPath, firstMip);
                return result;
            }
            if (decoder is null)
                return Xubc7TextureDecodeResult.Failed("incomplete KTX2 header");

            var outputHash = TexFileHelper.SaveBc7(outputPath, decoder.Output);
            LogDecoded(profile, checked((int)rawSize), outputPath, firstMip);
            return Xubc7TextureDecodeResult.Success((int)rawSize) with { OutputHash = outputHash };
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
            decoder?.Dispose();
            if (memoryLease is not null)
                await memoryLease.DisposeAsync().ConfigureAwait(false);
        }

        async ValueTask DecodeChunkAsync(ReadOnlyMemory<byte> chunk, long rawSize, CancellationToken cancellation)
        {
            if (decoder is { IsComplete: true })
                return;

            if (decoder is null && preserved.IsEmpty)
            {
                int? prefixLength = range?.RawBytes;
                if (!TryReadKtx2Layout(chunk.Span, rawSize, out var layout))
                    throw new InvalidDataException("Unsupported KTX2 texture header.");
                firstMip = layout.SelectFirstMip(maxDimension);
                if (range is { } prefix && (rawSize != prefix.RawSize || firstMip != prefix.FirstMip
                    || (!input.BufferedPrefix.IsEmpty && prefix.RawBytes > input.BufferedPrefix.Length)))
                    throw new InvalidDataException("XUBC7 prefix metadata does not match its decoded header.");
                if (!layout.TryEstimateWorkingSet(prefixLength ?? rawSize, expectedSourceHash is null ? firstMip : 0, out long bytes))
                    throw new InvalidDataException("Unsupported KTX2 texture size.");

                memoryLease = await _memory.AcquireAsync(bytes, cancellation).ConfigureAwait(false);
                if (Xubc7TextureOutputPolicy.IsPreservedProfile(profile))
                {
                    preserved = input.BufferedPrefix;
                    if (preserved.IsEmpty)
                        preserved = rented = ArrayPool<byte>.Shared.Rent(prefixLength ?? checked((int)rawSize));
                }
                else
                    decoder = new Xubc7NativeModule.StreamingDecoder(checked((int)rawSize), firstMip, prefixLength);
            }

            if (!preserved.IsEmpty)
            {
                int expected = range?.RawBytes ?? checked((int)rawSize);
                if (chunk.Length > expected - written)
                    throw new InvalidDataException("Lossless KTX2 exceeded the authenticated payload length.");
                chunk.CopyTo(preserved[written..]);
                written += chunk.Length;
                return;
            }
            await using IAsyncDisposable lease = scheduler is null
                ? await _decodeLimiter.AcquireAsync(cancellation).ConfigureAwait(false)
                : await scheduler.AcquireAsync(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            await using var helper = decoder!.CanAssist ? _decodeLimiter.TryAcquireHelper() : null;
            if (decoder.Append(chunk.Span, assist: helper is not null, workspace: input.BufferedPrefix) is { } retainedOutputBytes)
                memoryLease!.ReduceTo(retainedOutputBytes);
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
        out int firstMip, out long workingSetBytes)
    {
        firstMip = 0;
        workingSetBytes = 0;
        if (!TryReadKtx2Layout(header, inputBytes, out var layout))
            return false;
        firstMip = layout.SelectFirstMip(maxDimension);
        return layout.TryEstimateWorkingSet(inputBytes, firstMip, out workingSetBytes);
    }

    private static bool TryReadKtx2Layout(ReadOnlySpan<byte> header, long inputBytes, out Ktx2Layout layout)
    {
        layout = default;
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

        layout = new((int)width, (int)height, (int)levels);
        return true;
    }

    private readonly record struct Ktx2Layout(int Width, int Height, int Levels)
    {
        public int SelectFirstMip(int maxDimension)
            => Xubc7TextureDecodePipeline.SelectFirstMip(Width, Height, Levels, maxDimension);

        public bool TryEstimateWorkingSet(long inputBytes, int firstMip, out long workingSetBytes)
        {
            workingSetBytes = 0;
            long outputBytes = 0;
            for (int mip = firstMip; mip < Levels; ++mip)
            {
                long mipWidth = Math.Max(1, Width >> mip);
                long mipHeight = Math.Max(1, Height >> mip);
                outputBytes += ((mipWidth + 3) / 4) * ((mipHeight + 3) / 4) * 16;
            }
            if (outputBytes > int.MaxValue)
                return false;

            workingSetBytes = TextureProcessingMemory.EstimateWorkingSetBytes(
                Math.Max(1, Width >> firstMip), Math.Max(1, Height >> firstMip), 1, inputBytes);
            return true;
        }
    }

    internal static int SelectFirstMip(int width, int height, int levels, int maxDimension)
    {
        var firstMip = TextureMipSelection.SelectFirstMip(width, height, levels, maxDimension);
        return firstMip == 0 || TextureCompressionCapabilities.SupportsBlockCompressedDimensions(
            Math.Max(1, width >> firstMip), Math.Max(1, height >> firstMip)) ? firstMip : 0;
    }

    private static unsafe Xubc7TextureDecodeResult TranscodeMappedFile(FileStream input, string outputTexPath, string profile, int firstMip)
    {
        using MemoryMappedFile mapping = MemoryMappedFile.CreateFromFile(
            input, mapName: null, capacity: 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using MemoryMappedViewAccessor view = mapping.CreateViewAccessor(0, input.Length, MemoryMappedFileAccess.Read);
        byte* data = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref data);
        try
        {
            ReadOnlySpan<byte> ktx2 = new(data + view.PointerOffset, checked((int)input.Length));
            return TranscodeToFile(ktx2, outputTexPath, profile, firstMip);
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static Xubc7TextureDecodeResult TranscodeToFile(ReadOnlySpan<byte> ktx2, string outputTexPath, string profile, int firstMip,
        int? fullSize = null, string? expectedSourceHash = null)
    {
        if (Xubc7TextureOutputPolicy.IsPreservedProfile(profile))
        {
            int archiveSize = fullSize ?? ktx2.Length;
            int inputSize = ktx2.Length;
            if (firstMip > 0 && expectedSourceHash is null && inputSize == archiveSize)
            {
                int entry = 80 + firstMip * 24;
                if (inputSize < entry + 24)
                    return Xubc7TextureDecodeResult.Failed("Invalid lossless KTX2 level index.");
                ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(ktx2[entry..]);
                ulong length = BinaryPrimitives.ReadUInt64LittleEndian(ktx2[(entry + 8)..]);
                if (offset > (ulong)inputSize || length > (ulong)inputSize - offset)
                    return Xubc7TextureDecodeResult.Failed("Invalid lossless KTX2 mip cutoff.");
                ktx2 = ktx2[..(int)(offset + length)];
            }

            return Xubc7NativeModule.TryWritePreservedTex(ktx2, archiveSize, firstMip, outputTexPath, expectedSourceHash, out var hash, out var failure)
                ? Xubc7TextureDecodeResult.Success(inputSize) with { OutputHash = hash }
                : Xubc7TextureDecodeResult.Failed(failure ?? "Native lossless XUBC7 decoding failed.");
        }
        if (!Xubc7NativeModule.TryTranscodeKtx2ToBc7(ktx2, firstMip, out var bc7, out var failureReason) || bc7 is null)
            return Xubc7TextureDecodeResult.Failed(failureReason ?? "native transcode failed");

        using (bc7)
            return Xubc7TextureDecodeResult.Success(ktx2.Length) with { OutputHash = TexFileHelper.SaveBc7(outputTexPath, bc7) };
    }
}

internal readonly record struct Xubc7TexturePrefix(long EncodedSize, int RawSize, int FirstMip,
    int EncodedBytes, int RawBytes, ReadOnlyMemory<byte> Blake3)
{
    internal Xubc7TexturePrefix(long encodedSize, int rawSize, Xubc7MipCutoffDto cutoff)
        : this(encodedSize, rawSize, cutoff.FirstMip, cutoff.EncodedBytes, cutoff.RawBytes, cutoff.PrefixBlake3.AsSpan().ToArray())
    {
    }
}

internal readonly struct Xubc7TextureInput
{
    internal Stream? EncodedStream { get; }
    internal IAscfStreamDecodeScheduler? Scheduler { get; }
    internal long? EncodedLength { get; }
    internal Xubc7TexturePrefix? Prefix { get; }
    internal string? PrefixPath { get; }
    internal Memory<byte> BufferedPrefix { get; }
    internal IAsyncDisposable? BufferOwner { get; }

    internal bool NeedsKtx2Staging(int maxDimension, string? expectedSourceHash)
        => Prefix is null && Scheduler is null && maxDimension != 0 && expectedSourceHash is null;

    internal Xubc7TextureInput(Stream stream, IAscfStreamDecodeScheduler? scheduler, long? encodedLength)
    {
        EncodedStream = stream;
        Scheduler = scheduler;
        EncodedLength = encodedLength;
    }

    internal Xubc7TextureInput(Stream stream, Xubc7TexturePrefix prefix)
    {
        EncodedStream = stream;
        Prefix = prefix;
    }

    internal Xubc7TextureInput(string prefixPath, Xubc7TexturePrefix prefix)
    {
        PrefixPath = prefixPath;
        Prefix = prefix;
    }

    internal Xubc7TextureInput(Memory<byte> bufferedPrefix, Xubc7TexturePrefix prefix, IAsyncDisposable? bufferOwner = null)
    {
        BufferedPrefix = bufferedPrefix;
        Prefix = prefix;
        BufferOwner = bufferOwner;
    }
}

public readonly record struct Xubc7TextureDecodeResult(bool Succeeded, int Ktx2Bytes, string? FailureReason)
{
    internal string? OutputHash { get; init; }

    public static Xubc7TextureDecodeResult Success(int ktx2Bytes)
        => new(true, ktx2Bytes, null);

    public static Xubc7TextureDecodeResult Failed(string failureReason)
        => new(false, 0, failureReason);
}
