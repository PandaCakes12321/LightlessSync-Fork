using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class DownloadDecodeLimiter : IDisposable
{
    private readonly LightlessConfigService _configService;
    private readonly AdjustableConcurrencyLimiter _limiter;
    private readonly AdjustableConcurrencyLimiter _contexts;

    public DownloadDecodeLimiter(
        ILogger<DownloadDecodeLimiter> logger,
        LightlessConfigService configService)
    {
        _configService = configService;
        _limiter = new AdjustableConcurrencyLimiter(
            logger,
            "DownloadDecompression",
            GetConfiguredLimit(),
            TransferConcurrencyLimits.MaxDownloadDecompressionConcurrency);
        _contexts = new AdjustableConcurrencyLimiter(
            logger,
            "DownloadDecodeContexts",
            GetContextLimit(),
            TransferConcurrencyLimits.MaxParallelDownloads + TransferConcurrencyLimits.MaxDownloadDecompressionConcurrency);
        _configService.ConfigSave += HandleConfigSave;
    }

    public int CurrentLimit => _limiter.CurrentLimit;

    internal ConcurrencyLimiterSnapshot GetSnapshot() => _limiter.GetSnapshot();
    internal ConcurrencyLimiterSnapshot GetContextSnapshot() => _contexts.GetSnapshot();

    public void ResetMetrics()
    {
        _limiter.ResetMetrics();
        _contexts.ResetMetrics();
    }

    internal ValueTask<IAsyncDisposable> AcquireContextAsync(CancellationToken token)
        => AcquireAsync(_contexts, "download.decode_context_wait", token);

    internal IAsyncDisposable? TryAcquireHelper()
        => _limiter.TryAcquireUnqueued();

    public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken token)
        => AcquireAsync(_limiter, "download.decode_limiter_wait", token);

    private static ValueTask<IAsyncDisposable> AcquireAsync(AdjustableConcurrencyLimiter limiter, string bucket, CancellationToken token)
    {
        var profile = OperationTimingProfile.Current;
        if (profile is null)
            return limiter.AcquireAsync(token);

        var startedAt = OperationTimingProfile.GetTimestamp();
        var acquisition = limiter.AcquireAsync(token);
        return acquisition.IsCompleted ? acquisition : MeasureWaitAsync(acquisition, profile, bucket, startedAt);
    }

    private static async ValueTask<IAsyncDisposable> MeasureWaitAsync(ValueTask<IAsyncDisposable> acquisition,
        OperationTimingProfile profile, string bucket, long startedAt)
    {
        try
        {
            return await acquisition.ConfigureAwait(false);
        }
        finally
        {
            profile.RecordElapsed(bucket, startedAt);
        }
    }

    public void Dispose()
    {
        _configService.ConfigSave -= HandleConfigSave;
        _limiter.Dispose();
        _contexts.Dispose();
    }

    private int GetConfiguredLimit()
        => TransferConcurrencyLimits.ClampDownloadDecompressionConcurrency(
            _configService.Current.DownloadDecompressionConcurrency);

    private void HandleConfigSave(object? sender, EventArgs e)
    {
        _limiter.UpdateLimit(GetConfiguredLimit());
        _contexts.UpdateLimit(GetContextLimit());
    }

    private int GetContextLimit()
        => TransferConcurrencyLimits.ClampParallelDownloads(_configService.Current.ParallelDownloads) + GetConfiguredLimit();
}
