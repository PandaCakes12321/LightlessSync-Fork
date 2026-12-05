using LightlessSync.API.Data.Enum;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

public sealed record PairApplyStageMetricInfo(
    string Stage,
    long TotalDurationMs);

public sealed record PairApplyMetricsInfo(
    long DispatchCount,
    long DropCount,
    long CancelCount,
    string? LastDropReason,
    string? LastCancelReason,
    IReadOnlyList<PairApplyStageMetricInfo> StageDurations)
{
    public static PairApplyMetricsInfo Empty { get; } = new(0, 0, 0, null, null, []);

    public bool HasData =>
        DispatchCount != 0 || DropCount != 0 || CancelCount != 0 || StageDurations.Count != 0;
}

internal enum PairApplyMetricStage
{
    Download = 0,
    Penumbra = 1,
    Customization = 2,
    Commit = 3,
    Redraw = 4,
}

/// <summary>Tracks aggregate apply timings and cancel or drop reasons.</summary>
internal sealed class PairApplyMetricsTracker(
    ILogger logger,
    string logIdentifier,
    LightlessConfigService configService)
{
    private long _dispatchCount;
    private long _dropCount;
    private long _cancelCount;
    private string? _lastDropReason;
    private string? _lastCancelReason;
    private long _downloadDurationMs;
    private long _penumbraDurationMs;
    private long _customizationDurationMs;
    private long _commitDurationMs;
    private long _redrawDurationMs;

    public void RecordDispatchStart(Guid applicationId, PairChangeType changes, bool forceReplay)
    {
        Interlocked.Increment(ref _dispatchCount);
        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("[{applicationId}] Dispatch start for {handler} (changes={changes}, forceReplay={forceReplay})",
                applicationId, logIdentifier, changes, forceReplay);
    }

    public void RecordDrop(string reason, Guid applicationId)
    {
        Interlocked.Increment(ref _dropCount);
        Interlocked.Exchange(ref _lastDropReason, reason);
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("[{applicationId}] Dispatch drop for {handler}: {reason}", applicationId, logIdentifier, reason);
    }

    public void RecordCancellation(string reason, Guid applicationId)
    {
        Interlocked.Increment(ref _cancelCount);
        Interlocked.Exchange(ref _lastCancelReason, reason);
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("[{applicationId}] Dispatch canceled for {handler}: {reason}", applicationId, logIdentifier, reason);
    }

    public PairApplyMetricScope BeginStage(PairApplyMetricStage stage)
    {
        return configService.Current.LogPerformance ? new PairApplyMetricScope(this, stage) : default;
    }

    public PairApplyProfileScope BeginProfile(Guid applicationId)
    {
        return configService.Current.LogPerformance
            ? new PairApplyProfileScope(this, new OperationTimingProfile("pair apply", applicationId))
            : default;
    }

    public PairApplyMetricsInfo GetSnapshot()
    {
        return new PairApplyMetricsInfo(Interlocked.Read(ref _dispatchCount), Interlocked.Read(ref _dropCount),
            Interlocked.Read(ref _cancelCount), string.IsNullOrWhiteSpace(_lastDropReason) ? null : _lastDropReason,
            string.IsNullOrWhiteSpace(_lastCancelReason) ? null : _lastCancelReason, CreateStageSnapshot());
    }

    private void RecordStageDuration(PairApplyMetricStage stage, long elapsedMs)
    {
        switch (stage)
        {
            case PairApplyMetricStage.Download:
                Interlocked.Add(ref _downloadDurationMs, elapsedMs);
                break;
            case PairApplyMetricStage.Penumbra:
                Interlocked.Add(ref _penumbraDurationMs, elapsedMs);
                break;
            case PairApplyMetricStage.Customization:
                Interlocked.Add(ref _customizationDurationMs, elapsedMs);
                break;
            case PairApplyMetricStage.Commit:
                Interlocked.Add(ref _commitDurationMs, elapsedMs);
                break;
            case PairApplyMetricStage.Redraw:
                Interlocked.Add(ref _redrawDurationMs, elapsedMs);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(stage), stage, null);
        }

        if (OperationTimingProfile.Current is { } profile)
        {
            var label = GetStageLabel(stage);
            profile.RecordMilliseconds($"stage.{label}", elapsedMs);
            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("[{applicationId}] Dispatch stage complete for {handler}: stage={stage}, elapsedMs={elapsed}",
                    profile.OperationId, logIdentifier, label, elapsedMs);
        }
    }

    private void LogProfile(OperationTimingProfile profile)
    {
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("[{applicationId}] Pair apply profile for {handler}: total={totalMs:0.###}ms {summary}",
                profile.OperationId, logIdentifier, profile.ElapsedMs, profile.FormatSummary());
    }

    private PairApplyStageMetricInfo[] CreateStageSnapshot()
    {
        var stages = new List<PairApplyStageMetricInfo>(5);
        AddStage(stages, PairApplyMetricStage.Download, Interlocked.Read(ref _downloadDurationMs));
        AddStage(stages, PairApplyMetricStage.Penumbra, Interlocked.Read(ref _penumbraDurationMs));
        AddStage(stages, PairApplyMetricStage.Customization, Interlocked.Read(ref _customizationDurationMs));
        AddStage(stages, PairApplyMetricStage.Commit, Interlocked.Read(ref _commitDurationMs));
        AddStage(stages, PairApplyMetricStage.Redraw, Interlocked.Read(ref _redrawDurationMs));
        return [.. stages];
    }

    private static void AddStage(List<PairApplyStageMetricInfo> stages, PairApplyMetricStage stage, long totalDurationMs)
    {
        if (totalDurationMs > 0)
        {
            stages.Add(new PairApplyStageMetricInfo(GetStageLabel(stage), totalDurationMs));
        }
    }

    private static string GetStageLabel(PairApplyMetricStage stage)
    {
        return stage switch
        {
            PairApplyMetricStage.Download => "download",
            PairApplyMetricStage.Penumbra => "penumbra",
            PairApplyMetricStage.Customization => "customization",
            PairApplyMetricStage.Commit => "commit",
            PairApplyMetricStage.Redraw => "redraw",
            _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, null)
        };
    }

    internal readonly struct PairApplyMetricScope : IDisposable
    {
        private readonly PairApplyMetricsTracker? _owner;
        private readonly PairApplyMetricStage _stage;
        private readonly ValueStopwatch _stopwatch;

        public PairApplyMetricScope(PairApplyMetricsTracker owner, PairApplyMetricStage stage)
        {
            _owner = owner;
            _stage = stage;
            _stopwatch = OperationTimingProfile.StartStopwatch();
        }

        public void Dispose()
        {
            _owner?.RecordStageDuration(_stage, _stopwatch.ElapsedMilliseconds);
        }
    }

    internal readonly struct PairApplyProfileScope : IDisposable
    {
        private readonly PairApplyMetricsTracker? _owner;
        private readonly OperationTimingProfile? _profile;
        private readonly IDisposable? _activation;

        public PairApplyProfileScope(PairApplyMetricsTracker owner, OperationTimingProfile profile)
        {
            _owner = owner;
            _profile = profile;
            _activation = OperationTimingProfile.Activate(profile);
        }

        public void Dispose()
        {
            _activation?.Dispose();
            if (_owner is not null && _profile is not null)
            {
                _owner.LogProfile(_profile);
            }
        }
    }
}
