using System.Net;

namespace LightlessSync.WebAPI.SignalR.Utils
{
    internal enum OAuthLoginTokenAction
    {
        UseCurrent,
        Renew,
        Reauthenticate
    }

    internal enum CachedAccessTokenAction
    {
        UseCurrent,
        Renew,
        RequestNew
    }

    internal enum ConnectionFailureAction
    {
        Retry,
        StopUnauthorized,
        StopForbidden
    }

    internal enum TokenRefreshFailureAction
    {
        KeepConnection,
        Reconnect,
        StopUnauthorized,
        StopForbidden
    }

    internal static class ConnectionRecoveryPolicy
    {
        private static readonly TimeSpan OAuthRenewalWindow = TimeSpan.FromDays(7);
        private static readonly TimeSpan AccessTokenRenewalWindow = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ConnectionRefreshSafetyWindow = ConnectionMaintenance.Interval
            + ConnectionMaintenance.RequestTimeout + TimeSpan.FromSeconds(15);

        public static OAuthLoginTokenAction GetOAuthLoginTokenAction(DateTime validTo, DateTime utcNow, bool forced)
        {
            if (validTo != DateTime.MinValue && validTo <= utcNow)
            {
                return OAuthLoginTokenAction.Reauthenticate;
            }

            if (forced || (validTo != DateTime.MinValue && validTo - OAuthRenewalWindow <= utcNow))
            {
                return OAuthLoginTokenAction.Renew;
            }

            return OAuthLoginTokenAction.UseCurrent;
        }

        public static CachedAccessTokenAction GetCachedAccessTokenAction(DateTime validTo, DateTime utcNow)
        {
            if (validTo == DateTime.MinValue || validTo - AccessTokenRenewalWindow > utcNow)
            {
                return CachedAccessTokenAction.UseCurrent;
            }

            if (validTo > utcNow)
            {
                return CachedAccessTokenAction.Renew;
            }

            return CachedAccessTokenAction.RequestNew;
        }

        public static bool CanUseExistingOAuthLoginToken(DateTime validTo, DateTime utcNow, bool forced, AuthFailure failure)
        {
            return !forced &&
                   (validTo == DateTime.MinValue || validTo > utcNow) &&
                   failure.Kind == AuthFailureKind.Transient;
        }

        public static bool ShouldRequestNewAccessTokenAfterRenewalFailure(AuthFailure failure)
        {
            return failure.Kind == AuthFailureKind.Invalidate;
        }

        public static ConnectionFailureAction GetConnectionFailureAction(AuthFailure failure)
        {
            return failure.Kind switch
            {
                AuthFailureKind.Reject => ConnectionFailureAction.StopForbidden,
                AuthFailureKind.Invalidate => ConnectionFailureAction.StopUnauthorized,
                _ => ConnectionFailureAction.Retry
            };
        }

        public static TokenRefreshFailureAction GetTokenRefreshFailureAction(AuthFailure? verifiedFailure,
            DateTime acknowledgedValidTo, DateTime utcNow)
        {
            return verifiedFailure switch
            {
                { Kind: AuthFailureKind.Transient, Status: HttpStatusCode.Conflict }
                    => TokenRefreshFailureAction.Reconnect,
                { Kind: AuthFailureKind.Reject } => TokenRefreshFailureAction.StopForbidden,
                { Kind: AuthFailureKind.Invalidate } => TokenRefreshFailureAction.StopUnauthorized,
                _ => CanKeepAccessToken(acknowledgedValidTo, utcNow)
                    ? TokenRefreshFailureAction.KeepConnection : TokenRefreshFailureAction.Reconnect
            };
        }

        public static TokenRefreshFailureAction GetHubRefreshFailureAction(AuthFailure failure,
            DateTime acknowledgedValidTo, DateTime utcNow)
        {
            if (failure.Kind == AuthFailureKind.Transient && failure.Status is { } response &&
                (((int)response is >= 400 and < 500 &&
                  response is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests) ||
                 response == HttpStatusCode.NotImplemented))
                return TokenRefreshFailureAction.Reconnect;

            return GetTokenRefreshFailureAction(failure, acknowledgedValidTo, utcNow);
        }

        internal static bool CanKeepAccessToken(DateTime validTo, DateTime utcNow)
            => validTo > utcNow + ConnectionRefreshSafetyWindow;
    }
}