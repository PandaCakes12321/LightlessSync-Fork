using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;

namespace LightlessSync.WebAPI.SignalR;

/// <summary>provides the current ready API connection session and ordered change notifications</summary>
internal interface IApiConnectionSessionSource
{
    /// <summary>subscribes to session changes and immediately reports the current value</summary>
    /// <param name="subscriber">session change callback</param>
    void Subscribe(Action<ApiConnectionSession?> subscriber);

    /// <summary>removes a session change subscription</summary>
    /// <param name="subscriber">previously registered callback</param>
    void Unsubscribe(Action<ApiConnectionSession?> subscriber);
}

/// <summary>owns current API session publication independently from the controller service graph</summary>
public sealed class ApiConnectionSessionSource(
    ILogger<ApiConnectionSessionSource> logger,
    ServerConfigurationManager serverManager) : IApiConnectionSessionSource
{
    private readonly Lock _lock = new();
    private readonly List<Action<ApiConnectionSession?>> _subscribers = [];
    private ApiConnectionSession? _current;

    internal ApiConnectionSession? Current
    {
        get
        {
            lock (_lock)
                return _current;
        }
    }

    internal bool IsCurrent(ApiConnectionSession session)
    {
        lock (_lock)
        {
            return ReferenceEquals(session, _current)
                && ReferenceEquals(session.Server, serverManager.CurrentServer)
                && !session.Lifetime.IsCancellationRequested
                && TokenProvider.IsIdentifierCurrentForServer(session.Identifier, session.Server);
        }
    }

    internal void Subscribe(Action<ApiConnectionSession?> subscriber)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        lock (_lock)
        {
            _subscribers.Add(subscriber);
            subscriber(_current);
        }
    }

    internal void Unsubscribe(Action<ApiConnectionSession?> subscriber)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        lock (_lock)
            _subscribers.Remove(subscriber);
    }

    internal void SetCurrent(ApiConnectionSession? session)
    {
        lock (_lock)
        {
            _current = session;
            foreach (var subscriber in _subscribers.ToArray())
            {
                if (!ReferenceEquals(_current, session))
                    break;
                try
                {
                    subscriber(session);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "API session subscriber failed");
                }
            }
        }
    }

    void IApiConnectionSessionSource.Subscribe(Action<ApiConnectionSession?> subscriber)
        => Subscribe(subscriber);

    void IApiConnectionSessionSource.Unsubscribe(Action<ApiConnectionSession?> subscriber)
        => Unsubscribe(subscriber);
}
