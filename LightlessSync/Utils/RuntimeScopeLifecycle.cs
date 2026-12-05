using System.Runtime.ExceptionServices;

namespace LightlessSync.Utils;

/// <summary>Identifies the service scope launched for the current plugin runtime.</summary>
internal enum RuntimeScopeKind
{
    UiOnly,
    Full
}

internal static class ShutdownSequence
{
    public static async Task RunAsync(params Func<Task>?[] steps)
    {
        List<Exception>? failures = null;
        foreach (var step in steps)
        {
            if (step is not null && await CaptureAsync(step).ConfigureAwait(false) is { } failure)
            {
                (failures ??= []).Add(failure);
            }
        }

        ThrowFailures(failures ?? []);
    }

    public static async Task RunConcurrentlyAsync(params Func<Task>?[] steps)
    {
        var failures = await Task.WhenAll(steps.OfType<Func<Task>>().Select(static step => CaptureAsync(step)))
            .ConfigureAwait(false);
        ThrowFailures(failures.OfType<Exception>());
    }

    /// <summary> joins owned work even when its cancellation callbacks fail </summary>
    public static Task CancelAndDrainAsync(CancellationTokenSource? cancellation, Task? worker)
    {
        return RunAsync(cancellation is null ? null : cancellation.CancelAsync, async () =>
        {
            if (worker is null)
                return;

            try
            {
                await worker.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
            {
            }
        });
    }

    private static async Task<Exception?> CaptureAsync(Func<Task> step)
    {
        Task? task = null;
        try
        {
            task = step();
            await task.ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            return task?.Exception ?? exception;
        }
    }

    private static void ThrowFailures(IEnumerable<Exception> failures)
    {
        var flattened = failures
            .SelectMany(static exception =>
                exception is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [exception])
            .Distinct<Exception>(ReferenceEqualityComparer.Instance)
            .ToArray();

        if (flattened.Length == 0)
        {
            return;
        }

        if (flattened.Length == 1)
            ExceptionDispatchInfo.Throw(flattened[0]);

        throw new AggregateException(flattened);
    }
}

internal sealed class RuntimeScopeLaunchContext(RuntimeScopeKind kind) : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();

    public RuntimeScopeKind Kind { get; } = kind;
    public CancellationToken CancellationToken => _cancellation.Token;
    internal Task Launch { get; set; } = Task.CompletedTask;

    internal Task CancelAsync()
    {
        return _cancellation.CancelAsync();
    }

    public void Dispose()
    {
        _cancellation.Dispose();
    }
}

internal sealed class RuntimeScopeLifecycle<TScope>(Func<TScope, Task> shutdownScopeAsync) where TScope : class
{
    private readonly Lock _stateLock = new();
    private Task _transition = Task.CompletedTask;
    private RuntimeScopeLaunchContext? _current;
    private TScope? _scope;
    private bool _terminal;

    public bool TryStartLaunch(RuntimeScopeKind kind, Func<RuntimeScopeLaunchContext, Task> launchAsync,
        out Task launchTask)
    {
        lock (_stateLock)
        {
            if (_terminal)
            {
                launchTask = Task.CompletedTask;
                return false;
            }

            if (_current is { } current)
            {
                if (kind != RuntimeScopeKind.Full || current.Kind != RuntimeScopeKind.UiOnly)
                {
                    launchTask = current.Launch;
                    return false;
                }

                DetachLocked();
            }

            var context = new RuntimeScopeLaunchContext(kind);
            var predecessor = _transition;
            _current = context;
            launchTask = context.Launch = Task.Run(() => LaunchAsync(predecessor, context, launchAsync));
            return true;
        }
    }

    public bool TryPublish(RuntimeScopeLaunchContext context, TScope scope)
    {
        lock (_stateLock)
        {
            if (!ReferenceEquals(_current, context) || _scope is not null)
            {
                return false;
            }

            _scope = scope;
            return true;
        }
    }

    public bool TryUseCurrent(Action<TScope> use)
    {
        lock (_stateLock)
        {
            if (_scope is not { } scope)
            {
                return false;
            }

            use(scope);
            return true;
        }
    }

    public Task BeginShutdown(bool terminal)
    {
        lock (_stateLock)
        {
            _terminal |= terminal;
            if (_current is not null)
            {
                DetachLocked();
            }

            return _transition;
        }
    }

    private void DetachLocked()
    {
        var predecessor = _transition;
        var context = _current!;
        var scope = _scope;
        _current = null;
        _scope = null;
        var launch = context.Launch;
        var cancellationTask = launch.IsCompleted ? Task.CompletedTask : context.CancelAsync();
        _transition = Task.Run(() => TransitionAsync(predecessor, context, launch, scope, cancellationTask));
    }

