using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.PairProcessing;

/// <summary>Limits how many pairs may prepare assets or apply data at once.</summary>
public sealed class PairProcessingLimiter : DisposableMediatorSubscriberBase
{
    private readonly LightlessConfigService _configService;
    private readonly PairProcessingPermitQueue _queue;

    public PairProcessingLimiter(
        ILogger<PairProcessingLimiter> logger,
        LightlessMediator mediator,
        LightlessConfigService configService)
        : base(logger, mediator)
    {
        _configService = configService;
        var laneLimit = GetLaneLimit();
        _queue = new PairProcessingPermitQueue(
            laneLimit,
            GetCombinedLimit(laneLimit),
            configService.Current.EnablePairProcessingLimiter);

        Mediator.Subscribe<PairProcessingLimitChangedMessage>(this, _ => UpdateLimits());
    }

    internal ValueTask<IPairProcessingLease> AcquirePreparationAsync(int missingFiles, CancellationToken token)
        => _queue.AcquireAsync(PairProcessingWorkKind.Download, token,
            shortDownload: missingFiles <= TransferConcurrencyLimits.GetDownloadDispatchWindow(_configService.Current.ParallelDownloads));

    internal ValueTask<IPairProcessingLease> AcquireApplicationAsync(CancellationToken token)
        => _queue.AcquireAsync(PairProcessingWorkKind.Application, token);

    public PairProcessingLimiterSnapshot GetSnapshot()
        => _queue.GetSnapshot();

    private void UpdateLimits()
    {
        var enabled = _configService.Current.EnablePairProcessingLimiter;
        var laneLimit = GetLaneLimit();
        var combinedLimit = GetCombinedLimit(laneLimit);
        _queue.Configure(laneLimit, laneLimit, combinedLimit, enabled);
        Logger.LogDebug(
            "Pair processing limits updated: enabled={enabled}, downloads={downloads}, applications={applications}, combined={combined}",
            enabled,
            laneLimit,
            laneLimit,
            combinedLimit);
    }

    private int GetLaneLimit()
        => TransferConcurrencyLimits.ClampConcurrentPairApplications(
            _configService.Current.MaxConcurrentPairApplications);

    internal static int GetCombinedLimit(int laneLimit)
        => laneLimit + 1;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _queue.Dispose();

        base.Dispose(disposing);
    }
}
