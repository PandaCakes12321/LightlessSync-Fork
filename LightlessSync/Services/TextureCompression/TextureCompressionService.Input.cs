using OtterTex;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    private ScratchImage? ConvertCompressionInput(
        ScratchImage source,
        ref TextureTelemetryData telemetry,
        int? restoredMipLevels,
        CancellationToken token)
    {
        if (TextureDirectColorHelper.IsDirect32BitFormat(source.Meta.Format))
        {
            return null;
        }

        ScratchImage? restoredChain = null;
        ScratchImage? converted = null;
        try
        {
            if (restoredMipLevels is > 1)
            {
                var mipStart = TextureProcessingTelemetry.BeginStage();
                restoredChain = CreateCompressionMipChain(source, restoredMipLevels.Value,
                    forceNonWic: true, token);
                TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.MipGeneration, mipStart);
            }

            token.ThrowIfCancellationRequested();
            var convertStart = TextureProcessingTelemetry.BeginStage();
            converted = TextureDirectColorHelper.ConvertToRgba(restoredChain ?? source, token);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Convert, convertStart);
            token.ThrowIfCancellationRequested();
            return converted;
        }
        catch
        {
            converted?.Dispose();
            throw;
        }
        finally
        {
            restoredChain?.Dispose();
        }
    }
}