    private async Task LaunchAsync(Task predecessor, RuntimeScopeLaunchContext context,
        Func<RuntimeScopeLaunchContext, Task> launchAsync)
    {
        try
        {
            await predecessor.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            context.CancellationToken.ThrowIfCancellationRequested();
            await launchAsync(context).ConfigureAwait(false);
        }
        finally
        {
            var ownsContext = false;
            lock (_stateLock)
            {
                if (ReferenceEquals(_current, context) && _scope is null)
                {
                    _current = null;
                    ownsContext = true;
                }
            }

            if (ownsContext)
            {
                context.Dispose();
            }
        }
    }

    private async Task TransitionAsync(Task predecessor, RuntimeScopeLaunchContext context, Task launch, TScope? scope,
        Task cancellationTask)
    {
        await predecessor.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await ShutdownSequence.RunAsync(() => cancellationTask,
                    () => JoinLaunchAsync(launch, context.CancellationToken),
                    scope is null ? null : () => shutdownScopeAsync(scope))
                .ConfigureAwait(false);
        }
        finally
        {
            context.Dispose();
        }
    }

    private static async Task JoinLaunchAsync(Task launch, CancellationToken cancellationToken)
    {
        try
        {
            await launch.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}

public sealed class ShutdownParticipants
{
    private readonly Lock _stateLock = new();
    private readonly List<Func<Task>> _shutdowns = [];
    private Task? _shutdown;

    public void Register(Func<Task> shutdown)
    {
        lock (_stateLock)
        {
            if (_shutdown is not null)
            {
                throw new InvalidOperationException("Runtime shutdown has already started.");
            }

            _shutdowns.Add(shutdown);
        }
    }

    public Task ShutdownAsync()
    {
        lock (_stateLock)
        {
            if (_shutdown is not null)
            {
                return _shutdown;
            }

            return _shutdown = ShutdownSequence.RunConcurrentlyAsync(_shutdowns.ToArray());
        }
    }
}

internal sealed class RuntimeScopeWorkTracker : IDisposable
{
    private readonly Lock _stateLock = new();
    private readonly HashSet<Task> _workers = [];
    private readonly CancellationTokenSource _shutdownCts = new();
    private Task? _shutdown;
    private bool _closed;
    private int _disposed;

    public bool IsClosed => Volatile.Read(ref _closed);

    public bool TryRun(Func<CancellationToken, Task> work, out Task worker)
    {
        lock (_stateLock)
        {
            if (_closed)
            {
                worker = Task.CompletedTask;
                return false;
            }

            worker = Task.Run(() => work(_shutdownCts.Token));
            Track(worker);
            return true;
        }
    }

    public bool TryRun<T>(Func<CancellationToken, Task<T>> work, out Task<T> worker)
    {
        lock (_stateLock)
        {
            if (_closed)
            {
                worker = Task.FromCanceled<T>(new CancellationToken(true));
                return false;
            }

            worker = Task.Run(() => work(_shutdownCts.Token));
            Track(worker);
            return true;
        }
    }

    public bool TryRun(Func<CancellationToken, Task> work, CancellationToken callerToken, out Task worker)
    {
        return TryRun(async shutdownToken =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, shutdownToken);
            await work(cancellation.Token).ConfigureAwait(false);
        }, out worker);
    }

    public bool TryRun<T>(Func<CancellationToken, Task<T>> work, CancellationToken callerToken, out Task<T> worker)
    {
        return TryRun(async shutdownToken =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, shutdownToken);
            return await work(cancellation.Token).ConfigureAwait(false);
        }, out worker);
    }

    public Task CancelWorkAsync() => _shutdownCts.CancelAsync();

    public Task ShutdownAsync()
    {
        lock (_stateLock)
        {
            _closed = true;
            if (_shutdown is null)
            {
                var workers = _workers.ToArray();
                _shutdown = Task.Run(() => ShutdownSequence.RunAsync(CancelWorkAsync,
                    () => Task.WhenAll(workers.Select(IgnoreShutdownCancellationAsync))));
            }

            return _shutdown;
        }
    }

    public Task WaitForIdleAsync()
    {
        lock (_stateLock)
        {
            return _workers.Count == 0 ? Task.CompletedTask : Task.WhenAll(_workers.ToArray());
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            ShutdownAsync().GetAwaiter().GetResult();
        }
        finally
        {
            _shutdownCts.Dispose();
        }
    }

    private void Track(Task worker)
    {
        _workers.Add(worker);
        _ = RemoveWhenCompleteAsync(worker);
    }

    private async Task IgnoreShutdownCancellationAsync(Task worker)
    {
        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
        }
    }

    private async Task RemoveWhenCompleteAsync(Task worker)
    {
        await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_stateLock)
        {
            _workers.Remove(worker);
        }
    }
}