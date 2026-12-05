using LightlessSync.Services.Mediator;
using System.Runtime.ExceptionServices;

namespace LightlessSync.WebAPI.SignalR
{
    /// <summary>
    /// Queues callbacks until one SignalR connection becomes active and drops them
    /// after that connection is retired. Old callbacks cannot run on its replacement.
    /// </summary>
    internal sealed class ConnectionInboundCallbackScope(Action<ConnectionInboundCallbackScope, Action> execute)
        : IMediatorExecutionGuard
    {
        private enum ScopeState
        {
            PendingBootstrap,
            Active,
            Retired
        }

        private readonly Lock _gate = new();
        private readonly Queue<Action> _pending = [];
        private readonly List<IDisposable> _registrations = [];
        private ScopeState _state = ScopeState.PendingBootstrap;
        private bool _draining;

        internal bool IsActive
        {
            get
            {
                lock (_gate)
                {
                    return _state == ScopeState.Active;
                }
            }
        }

        bool IMediatorExecutionGuard.TryRun(Action action)
        {
            if (!IsActive)
            {
                return false;
            }

            var admitted = false;
            execute(this, () =>
            {
                admitted = true;
                action();
            });
            return admitted;
        }

        internal void Own(IDisposable registration)
        {
            var dispose = false;
            lock (_gate)
            {
                if (_state == ScopeState.Retired)
                {
                    dispose = true;
                }
                else
                {
                    _registrations.Add(registration);
                }
            }

            if (dispose)
            {
                registration.Dispose();
            }
        }

        internal bool Post(Action callback)
        {
            var drain = false;
            lock (_gate)
            {
                if (_state == ScopeState.Retired)
                {
                    return false;
                }

                _pending.Enqueue(callback);
                drain = TryStartDrainUnderLock();
            }

            if (drain)
            {
                Drain();
            }

            return true;
        }

        /// <summary>
        /// Records a callback only if this connection has not already retired.
        /// </summary>
        internal bool TryObserve(Action observe)
        {
            lock (_gate)
            {
                if (_state == ScopeState.Retired)
                    return false;

                observe();
                return true;
            }
        }

        internal void Activate()
        {
            var drain = false;
            lock (_gate)
            {
                if (_state != ScopeState.PendingBootstrap)
                {
                    return;
                }

                _state = ScopeState.Active;
                drain = TryStartDrainUnderLock();
            }

            if (drain)
            {
                Drain();
            }
        }

        internal void Retire()
        {
            IDisposable[] registrations;
            lock (_gate)
            {
                if (_state == ScopeState.Retired)
                {
                    return;
                }

                _state = ScopeState.Retired;
                _pending.Clear();
                registrations = [.. _registrations];
                _registrations.Clear();
            }

            foreach (var registration in registrations)
            {
                registration.Dispose();
            }
        }

        private bool TryStartDrainUnderLock()
        {
            if (_state != ScopeState.Active || _draining || _pending.Count == 0)
            {
                return false;
            }

            _draining = true;
            return true;
        }

        private void Drain()
        {
            List<Exception>? failures = null;
            while (true)
            {
                Action? callback;
                lock (_gate)
                {
                    if (_state != ScopeState.Active || !_pending.TryDequeue(out callback))
                    {
                        _draining = false;
                        break;
                    }
                }

                try
                {
                    execute(this, callback);
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }

            if (failures is not null)
            {
                if (failures.Count == 1)
                    ExceptionDispatchInfo.Capture(failures[0]).Throw();
                throw new AggregateException("Inbound callbacks failed", failures);
            }
        }
    }
}
