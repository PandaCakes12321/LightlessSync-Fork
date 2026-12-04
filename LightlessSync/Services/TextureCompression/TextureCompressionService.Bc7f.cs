using Microsoft.Extensions.Logging;
using OtterTex;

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
