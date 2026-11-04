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
            await FrameworkThreadUtility.RunAsync(framework, () =>
            {
                try
                {
                    EnableSamplingCorrections(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Animation sampling corrections could not be enabled; retaining active reference bounds");
                }

                _addAnimationControlHook!.Enable();
                _setupSkeletonMappingHook!.Enable();

                // setup may run as soon as the mapper is attached, so hook it first
                _setSkeletonMapperHook!.Enable();
            }, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Enabled animation and skeleton compatibility checks");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FrameworkThreadUtility.RunDuringShutdownAsync(framework, DisposeHooks).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await FrameworkThreadUtility.RunDuringShutdownAsync(framework, DisposeHooks).ConfigureAwait(false);
            logger.LogWarning(ex, "Could not enable animation and skeleton compatibility checks");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => FrameworkThreadUtility.RunDuringShutdownAsync(framework, DisableHooks);

    public void Dispose()
        => FrameworkThreadUtility.RunDuringShutdown(framework, DisposeHooks);
}
