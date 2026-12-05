using LightlessSync.WebAPI.Routing;
using LightlessSync.WebAPI.SignalR.Utils;
using System.Net;

namespace LightlessSync.WebAPI.SignalR
{
    /// <summary> owns credentials and token requests for one physical hub </summary>
    internal sealed class HubAuthentication : IDisposable
    {
        private readonly TokenProvider _provider;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationToken _cancellationToken;
        private string _accessToken;
        private string _acknowledgedToken;
        private int _disposed;

        internal HubAuthentication(TokenProvider provider, JwtIdentifier identifier, string accessToken, ServiceRoute route)
        {
            _provider = provider;
            Identifier = identifier;
            Route = route;
            _accessToken = accessToken;
            _acknowledgedToken = accessToken;
            _cancellationToken = _lifetime.Token;
        }

        internal JwtIdentifier Identifier { get; }
        internal ServiceRoute Route { get; }
        internal string AccessToken => Volatile.Read(ref _accessToken);
        internal string AcknowledgedToken => Volatile.Read(ref _acknowledgedToken);
        internal CancellationToken Lifetime => _cancellationToken;

        internal async Task<string?> GetAccessTokenAsync()
        {
            var token = await _provider.GetOrUpdateToken(Identifier, _cancellationToken, Route).ConfigureAwait(false);
            Volatile.Write(ref _accessToken, token);
            return token;
        }

        internal void RecoverTransportAuthentication(AuthFailure failure)
        {
            if (!_lifetime.IsCancellationRequested
                && failure.Kind == AuthFailureKind.Transient
                && failure.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                _provider.TryRecoverAccessToken(Identifier, AccessToken);
        }

        internal void Connected()
        {
            Volatile.Write(ref _acknowledgedToken, AccessToken);
            _provider.ConnectionSucceeded(Identifier);
        }

        internal void AuthenticationRefreshed(string token)
        {
            Volatile.Write(ref _acknowledgedToken, token);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                _lifetime.Cancel();
            }
            finally
            {
                _lifetime.Dispose();
            }
        }
    }
}
