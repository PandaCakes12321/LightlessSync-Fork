using LightlessSync.WebAPI.Routing;
using Microsoft.AspNetCore.SignalR.Client;

namespace LightlessSync.WebAPI.SignalR.Utils;

public sealed class HubRetryPolicy(Action<AuthFailure> recoverAuthentication, Action connectionUnavailable,
    bool reselectFailedGateway = false) : IRetryPolicy
{
    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        var failure = AuthFailureClassifier.FromException(
            retryContext.RetryReason, context: AuthFailureContext.SignalRTransport);
        recoverAuthentication(failure);
        if (failure.IsTerminal || failure.ShouldInvalidateOAuthSession)
            return null;

        if (reselectFailedGateway && retryContext.PreviousRetryCount > 0 && failure.RetryAfter is null
            && GatewayRouteService.IsRouteFailure(retryContext.RetryReason))
            return null;

        if (retryContext.PreviousRetryCount == 3)
        {
            connectionUnavailable();
            return null;
        }
        if (retryContext.PreviousRetryCount > 3)
            return null;

        return GetRetryDelay(failure.RetryAfter ?? TimeSpan.FromSeconds(retryContext.PreviousRetryCount switch
        {
            0 => 3,
            1 => 5,
            _ => 10,
        }));
    }

    internal static TimeSpan GetRetryDelay(TimeSpan? retryAfter = null)
    {
        return (retryAfter ?? TimeSpan.FromSeconds(5)) + TimeSpan.FromSeconds(Random.Shared.NextDouble() * 15);
    }
}
