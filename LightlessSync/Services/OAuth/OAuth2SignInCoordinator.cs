using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IdentityModel.Tokens.Jwt;

namespace LightlessSync.Services.OAuth;

// Owns the sign-in flow. On sign-in, writes OAuthToken+AuthProvider,
// saves, and raises SignedIn.
public sealed class OAuth2SignInCoordinator : IDisposable
{
    private static readonly TimeSpan ConfirmationWait = TimeSpan.FromMinutes(2);

    private sealed class SignInOperation(string serviceUri, OAuth2Provider provider)
    {
        public string ServiceUri { get; } = serviceUri;
        public OAuth2Provider Provider { get; } = provider;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Task => Completion.Task;
        public OAuth2SignInLink? BrowserLink;
        public OAuth2SignInConfirmation? Confirmation;
        public DateTime ConfirmationExpiresAt;

        public void Cancel()
        {
            try { Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private readonly ILogger<OAuth2SignInCoordinator> _logger;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly OAuth2CapabilityProbe _capabilityProbe;
    private readonly Lock _signInLock = new();
    private bool _disposed;

    private readonly ConcurrentDictionary<ServerStorage, SignInOperation> _signIns = new();
    private readonly ConcurrentDictionary<ServerStorage, OAuth2SignInFailure?> _lastFailures = new();

    // Raised on successful sign-in, after OAuthToken+AuthProvider are updated
    public event Func<ServerStorage, OAuth2Provider, Task>? SignedIn;

    public event Action<ServerStorage>? Changed;

    public OAuth2SignInCoordinator(
        ILogger<OAuth2SignInCoordinator> logger,
        ServerConfigurationManager serverConfigurationManager,
        OAuth2CapabilityProbe capabilityProbe)
    {
        _logger = logger;
        _serverConfigurationManager = serverConfigurationManager;
        _capabilityProbe = capabilityProbe;
    }

    public bool IsSigningIn(ServerStorage server)
        => _signIns.TryGetValue(server, out var signIn) && !signIn.Task.IsCompleted;

    public OAuth2SignInLink? GetPendingLink(ServerStorage server)
        => _signIns.TryGetValue(server, out SignInOperation? operation) && !operation.Task.IsCompleted
            && IsSameService(server, operation) ? Volatile.Read(ref operation.BrowserLink) : null;

    public OAuth2SignInFailure? LastFailure(ServerStorage server)
        => _lastFailures.GetValueOrDefault(server);

    /// <summary>Returns the account awaiting approval for the current attempt, without its credentials.</summary>
    public OAuth2SignInConfirmation? GetPendingConfirmation(ServerStorage server)
    {
        lock (_signInLock)
            return TryGetPendingConfirmationUnsafe(server, out SignInOperation? operation) ? operation.Confirmation : null;
    }

    /// <summary>Approves the matching attempt. Credential commit repeats its ownership and expiry checks.</summary>
    public bool Confirm(ServerStorage server, Guid attemptId)
        => RespondToConfirmation(server, attemptId, approve: true);

    public void Cancel(ServerStorage server)
        => Retire(server, new OAuth2SignInFailure("Sign-in cancelled."));

    /// <summary>Rejects only the matching pending account confirmation.</summary>
    public bool Cancel(ServerStorage server, Guid attemptId)
        => RespondToConfirmation(server, attemptId, approve: false);

    private bool RespondToConfirmation(ServerStorage server, Guid attemptId, bool approve)
    {
        bool accepted;
        SignInOperation? operation;
        lock (_signInLock)
        {
            if (!TryGetPendingConfirmationUnsafe(server, out operation)
                || operation.Confirmation?.AttemptId != attemptId)
                return false;
            accepted = approve && operation.ConfirmationExpiresAt > DateTime.UtcNow;
            if (!accepted)
                _lastFailures[server] = new OAuth2SignInFailure(approve
                    ? "Sign-in confirmation expired. Please sign in again." : "Sign-in cancelled.");
            operation.Decision.TrySetResult(accepted);
        }
        if (approve)
            Changed?.Invoke(server);
        else
            operation.Cancel();
        return !approve || accepted;
    }

    private bool TryGetPendingConfirmationUnsafe(ServerStorage server,
        [NotNullWhen(true)] out SignInOperation? operation)
        => _signIns.TryGetValue(server, out operation) && operation.Confirmation is not null
            && !operation.Cancellation.IsCancellationRequested && !operation.Decision.Task.IsCompleted
            && IsSameService(server, operation);

    public Task Start(ServerStorage server, OAuth2Provider provider, OAuth2UrlHandling urlHandling = OAuth2UrlHandling.OpenBrowser)
    {
        SignInOperation operation;
        SignInOperation? previous;
        lock (_signInLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_signIns.TryGetValue(server, out var existing) && !existing.Task.IsCompleted
                && IsSameService(server, existing))
                return existing.Task;

            previous = existing;
            _lastFailures.TryRemove(server, out _);
            ServerConfigurationMaintenance.TryNormalizeServiceUri(server.ServerUri, out string serviceUri);
            operation = new SignInOperation(serviceUri, provider);
            _signIns[server] = operation;
        }

        previous?.Cancel();
        Changed?.Invoke(server);
        _ = RunOperationAsync(server, urlHandling, operation);
        return operation.Task;
    }

    private async Task RunOperationAsync(
        ServerStorage server,
        OAuth2UrlHandling urlHandling,
        SignInOperation operation)
    {
        try
        {
            await RunAsync(server, urlHandling, operation).ConfigureAwait(false);
        }
        finally
        {
            operation.Completion.TrySetResult();
            Complete(server, operation);
        }
    }

    private void Complete(ServerStorage server, SignInOperation operation)
    {
        bool removed;
        lock (_signInLock)
        {
            removed = _signIns.TryRemove(new KeyValuePair<ServerStorage, SignInOperation>(server, operation));
            operation.Confirmation = null;
        }

        operation.Cancellation.Dispose();
        if (removed)
        {
            Changed?.Invoke(server);
        }
    }

    public void Dispose()
    {
        SignInOperation[] operations;
        lock (_signInLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            operations = _signIns.Values.ToArray();
            _signIns.Clear();
        }

        foreach (SignInOperation operation in operations)
            operation.Cancel();
    }

    public void OnUnlink(ServerStorage server)
        => Retire(server, null);

    private void Retire(ServerStorage server, OAuth2SignInFailure? failure)
    {
        SignInOperation? operation;
        lock (_signInLock)
        {
            bool wasCurrent = _signIns.TryGetValue(server, out operation) && IsSameService(server, operation);
            _signIns.TryRemove(server, out _);
            if (failure != null && wasCurrent)
                _lastFailures[server] = failure;
            else if (failure == null)
                _lastFailures.TryRemove(server, out _);
        }

        if (operation is null)
        {
            return;
        }

        operation.Cancel();
        Changed?.Invoke(server);
    }

    private async Task RunAsync(
        ServerStorage server,
        OAuth2UrlHandling urlHandling,
        SignInOperation operation)
    {
        var ct = operation.Cancellation.Token;
        OAuth2Provider provider = operation.Provider;
        try
        {
            // Refresh expired or unknown provider support before starting sign-in.
            var capInfo = await _capabilityProbe.EnsureAndAwaitAsync(server, ct).ConfigureAwait(false);

            var endpoint = capInfo.EndpointFor(provider);
            if (endpoint is null)
            {
                var providerCap = capInfo.For(provider);
                var reason = providerCap.IsUnsupported
                    ? $"{provider.DisplayName()} not supported by this server."
                    : "Couldn't reach the server to check sign-in support. Try again in a moment.";
                TrySetFailure(server, operation, new OAuth2SignInFailure(reason));
                return;
            }

            string? token = await _serverConfigurationManager.GetOAuthTokenAsync(operation.ServiceUri, provider, ct,
                urlHandling, link => Volatile.Write(ref operation.BrowserLink, link)).ConfigureAwait(false);
            if (token is null)
            {
                TrySetFailure(server, operation,
                    new OAuth2SignInFailure("Sign-in didn't complete (timed out or denied). If the connection failed, start sign-in again to choose a working route."));
                return;
            }
            if (!await ConfirmCredentialsAsync(server, operation, token).ConfigureAwait(false))
            {
                return;
            }

            _serverConfigurationManager.Save();

            if (!IsCurrent(server, operation))
            {
                return;
            }

            await RaiseSignedInAsync(server, provider).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TrySetFailure(server, operation, new OAuth2SignInFailure("Sign-in cancelled."));
        }
        catch (Exception ex)
        {
            if (TrySetFailure(server, operation,
                    new OAuth2SignInFailure("Something went wrong. See /xllog for details.")))
            {
                _logger.LogWarning(ex, "OAuth2 sign-in failed for {server}", server.ServerName);
            }
        }
    }

    private async Task<bool> ConfirmCredentialsAsync(ServerStorage server, SignInOperation operation, string token)
    {
        if (!ServerConfigurationMaintenance.TryReadOAuthToken(token, out JwtSecurityToken jwt))
        {
            TrySetFailure(server, operation, new OAuth2SignInFailure("Server returned an unreadable token."));
            return false;
        }
        string primaryName = operation.Provider == OAuth2Provider.Discord ? "discord_user" : "character_name";
        string? accountName = jwt.Claims.FirstOrDefault(claim => string.Equals(claim.Type, primaryName, StringComparison.Ordinal))?.Value;
        if (!IsDisplayIdentity(accountName))
            accountName = jwt.Claims.FirstOrDefault(claim => string.Equals(claim.Type, "name", StringComparison.Ordinal))?.Value;
        string? uid = jwt.Claims.FirstOrDefault(claim => string.Equals(claim.Type, "uid", StringComparison.Ordinal))?.Value;
        if (!IsDisplayIdentity(uid)) uid = null;
        if (!IsDisplayIdentity(accountName)) accountName = uid;
        if (accountName == null || jwt.ValidTo <= DateTime.UtcNow)
        {
            TrySetFailure(server, operation, new OAuth2SignInFailure("Server returned an expired token or no account identity."));
            return false;
        }

        lock (_signInLock)
        {
            if (!IsCurrentUnsafe(server, operation) || operation.Cancellation.IsCancellationRequested)
                return false;
            operation.Confirmation = new OAuth2SignInConfirmation(Guid.NewGuid(), operation.Provider, operation.ServiceUri, accountName, uid);
            operation.ConfirmationExpiresAt = DateTime.UtcNow.Add(ConfirmationWait);
            if (operation.ConfirmationExpiresAt > jwt.ValidTo)
                operation.ConfirmationExpiresAt = jwt.ValidTo;
            Volatile.Write(ref operation.BrowserLink, null);
        }
        try
        {
            Changed?.Invoke(server);
            TimeSpan remaining = operation.ConfirmationExpiresAt - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException();
            if (!await operation.Decision.Task.WaitAsync(remaining, operation.Cancellation.Token).ConfigureAwait(false))
                return false;
            return TryCommitCredentials(server, operation, token);
        }
        catch (TimeoutException)
        {
            TrySetFailure(server, operation, new OAuth2SignInFailure("Sign-in confirmation expired. Please sign in again."));
            return false;
        }
        finally
        {
            lock (_signInLock)
            {
                operation.Decision.TrySetResult(false);
                operation.Confirmation = null;
            }
        }
    }

    private static bool IsDisplayIdentity(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);

    private bool TryCommitCredentials(ServerStorage server, SignInOperation operation, string token)
    {
        lock (_signInLock)
        {
            if (!IsCurrentUnsafe(server, operation) || operation.Cancellation.IsCancellationRequested
                || operation.ConfirmationExpiresAt <= DateTime.UtcNow)
            {
                return false;
            }

            server.OAuthToken = token;
            server.AuthProvider = operation.Provider switch
            {
                OAuth2Provider.Discord => AuthProvider.Discord,
                OAuth2Provider.XIVAuth => AuthProvider.XIVAuth,
                _ => server.AuthProvider,
            };
            return true;
        }
    }

    private bool TrySetFailure(
        ServerStorage server,
        SignInOperation operation,
        OAuth2SignInFailure failure)
    {
        lock (_signInLock)
        {
            if (!IsCurrentUnsafe(server, operation))
            {
                return false;
            }

            _lastFailures[server] = failure;
            return true;
        }
    }

    private bool IsCurrent(ServerStorage server, SignInOperation operation)
    {
        lock (_signInLock)
        {
            return IsCurrentUnsafe(server, operation);
        }
    }

    private bool IsCurrentUnsafe(ServerStorage server, SignInOperation operation)
        => _signIns.TryGetValue(server, out var current) && ReferenceEquals(current, operation)
            && IsSameService(server, operation);

    private static bool IsSameService(ServerStorage server, SignInOperation operation)
        => ServerConfigurationMaintenance.TryNormalizeServiceUri(server.ServerUri, out string serviceUri)
            && string.Equals(serviceUri, operation.ServiceUri, StringComparison.Ordinal);

    private async Task RaiseSignedInAsync(ServerStorage server, OAuth2Provider provider)
    {
        var handlers = SignedIn;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            if (d is not Func<ServerStorage, OAuth2Provider, Task> handler) continue;
            try
            {
                await handler(server, provider).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "OAuth2 SignedIn handler threw");
            }
        }
    }
}
