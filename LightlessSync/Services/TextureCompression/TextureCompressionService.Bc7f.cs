using Microsoft.Extensions.Logging;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    private readonly record struct Bc7StreamingEncodeResult(
        ScratchImage Image,
        long MipGenerationTicks,
        long CompressionTicks);

    private ScratchImage? TryEncodeBc7MipChainWithBc7f(
        ScratchImage input,
        int mipLevels,
        FilterFlags mipFilter,
        CancellationToken token,
        ref TextureTelemetryData telemetry)
    {
        if (!_bc7fEncoder.IsAvailable)
        {
            return null;
        }

        var result = _bc7fEncoder.TryEncodeMipChain(input, mipLevels, mipFilter, token);
        if (result is null)
        {
            return null;
        }

        TextureProcessingTelemetry.AddTicks(
            ref telemetry,
            TextureTelemetryStage.MipGeneration,
            result.Value.MipGenerationTicks);
        TextureProcessingTelemetry.AddTicks(
            ref telemetry,
            TextureTelemetryStage.Compress,
            result.Value.CompressionTicks);
        return result.Value.Image;
    }

    private ScratchImage? TryEncodeBc7WithBc7f(
        ScratchImage input,
        CancellationToken token,
        ref TextureTelemetryData telemetry)
    {
        if (!_bc7fEncoder.IsAvailable)
        {
            return null;
        }

        var compressStart = TextureProcessingTelemetry.BeginStage();
        var compressed = _bc7fEncoder.TryEncode(input, token);
        if (compressed is null)
        {
            return null;
        }

        TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Compress, compressStart);
        return compressed;
    }

    private enum Bc7fSourceLayout
    {
        Rgba32 = 0,
        Bgra32 = 1,
        Bgrx32 = 2,
    }

    private static bool TryGetBc7fSourceLayout(DXGIFormat format, out Bc7fSourceLayout layout)
    {
        layout = format switch
        {
            DXGIFormat.R8G8B8A8UNorm => Bc7fSourceLayout.Rgba32,
            DXGIFormat.B8G8R8A8UNorm => Bc7fSourceLayout.Bgra32,
            DXGIFormat.B8G8R8X8UNorm => Bc7fSourceLayout.Bgrx32,
            _ => default,
        };

        return format is DXGIFormat.R8G8B8A8UNorm
            or DXGIFormat.B8G8R8A8UNorm
            or DXGIFormat.B8G8R8X8UNorm;
    }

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

        public bool IsAvailable
        {
            get
            {
                var isAvailable = Bc7FNativeModule.TryGetBindings(out _, out var failureReason);
                if (!isAvailable && failureReason is { Length: > 0 }
                    && Interlocked.Exchange(ref _availabilityLogged, 1) == 0)
                {
                    _logger.LogDebug("bc7f CPU BC7 backend unavailable: {Reason}", failureReason);
                }

                return isAvailable;
            }
        }

        public ScratchImage? TryEncode(ScratchImage input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (!Bc7FNativeModule.TryGetBindings(out var nativeBindings, out _))
            {
                return null;
            }

            if (!TryGetBc7fSourceLayout(input.Meta.Format, out var sourceLayout))
            {
                return null;
            }

            var meta = input.Meta;
            if (!IsOrdinaryTexture2D(meta))
            {
                return null;
            }

            var outputMeta = meta;
            outputMeta.Format = DXGIFormat.BC7UNorm;

            var output = ScratchImage.Initialize(outputMeta);
            try
            {
                for (var mip = 0; mip < meta.MipLevels; mip++)
                {
                    token.ThrowIfCancellationRequested();

                    var sourceImage = input.GetImage(mip, 0, 0);
                    var destinationImage = output.GetImage(mip, 0, 0);
                    if (!EncodeMip(nativeBindings, sourceLayout, sourceImage, destinationImage, mip == 0, token))
                    {
                        output.Dispose();
                        return null;
                    }
                }

                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        public Bc7StreamingEncodeResult? TryEncodeMipChain(
            ScratchImage input,
            int mipLevels,
            FilterFlags mipFilter,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (input.Meta.MipLevels == mipLevels
                || mipLevels <= 1
                || !Bc7FNativeModule.TryGetBindings(out var nativeBindings, out _)
                || !TryGetBc7fSourceLayout(input.Meta.Format, out var sourceLayout)
                || !IsOrdinaryTexture2D(input.Meta))
            {
                return null;
            }

            var outputMeta = input.Meta;
            outputMeta.Format = DXGIFormat.BC7UNorm;
            outputMeta.MipLevels = mipLevels;

            var output = ScratchImage.Initialize(outputMeta);
            ScratchImage? generatedMip = null;
            long mipGenerationTicks = 0;
            long compressionTicks = 0;
            try
            {
                for (var mip = 0; mip < mipLevels; mip++)
                {
                    token.ThrowIfCancellationRequested();

                    var sourceImage = (generatedMip ?? input).GetImage(0, 0, 0);
                    var destinationImage = output.GetImage(mip, 0, 0);
                    var startedAt = TextureProcessingTelemetry.BeginStage();
                    var encoded = EncodeMip(nativeBindings, sourceLayout, sourceImage, destinationImage, mip == 0, token);
                    compressionTicks += TextureProcessingTelemetry.GetElapsedTicks(startedAt);
                    if (!encoded)
                    {
                        output.Dispose();
                        return null;
                    }

                    if (mip + 1 == mipLevels)
                    {
                        break;
                    }

                    startedAt = TextureProcessingTelemetry.BeginStage();
                    var nextMip = (generatedMip ?? input).Resize(
                        Math.Max(1, sourceImage.Width / 2),
                        Math.Max(1, sourceImage.Height / 2),
                        mipFilter);
                    mipGenerationTicks += TextureProcessingTelemetry.GetElapsedTicks(startedAt);
                    generatedMip?.Dispose();
                    generatedMip = nextMip;
                }

                return new Bc7StreamingEncodeResult(output, mipGenerationTicks, compressionTicks);
            }
            catch
            {
                output.Dispose();
                throw;
            }
            finally
            {
                generatedMip?.Dispose();
            }
        }

        private static bool IsOrdinaryTexture2D(TexMeta meta)
            => meta.Dimension == TexDimension.Tex2D
                && !meta.IsCubeMap
                && meta.ArraySize == 1
                && meta.Depth <= 1;

        private bool EncodeMip(
            Bc7FNativeModule.Bc7FNativeBindings nativeBindings,
            Bc7fSourceLayout sourceLayout,
            Image source,
            Image destination,
            bool firstMip,
            CancellationToken token)
            => _scheduler.Encode(nativeBindings, new Bc7FEncodeScheduler.Mip(
                (uint)source.Width, (uint)source.Height, source.Pixels, (uint)source.RowPitch, (int)sourceLayout,
                destination.Pixels, (uint)destination.RowPitch, (uint)destination.SlicePitch), firstMip, token);
    }
}
