using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Intoner
{
    internal sealed class IntonerLayoutPersonalLeaseRenewer(
        ILogger<IntonerLayoutPersonalLeaseRenewer> logger,
        IApiConnectionSessionSource sessionSource,
        ApiController apiController) : BackgroundService
    {
        private static readonly TimeSpan RenewalInterval = TimeSpan.FromHours(6);
        private static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(5);

        private readonly Lock _sessionLock = new();
        private TaskCompletionSource _sessionChanged = NewSessionChangedSource();
        private ApiConnectionSession? _session;

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
            sessionSource.Subscribe(OnSessionChanged);
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            sessionSource.Unsubscribe(OnSessionChanged);
            OnSessionChanged(null);
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            ApiConnectionSession? lastSession = null;
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    ApiConnectionSession? session;
                    Task sessionChanged;
                    lock (_sessionLock)
                    {
                        session = _session;
                        sessionChanged = _sessionChanged.Task;
                    }

                    if (session is null || !CanRenew(session))
                    {
                        lastSession = null;
                        await WaitForSessionChangeAsync(sessionChanged, Timeout.InfiniteTimeSpan, stoppingToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    bool skipInitial = !ReferenceEquals(lastSession, session) && session.Connection.IntonerLeaseRenewalDue == false;
                    lastSession = session;
                    var delay = skipInitial ? RenewalInterval : await RenewAsync(session, stoppingToken).ConfigureAwait(false);
                    await WaitForSessionChangeAsync(sessionChanged, delay, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
        }

        private async Task<TimeSpan> RenewAsync(ApiConnectionSession session, CancellationToken token)
        {
            try
            {
                await apiController.RenewIntonerLayoutPersonalLeaseAsync(session, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested &&
                                                     (session.Lifetime.IsCancellationRequested || !CanRenew(session)))
            {
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not renew the personal Intoner layout lease");
                return FailureRetryInterval;
            }

            return RenewalInterval;
        }

        private bool CanRenew(ApiConnectionSession session)
            => session.SupportsIntonerLayouts && apiController.IsCurrentConnectionSession(session);

        private void OnSessionChanged(ApiConnectionSession? session)
        {
            TaskCompletionSource changed;
            lock (_sessionLock)
            {
                if (ReferenceEquals(_session, session))
                    return;

                _session = session;
                changed = _sessionChanged;
                _sessionChanged = NewSessionChangedSource();
            }

            changed.TrySetResult();
        }

        private static async Task WaitForSessionChangeAsync(Task sessionChanged, TimeSpan timeout, CancellationToken token)
        {
            try
            {
                await sessionChanged.WaitAsync(timeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        private static TaskCompletionSource NewSessionChangedSource()
        {
            return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}