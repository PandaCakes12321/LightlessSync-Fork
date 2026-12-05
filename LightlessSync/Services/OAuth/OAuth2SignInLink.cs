using Microsoft.Extensions.Logging;
using System.ComponentModel;

namespace LightlessSync.Services.OAuth;

public sealed class OAuth2SignInLink
{
    public sealed record Delivery(OAuth2UrlHandling Handling, bool? Succeeded);

    private readonly Func<string, OAuth2UrlHandling, CancellationToken, Task> _present;
    private readonly ILogger _logger;
    private readonly CancellationToken _cancellationToken;
    private Delivery? _lastDelivery;

    internal OAuth2SignInLink(string url, Func<string, OAuth2UrlHandling, CancellationToken, Task> present,
        ILogger logger, CancellationToken cancellationToken)
    {
        Url = url;
        _present = present;
        _logger = logger;
        _cancellationToken = cancellationToken;
    }

    public string Url { get; }

    public bool IsAvailable => !_cancellationToken.IsCancellationRequested;

    public Delivery? LastDelivery => Volatile.Read(ref _lastDelivery);

    public async Task PresentAsync(OAuth2UrlHandling handling)
    {
        if (!IsAvailable)
            return;

        Delivery pending = new(handling, null);
        Volatile.Write(ref _lastDelivery, pending);
        bool succeeded;
        try
        {
            await _present(Url, handling, _cancellationToken).ConfigureAwait(false);
            succeeded = true;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not deliver OAuth sign-in link via {Handling} ({ErrorType}, error {ErrorCode})",
                handling, ex.GetType().Name, ex is Win32Exception win32 ? win32.NativeErrorCode : ex.HResult);
            succeeded = false;
        }

        Interlocked.CompareExchange(ref _lastDelivery, new Delivery(handling, succeeded), pending);
    }
}
