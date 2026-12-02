using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Waits up to a timeout for the same player object to become ready for apply.</summary>
internal readonly record struct PairActorReadyWaitRequest(
    GameObjectHandler Handler,
    int TotalTimeoutMs,
    int DrawTimeoutMs,
    TimeSpan PollInterval,
    bool WaitWhileZoning);

internal static class PairActorReadyWait
{
    public static async Task<bool> WaitAsync(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        ActorDrawReadinessService actorDrawReadiness,
        PairActorReadyWaitRequest request,
        CancellationToken token)
    {
        var timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
        var profile = OperationTimingProfile.Current;
        while (!token.IsCancellationRequested)
        {
            if (request.WaitWhileZoning && dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                profile?.Increment("draw.zoning_wait");
                timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
                await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
                continue;
            }

            var expectedAddress = request.Handler.Address;
            if (expectedAddress == nint.Zero)
            {
                profile?.Increment("draw.zero_address");
                if (Environment.TickCount64 >= timeoutAt)
                    break;

                await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
                continue;
            }

            var drawStepTimeoutMs = Math.Min(Math.Min(request.DrawTimeoutMs, 1000), GetRemainingMs(timeoutAt));
            var drawCompleted = await actorDrawReadiness
                .WaitUntilNotDrawingAsync(
                    logger,
                    request.Handler,
                    ActorDrawReadinessService.ActorDrawWaitOptions.TargetOnly(drawStepTimeoutMs, GetPollIntervalMs(request.PollInterval)),
                    token)
                .ConfigureAwait(false);

            var currentAddress = request.Handler.Address;
            if (drawCompleted && currentAddress == expectedAddress)
            {
                if (request.Handler.Address == currentAddress)
                {
                    return true;
                }
                currentAddress = request.Handler.Address;
            }

            if (currentAddress != nint.Zero && currentAddress != expectedAddress)
            {
                profile?.Increment("draw.address_change");
                timeoutAt = Environment.TickCount64 + Math.Max(1, request.TotalTimeoutMs);
                continue;
            }

            if (Environment.TickCount64 >= timeoutAt)
                break;

            await Task.Delay(request.PollInterval, token).ConfigureAwait(false);
        }

        if (!token.IsCancellationRequested && logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Timed out waiting for player readiness on {handler} (address=0x{address:X})",
                request.Handler, (long)request.Handler.Address);
        return false;
    }

    private static int GetPollIntervalMs(TimeSpan pollInterval)
        => Math.Max(1, (int)Math.Round(pollInterval.TotalMilliseconds));

    private static int GetRemainingMs(long timeoutAt)
        => (int)Math.Max(1, timeoutAt - Environment.TickCount64);
}
