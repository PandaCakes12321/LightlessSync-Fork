using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.SignalR;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Intoner
{
    /// <summary>
    /// Tracks the catalog for the current service & account. A catalog is a list of
    /// layouts that can be subscribed to (as well as summaries, such as what locations
    /// they affect), as well as any active subscriptions.
    /// </summary>
    public sealed class IntonerLayoutCatalogService : IDisposable
    {
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

        private sealed class CatalogQuery(IntonerLayoutActivationKeyDto[]? keys)
        {
            internal IntonerLayoutActivationKeyDto[]? Keys { get; } = keys;
            internal HashSet<IntonerLayoutActivationKeyDto> ChangedEntries { get; } = [];
            internal bool AudienceChanged { get; set; }
        }

        private sealed class SessionRefreshState
        {
            private readonly CancellationTokenSource _lifetimeCts;

            internal SessionRefreshState(ApiConnectionSession session, IntonerLayoutCatalogScope scope,
                CancellationToken serviceLifetime)
            {
                Session = session;
                Scope = scope;
                FeatureEnabled = session.SupportsIntonerLayouts;
                _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime, serviceLifetime);
                Lifetime = _lifetimeCts.Token;
            }

            internal ApiConnectionSession Session { get; }
            internal IntonerLayoutCatalogScope Scope { get; }
            internal CancellationToken Lifetime { get; }
            internal bool FeatureEnabled { get; }
            internal bool RefreshRequested { get; set; }
            internal bool RefreshRunning { get; set; }
            internal HashSet<IntonerLayoutActivationKeyDto> PendingEntries { get; } = [];
            internal CatalogQuery? ActiveQuery { get; set; }

            internal void Stop()
            {
                _lifetimeCts.Cancel();
                _lifetimeCts.Dispose();
            }
        }

        private sealed class CatalogSubscription(
            IntonerLayoutCatalogService owner,
            Action handler,
            Action<ApiConnectionSession, IntonerLayoutCatalogEntryDto>? intentCommitted) : IDisposable
        {
            private int _active = 1;

            internal void TryInvoke()
            {
                if (Volatile.Read(ref _active) == 1)
                {
                    handler();
                }
            }

            internal void TryInvokeIntentCommitted(ApiConnectionSession session, IntonerLayoutCatalogEntryDto entry)
            {
                if (Volatile.Read(ref _active) == 1)
                {
                    intentCommitted?.Invoke(session, entry);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _active, 0) == 1)
                {
                    owner.Unsubscribe(this);
                }
            }
        }

        private readonly ILogger<IntonerLayoutCatalogService> _logger;
        private readonly IApiConnectionSessionSource _sessionSource;
        private readonly TimeProvider _timeProvider;
        private readonly Lock _lock = new();
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly List<CatalogSubscription> _subscribers = [];
        private IntonerLayoutCatalogSnapshot _current = IntonerLayoutCatalogSnapshot.Initial;
        private SessionRefreshState? _activeSession;
        private bool _notificationPending;
        private bool _disposed;

        public IntonerLayoutCatalogService(ILogger<IntonerLayoutCatalogService> logger,
            ApiConnectionSessionSource sessionSource) : this(logger, sessionSource, TimeProvider.System)
        {
        }

        internal IntonerLayoutCatalogService(ILogger<IntonerLayoutCatalogService> logger,
            IApiConnectionSessionSource sessionSource, TimeProvider? timeProvider = null)
        {
            _logger = logger;
            _sessionSource = sessionSource;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _sessionSource.Subscribe(OnSessionChanged);
        }

        public IntonerLayoutCatalogSnapshot Current => Volatile.Read(ref _current);

        /// <summary>
        /// Runs the handler now and whenever the catalog changes.
        /// </summary>
        public IDisposable Subscribe(Action handler)
        {
            return Subscribe(handler, null);
        }

        internal IDisposable Subscribe(Action handler,
            Action<ApiConnectionSession, IntonerLayoutCatalogEntryDto>? intentCommitted)
        {
            CatalogSubscription subscription;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                subscription = new CatalogSubscription(this, handler, intentCommitted);
                _subscribers.Add(subscription);
                QueueNotificationUnderLock();
            }

            return subscription;
        }

        internal bool IsCurrentSession(ApiConnectionSession session)
        {
            lock (_lock)
            {
                return !_disposed && ReferenceEquals(_activeSession?.Session, session);
            }
        }

        internal bool CommitIntentMutation(ApiConnectionSession session, IntonerLayoutCatalogEntryDto entry)
        {
            CatalogSubscription[] subscribers;
            lock (_lock)
            {
                if (_disposed || !ReferenceEquals(_activeSession?.Session, session))
                {
                    return false;
                }

                var state = _activeSession;
                if (!state.FeatureEnabled)
                {
                    return false;
                }

                state.PendingEntries.Remove(entry.ActivationKey);
                state.ActiveQuery?.ChangedEntries.Add(entry.ActivationKey);
                PublishUnderLock(_current.ApplyEntry(entry));
                subscribers = [.. _subscribers];
            }

            foreach (var subscriber in subscribers)
            {
                try
                {
                    subscriber.TryInvokeIntentCommitted(session, entry);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Intoner layout intent subscriber failed");
                }
            }

            return true;
        }

        internal bool CommitPersonalAudienceMutation(ApiConnectionSession session, IntonerLayoutPersonalAudienceDto audience)
        {
            lock (_lock)
            {
                if (_disposed || !ReferenceEquals(_activeSession?.Session, session))
                {
                    return false;
                }

                var state = _activeSession;
                if (!state.FeatureEnabled)
                {
                    return false;
                }

                if (state.ActiveQuery is { } query)
                {
                    query.AudienceChanged = true;
                }

                PublishUnderLock(
                    _current with { PersonalAudience = IntonerLayoutPersonalAudienceSnapshot.FromDto(audience) });
            }

            return true;
        }

        /// <summary>
        /// Marks the catalog as stale and requests an immediate refresh.
        /// </summary>
        internal void RecordInvalidation(IReadOnlyList<IntonerLayoutActivationKeyDto>? keys = null)
        {
            ApiConnectionSession? session;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                session = _activeSession?.Session;
            }

            if (session is not null)
            {
                Invalidate(session, keys);
            }
        }

        internal bool Invalidate(ApiConnectionSession session, IReadOnlyList<IntonerLayoutActivationKeyDto>? keys = null)
        {
            if (keys is { Count: 0 })
            {
                return false;
            }

            SessionRefreshState? refreshToStart = null;

            lock (_lock)
            {
                if (_disposed || !ReferenceEquals(_activeSession?.Session, session))
                {
                    return false;
                }

                var state = _activeSession;
                if (!state.FeatureEnabled)
                {
                    return false;
                }

                if (keys is null)
                {
                    state.RefreshRequested = true;
                    PublishUnderLock(_current.ClearKnownEntries());
                }
                else
                {
                    state.PendingEntries.UnionWith(keys);
                    state.ActiveQuery?.ChangedEntries.UnionWith(keys);
                    PublishUnderLock(_current.InvalidateEntries(keys));
                }

                if (!state.RefreshRunning)
                {
                    state.RefreshRunning = true;
                    refreshToStart = state;
                }
            }

            if (refreshToStart is not null)
            {
                _ = RefreshLoopAsync(refreshToStart);
            }

            return true;
        }

        /// <summary>
        /// Discards the catalog when the connection changes.
        /// </summary>
        internal void PrepareForConnection(string serviceUri, string? knownUserUid)
        {
            var scope = IntonerLayoutCatalogScope.ForPendingConnection(serviceUri, knownUserUid);
            SessionRefreshState? previousSession;
            lock (_lock)
            {
                if (_disposed || Equals(_current.Scope, scope))
                {
                    return;
                }

                previousSession = _activeSession;
                _activeSession = null;
                PublishUnderLock(IntonerLayoutCatalogSnapshot.StaleForScope(scope));
            }

            previousSession?.Stop();
        }

        public void Dispose()
        {
            SessionRefreshState? previousSession;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                previousSession = _activeSession;
                _activeSession = null;
                PublishUnderLock(_current.ClearKnownEntries());
            }

            previousSession?.Stop();
            _sessionSource.Unsubscribe(OnSessionChanged);
            _disposeCts.Cancel();
            _disposeCts.Dispose();
        }

        private static Task<IntonerLayoutCatalogDto> FetchCatalogAsync(ApiConnectionSession session,
            CancellationToken cancellationToken)
        {
            return session.InvokeAsync<IntonerLayoutCatalogDto>(nameof(ILightlessHub.IntonerLayoutsGetCatalog), [],
                cancellationToken);
        }

        private static Task<IntonerLayoutCatalogDto> FetchEntriesAsync(ApiConnectionSession session,
            IReadOnlyList<IntonerLayoutActivationKeyDto> keys, CancellationToken cancellationToken)
        {
            return session.InvokeAsync<IntonerLayoutCatalogDto>(nameof(ILightlessHub.IntonerLayoutsGetCatalogEntries),
                [keys.ToList()], cancellationToken);
        }

        private void OnSessionChanged(ApiConnectionSession? session)
        {
            SessionRefreshState? previousSession;
            SessionRefreshState? refreshToStart = null;
            lock (_lock)
            {
                if (_disposed || ReferenceEquals(_activeSession?.Session, session))
                {
                    return;
                }

                previousSession = _activeSession;
                if (session is null)
                {
                    _activeSession = null;
                    PublishUnderLock(_current.ClearKnownEntries());
                }
                else
                {
                    var scope = IntonerLayoutCatalogScope.ForSession(session.ServiceUri, session.Connection.User.UID);
                    var state = new SessionRefreshState(session, scope, _disposeCts.Token);
                    _activeSession = state;

                    if (!state.FeatureEnabled)
                    {
                        PublishUnderLock(IntonerLayoutCatalogSnapshot.CurrentEmpty(scope));
                    }
                    else
                    {
                        PublishUnderLock(Equals(_current.Scope, scope)
                            ? _current.ClearKnownEntries()
                            : IntonerLayoutCatalogSnapshot.StaleForScope(scope));
                        state.RefreshRequested = true;
                        state.RefreshRunning = true;
                        refreshToStart = state;
                    }
                }
            }

            previousSession?.Stop();
            if (refreshToStart is not null)
            {
                _ = RefreshLoopAsync(refreshToStart);
            }
        }

        private async Task RefreshLoopAsync(SessionRefreshState state)
        {
            while (true)
            {
                CatalogQuery query;
                lock (_lock)
                {
                    if (_disposed || !ReferenceEquals(_activeSession, state))
                    {
                        return;
                    }

                    if (state is { RefreshRequested: false, PendingEntries.Count: 0 })
                    {
                        state.RefreshRunning = false;
                        return;
                    }

                    query = new CatalogQuery(state.RefreshRequested
                        ? null
                        : state.PendingEntries.Take(IntonerLayoutCatalogDto.MaxEntryRefreshBatchSize).ToArray());
                    if (query.Keys is null)
                    {
                        state.PendingEntries.Clear();
                    }
                    else
                    {
                        state.PendingEntries.ExceptWith(query.Keys);
                    }

                    state.RefreshRequested = false;
                    state.ActiveQuery = query;
                }

                try
                {
                    var catalog = query.Keys is null
                        ? await FetchCatalogAsync(state.Session, state.Lifetime).ConfigureAwait(false)
                        : await FetchEntriesAsync(state.Session, query.Keys, state.Lifetime).ConfigureAwait(false);
                    var snapshot = IntonerLayoutCatalogSnapshot.FromCatalog(state.Scope, catalog);
                    lock (_lock)
                    {
                        if (_disposed || !ReferenceEquals(_activeSession, state))
                        {
                            return;
                        }

                        if (!state.RefreshRequested)
                        {
                            var updated = query.Keys is null ? snapshot : _current;
                            if (query.Keys is null)
                            {
                                foreach (var key in query.ChangedEntries)
                                {
                                    updated = updated.CopyEntryFrom(_current, key);
                                }
                            }
                            else
                            {
                                foreach (var key in query.Keys.Except(query.ChangedEntries))
                                {
                                    updated = key == state.Scope.OwnPublicationKey
                                        ? updated.CopyEntryFrom(snapshot, key)
                                        : updated.ApplyEntry(snapshot.LastKnownEntries[key]);
                                }
                            }

                            if (query.AudienceChanged)
                            {
                                updated = updated with { PersonalAudience = _current.PersonalAudience };
                            }

                            PublishUnderLock(updated);
                        }

                        state.ActiveQuery = null;
                    }
                }
                catch (OperationCanceledException) when (state.Lifetime.IsCancellationRequested)
                {
                    MarkRefreshStopped(state);
                    return;
                }
                catch (Exception ex)
                {
                    bool retry;
                    lock (_lock)
                    {
                        if (_disposed || !ReferenceEquals(_activeSession, state))
                        {
                            return;
                        }

                        retry = !state.RefreshRequested &&
                                (query.Keys is null || query.Keys.Except(query.ChangedEntries).Any());
                        if (query.Keys is null)
                        {
                            state.RefreshRequested = true;
                        }
                        else
                        {
                            state.PendingEntries.UnionWith(query.Keys.Except(query.ChangedEntries));
                        }

                        state.ActiveQuery = null;
                    }

                    if (!retry)
                    {
                        continue;
                    }

                    var retryDelay = RetryDelay + TimeSpan.FromMilliseconds(Random.Shared.Next(1000));
                    _logger.LogWarning(ex, "Could not refresh the Intoner layout catalog; retrying in {retryDelay}",
                        retryDelay);

                    try
                    {
                        await Task.Delay(retryDelay, _timeProvider, state.Lifetime).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (state.Lifetime.IsCancellationRequested)
                    {
                        MarkRefreshStopped(state);
                        return;
                    }
                }
            }
        }

        private void MarkRefreshStopped(SessionRefreshState state)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeSession, state))
                {
                    state.RefreshRunning = false;
                }
            }
        }

        private void PublishUnderLock(IntonerLayoutCatalogSnapshot snapshot)
        {
            if (ReferenceEquals(_current, snapshot))
            {
                return;
            }

            Volatile.Write(ref _current, snapshot);
            if (_subscribers.Count > 0)
            {
                QueueNotificationUnderLock();
            }
        }

        private void QueueNotificationUnderLock()
        {
            if (_notificationPending)
            {
                return;
            }

            _notificationPending = true;
            _ = Task.Run(NotifySubscribers);
        }

        private void NotifySubscribers()
        {
            CatalogSubscription[] subscribers;
            lock (_lock)
            {
                subscribers = [.. _subscribers];
                _notificationPending = false;
            }

            foreach (var subscriber in subscribers)
            {
                try
                {
                    subscriber.TryInvoke();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Intoner layout catalog subscriber failed");
                }
            }
        }

        private void Unsubscribe(CatalogSubscription subscription)
        {
            lock (_lock)
            {
                _subscribers.Remove(subscription);
            }
        }
    }
}
