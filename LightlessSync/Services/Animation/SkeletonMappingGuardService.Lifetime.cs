using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Animation;

internal sealed partial class SkeletonMappingGuardService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            ResolveHooks();
            await FrameworkThreadUtility.PrepareAndRunAsync(framework, TryPrepareSamplingCorrections, EnableHooks, cancellationToken)
                .ConfigureAwait(false);
            logger.LogInformation("Enabled animation and skeleton compatibility checks");
        }
        catch (Exception ex)
        {
            bool canceled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            await FrameworkThreadUtility.RunDuringShutdownAsync(framework, DisposeHooks).ConfigureAwait(false);
            if (canceled)
                throw;

            logger.LogWarning(ex, "Could not enable animation and skeleton compatibility checks");
        }
    }

    private List<SamplingCorrection>? TryPrepareSamplingCorrections(CancellationToken token)
    {
        try
        {
            return PrepareSamplingCorrections(token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSamplingFailure(ex);
            return null;
        }
    }

    private void EnableHooks(List<SamplingCorrection>? corrections)
    {
        try
        {
            if (corrections is not null)
                EnableSamplingCorrections(corrections);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSamplingFailure(ex);
        }

        _addAnimationControlHook!.Enable();
        _setupSkeletonMappingHook!.Enable();

        // setup may run as soon as the mapper is attached, so hook it first
        _setSkeletonMapperHook!.Enable();
    }

    private void LogSamplingFailure(Exception exception)
        => logger.LogWarning(exception, "Animation sampling corrections could not be enabled; retaining active reference bounds");

    public Task StopAsync(CancellationToken cancellationToken)
        => FrameworkThreadUtility.RunDuringShutdownAsync(framework, DisableHooks);

    public void Dispose()
        => FrameworkThreadUtility.RunDuringShutdown(framework, DisposeHooks);
}
