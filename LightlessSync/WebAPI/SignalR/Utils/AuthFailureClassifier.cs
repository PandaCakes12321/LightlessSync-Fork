using System.Net;

using LightlessSync.WebAPI.Routing;

namespace LightlessSync.WebAPI.SignalR.Utils;

public enum AuthFailureContext
{
    AuthenticationEndpoint,
    OAuthMaintenanceEndpoint,
    SignalRTransport
}

public enum AuthFailureKind
{
    /// <summary>Success</summary>
    None,
    /// <summary>5xx, network/transport error, unknown status. Plugin should retry.</summary>
    Transient,

    /// <summary>The authentication endpoint rejected the credentials; sign in again.</summary>
    Invalidate,

    /// <summary>A request that will not recover by retrying, such as a ban response.</summary>
    Reject,
}

public sealed record AuthFailure(AuthFailureKind Kind, HttpStatusCode? Status, string? Reason)
{
    public TimeSpan? RetryAfter { get; init; }
    public bool ShouldInvalidateOAuthSession => Kind == AuthFailureKind.Invalidate;
    public bool IsTerminal => Kind == AuthFailureKind.Reject;
}

/// <summary>
/// Single home for auth failure classification. Callers can map the kind to
/// their own action, depending on what they're doing at the time, but the underlying
/// decision point is here.
/// </summary>
public static class AuthFailureClassifier
{
    private const string LegacyDuplicateSessionResponse =
        "Already logged in to this Lightless account. Reconnect in 60 seconds. If you keep seeing this issue, restart your game.";

    public static AuthFailure FromException(Exception? ex, string? bodyHint = null,
        AuthFailureContext context = AuthFailureContext.AuthenticationEndpoint)
    {
        var authFailure = ExtractAuthFailure(ex);
        return authFailure ?? FromResponse(ExtractStatus(ex, context), bodyHint, context);
    }

    public static AuthFailure FromResponse(HttpStatusCode? status, string? body,
        AuthFailureContext context = AuthFailureContext.AuthenticationEndpoint)
    {
        if (status is null)
            return new(AuthFailureKind.Transient, null, body);

        var code = (int)status;
        if (code >= 200 && code < 300)
            return new(AuthFailureKind.None, status, body);

        if (context == AuthFailureContext.AuthenticationEndpoint
            && status == HttpStatusCode.Unauthorized
            && string.Equals(body?.Trim(), LegacyDuplicateSessionResponse, StringComparison.Ordinal))
        {
            return new(AuthFailureKind.Transient, status, body) { RetryAfter = TimeSpan.FromSeconds(60) };
        }

        var kind = status switch
        {
            HttpStatusCode.Unauthorized when context != AuthFailureContext.SignalRTransport => AuthFailureKind.Invalidate,
            HttpStatusCode.Forbidden when context is not (AuthFailureContext.SignalRTransport or AuthFailureContext.OAuthMaintenanceEndpoint)
                => AuthFailureKind.Reject,
            _ => AuthFailureKind.Transient,
        };
        return new(kind, status, body);
    }

    internal static AuthFailure? ExtractAuthFailure(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is ServiceRateLimitException limited)
                return new AuthFailure(AuthFailureKind.Transient, HttpStatusCode.TooManyRequests, limited.Message)
                    { RetryAfter = limited.RetryAfter };

            if (ex is LightlessAuthFailureException auth)
            {
                return auth.Failure;
            }

            if (ex is AggregateException aggregate)
                return SelectAggregateFailure(aggregate);

            ex = ex.InnerException;
        }

        return null;
    }

    private static AuthFailure? SelectAggregateFailure(AggregateException aggregate)
    {
        AuthFailure? selected = null;
        (int Kind, TimeSpan Delay) best = (-1, TimeSpan.Zero);
        foreach (Exception inner in aggregate.InnerExceptions)
        {
            if (ExtractAuthFailure(inner) is not { } failure)
                continue;

            var priority = (failure.Kind switch
            {
                AuthFailureKind.Reject => 3,
                AuthFailureKind.Invalidate => 2,
                AuthFailureKind.Transient => 1,
                _ => 0,
            }, failure.RetryAfter.GetValueOrDefault());

            if (priority.CompareTo(best) <= 0)
                continue;

            best = priority;
            selected = failure;
        }
        return selected;
    }

    private static HttpStatusCode? ExtractStatus(Exception? ex, AuthFailureContext context)
    {
        while (ex is not null)
        {
            if (ex is HttpRequestException { StatusCode: { } status })
                return status;

            if (ex is AggregateException aggregate)
            {
                HttpStatusCode? firstStatus = null;
                foreach (Exception inner in aggregate.InnerExceptions)
                {
                    if (ExtractStatus(inner, context) is not { } innerStatus)
                        continue;

                    if (context != AuthFailureContext.SignalRTransport
                        || innerStatus is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        return innerStatus;
                    firstStatus ??= innerStatus;
                }
                return firstStatus;
            }
            ex = ex.InnerException;
        }
        return null;
    }

}
