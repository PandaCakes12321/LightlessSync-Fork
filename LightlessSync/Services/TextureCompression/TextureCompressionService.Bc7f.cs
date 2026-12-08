using Microsoft.Extensions.Logging;
using OtterTex;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    private sealed class Bc7FEncoder
    {
        private readonly ILogger _logger;
        private readonly Bc7FEncodeScheduler _scheduler;
        private int _availabilityLogged;

        public Bc7FEncoder(ILogger logger, Bc7FEncodeScheduler scheduler)
        {
            _logger = logger;
            _scheduler = scheduler;
        }

        private TextureNativeLibrary<Bc7FNativeModule.Bc7FNativeBindings>.Lease? TryAcquireEncoder()
        {
            var encoder = Bc7FNativeModule.TryAcquireEncoder(out var failureReason);
            if (encoder is null && failureReason is { Length: > 0 } && Interlocked.Exchange(ref _availabilityLogged, 1) == 0)
                _logger.LogDebug("bc7f CPU BC7 backend unavailable: {Reason}", failureReason);
            return encoder;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S6640", Justification = "The encoder uses one reusable native buffer for the largest input and output mips.")]
        public unsafe bool TryWriteAuthoredMips(Stream input, in TexFileHelper.TexLayout layout,
            TextureDirectColorLayout sourceLayout, string outputPath, CancellationToken token, ref TextureTelemetryData telemetry)
        {
            using var encoder = TryAcquireEncoder();
            if (encoder is null)
                return false;

            var meta = layout.Meta;
            TextureProcessingTelemetry.SetDimensions(ref telemetry, meta.Width, meta.Height,
                meta.Width, meta.Height, meta.MipLevels, DXGIFormat.BC7UNorm);
            int rawCapacity = layout.GetMipSize(0);
            int bc7Capacity = TexFileHelper.GetBc7MipLayout(meta.Width, meta.Height, 0).Size;
            byte* buffer = (byte*)NativeMemory.Alloc(checked((nuint)rawCapacity + (nuint)bc7Capacity));
            try
            {
                using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                TexFileHelper.WriteBc7Header(output, meta);
                input.Position = layout.GetMipOffset(0);
                for (int mip = 0; mip < meta.MipLevels; mip++)
                {
                    token.ThrowIfCancellationRequested();
                    var (width, height, pitch, bc7Bytes) = TexFileHelper.GetBc7MipLayout(meta.Width, meta.Height, mip);
                    long started = TextureProcessingTelemetry.BeginStage();
                    input.ReadExactly(new Span<byte>(buffer, layout.GetMipSize(mip)));
                    TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Load, started);

                    started = TextureProcessingTelemetry.BeginStage();
                    var work = new Bc7FEncodeScheduler.Mip((uint)width, (uint)height, (nint)buffer, (uint)width * 4, sourceLayout,
                        (nint)(buffer + rawCapacity), (uint)pitch, (uint)bc7Bytes);
                    if (!_scheduler.Encode(encoder.Bindings, work, mip == 0, token))
                        throw new InvalidOperationException("bc7f could not encode the BC7 texture.");
                    TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Compress, started);

                    started = TextureProcessingTelemetry.BeginStage();
                    output.Write(new ReadOnlySpan<byte>(buffer + rawCapacity, bc7Bytes));
                    TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Save, started);
                }

                token.ThrowIfCancellationRequested();
                return true;
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }

        public ScratchImage? TryEncode(
            ScratchImage input, CancellationToken token, ref TextureTelemetryData telemetry,
            (int Count, FilterFlags Filter)? mipChain = null)
        {
            bool generateMips = mipChain.HasValue;
            long compressStart = generateMips ? 0 : TextureProcessingTelemetry.BeginStage();
            token.ThrowIfCancellationRequested();
            TexMeta meta = input.Meta;
            int mipLevels = mipChain?.Count ?? meta.MipLevels;
            if ((generateMips && (mipLevels <= 1 || mipLevels == meta.MipLevels))
                || !TextureCompressionCapabilities.IsSingleTexture2D(meta)
                || !TextureDirectColorHelper.TryGetDirect32BitLayout(meta.Format, out var sourceLayout))
                return null;

            using var encoder = TryAcquireEncoder();
            if (encoder is null)
                return null;
            var nativeBindings = encoder.Bindings;

            var outputMeta = meta;
            outputMeta.Format = DXGIFormat.BC7UNorm;
            outputMeta.MipLevels = mipLevels;

            ScratchImage? output = ScratchImage.Initialize(outputMeta);
            ScratchImage? generatedMip = null;
            long mipGenerationTicks = 0;
            long compressionTicks = 0;
            try
            {
                for (var mip = 0; mip < mipLevels; mip++)
                {
                    token.ThrowIfCancellationRequested();

                    var source = generatedMip ?? input;
                    var sourceImage = source.GetImage(generateMips ? 0 : mip, 0, 0);
                    var destinationImage = output.GetImage(mip, 0, 0);
                    long startedAt = generateMips ? TextureProcessingTelemetry.BeginStage() : 0;
                    var work = new Bc7FEncodeScheduler.Mip((uint)sourceImage.Width, (uint)sourceImage.Height,
                        sourceImage.Pixels, (uint)sourceImage.RowPitch, sourceLayout,
                        destinationImage.Pixels, (uint)destinationImage.RowPitch, (uint)destinationImage.SlicePitch);
                    if (!_scheduler.Encode(nativeBindings, work, mip == 0, token))
                        return null;

                    if (mipChain is not { } requested)
                        continue;

                    compressionTicks += TextureProcessingTelemetry.GetElapsedTicks(startedAt);
                    if (mip + 1 == mipLevels)
                        break;
                    startedAt = TextureProcessingTelemetry.BeginStage();
                    var nextMip = source.Resize(
                        Math.Max(1, sourceImage.Width / 2),
                        Math.Max(1, sourceImage.Height / 2),
                        requested.Filter);
                    mipGenerationTicks += TextureProcessingTelemetry.GetElapsedTicks(startedAt);
                    generatedMip?.Dispose();
                    generatedMip = nextMip;
                }

                TextureProcessingTelemetry.AddTicks(ref telemetry, TextureTelemetryStage.MipGeneration, mipGenerationTicks);
                TextureProcessingTelemetry.AddTicks(ref telemetry, TextureTelemetryStage.Compress,
                    generateMips ? compressionTicks : TextureProcessingTelemetry.GetElapsedTicks(compressStart));
                var result = output;
                output = null;
                return result;
            }
            finally
            {
                generatedMip?.Dispose();
                output?.Dispose();
            }
        }

    }
}
