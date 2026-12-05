using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace LightlessSync.Interop.Ipc.Penumbra;

public sealed class PenumbraTexture(
    ILogger logger,
    IpcServiceBase owner,
    IDalamudPluginInterface pluginInterface,
    DalamudUtilService dalamudUtil,
    LightlessMediator mediator,
    PenumbraRedraw redrawFeature) : PenumbraBase(owner, dalamudUtil)
{
    private readonly ConvertTextureFile _convertTextureFile = new(pluginInterface);

    public async Task ConvertTextureFilesAsync(ILogger logger, IReadOnlyList<TextureConversionJob> jobs,
        IProgress<TextureConversionProgress>? progress, bool requestRedraw, CancellationToken token)
    {
        if (!IsAvailable || jobs.Count == 0)
        {
            return;
        }

        mediator.Publish(new HaltScanMessage(nameof(ConvertTextureFilesAsync)));

        var totalJobs = jobs.Count;
        var completedJobs = 0;

        try
        {
            foreach (var job in jobs)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                progress?.Report(new TextureConversionProgress(completedJobs, totalJobs, job));
                await ConvertSingleJobAsync(logger, job, token).ConfigureAwait(false);
                completedJobs++;
            }
        }
        finally
        {
            mediator.Publish(new ResumeScanMessage(nameof(ConvertTextureFilesAsync)));
        }

        if (requestRedraw && completedJobs > 0 && !token.IsCancellationRequested)
        {
            await DalamudUtil.RunOnFrameworkThread(() =>
            {
                var player = DalamudUtil.GetPlayerPtr();
                if (player == nint.Zero)
                {
                    return;
                }

                if (!IpcTargetResolver.TryGetGameObjectIndex(DalamudUtil, player, out var objectIndex))
                {
                    return;
                }

                redrawFeature.TryRequestImmediateRedraw(objectIndex, RedrawType.Redraw);
            }).ConfigureAwait(false);
        }
    }

    public async Task ConvertTextureFileDirectAsync(TextureConversionJob job, CancellationToken token)
    {
        if (!IsAvailable)
        {
            return;
        }

        await ConvertSingleJobAsync(logger, job, token).ConfigureAwait(false);
    }

    private async Task ConvertSingleJobAsync(ILogger logger, TextureConversionJob job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        logger.LogDebug("Converting texture {Input} -> {Output} ({Target})", job.InputFile, job.OutputFile, job.TargetType);
        var convertTask = _convertTextureFile.Invoke(job.InputFile, job.OutputFile, job.TargetType, job.IncludeMipMaps);
        await convertTask.ConfigureAwait(false);

        if (job.DuplicateTargets is not { Count: > 0 })
        {
            return;
        }

        foreach (var duplicate in job.DuplicateTargets)
        {
            try
            {
                logger.LogInformation("Synchronizing duplicate {Duplicate}", duplicate);
                File.Copy(job.OutputFile, duplicate, overwrite: true);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to copy duplicate {Duplicate}", duplicate);
            }
        }
    }
}
