using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Disposes PairHandlers after PairRuntimeController detaches them.</summary>
public sealed class PairRuntimeDisposalService(ILogger<PairRuntimeDisposalService> logger) : IDisposable
{
    private readonly ILogger<PairRuntimeDisposalService> _logger = logger;
    private readonly RuntimeScopeWorkTracker _workTracker = new();
    private readonly Lock _retentionLock = new();
    private readonly Dictionary<Task, Task> _retirements = [];
    private TaskCompletionSource? _gposeEnded;
    private bool _retentionClosed;

    internal void BeginGpose()
    {
        lock (_retentionLock)
        {
            if (!_retentionClosed)
                _gposeEnded ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal void EndGpose()
    {
        lock (_retentionLock)
        {
            _gposeEnded?.TrySetResult();
            _gposeEnded = null;
        }
    }

    internal async Task PrepareForUnloadAsync(PluginShutdownMode mode)
    {
        try
        {
            if (mode == PluginShutdownMode.LocalOnly)
                await _workTracker.CancelWorkAsync().ConfigureAwait(false);
        }
        finally
        {
            CloseAppearanceRetention();
        }
    }

    private void CloseAppearanceRetention()
    {
        lock (_retentionLock)
        {
            _retentionClosed = true;
            _gposeEnded?.TrySetResult();
            _gposeEnded = null;
        }
    }

    internal Task ScheduleAsync(
        string pairUid, string ident, Func<CancellationToken, Task, Task> disposeAsync,
        CancellationToken cancellationToken = default)
    {
        var retirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task appearanceRelease;
        lock (_retentionLock)
        {
            appearanceRelease = _gposeEnded?.Task ?? Task.CompletedTask;
            _retirements.Add(retirement.Task, appearanceRelease);
        }
        if (!_workTracker.TryRun(async cancellationToken =>
            {
                try
                {
                    await disposeAsync(cancellationToken, appearanceRelease).ConfigureAwait(false);
                    retirement.TrySetResult();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    retirement.TrySetCanceled(cancellationToken);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Failed to retire detached runtime for {uid} ({ident})", pairUid, ident);
                    retirement.TrySetException(exception);
                }
                finally
                {
                    lock (_retentionLock)
                        _retirements.Remove(retirement.Task);
                }
            }, cancellationToken, out _))
        {
            lock (_retentionLock)
                _retirements.Remove(retirement.Task);
            throw new InvalidOperationException("Pair runtime disposal admission is closed.");
        }

        return retirement.Task;
    }

    /// <summary>Stops accepting disposal jobs and waits for running jobs to finish.</summary>
    public Task ShutdownAsync()
    {
        CloseAppearanceRetention();
        return _workTracker.ShutdownAsync();
    }

    /// <summary> waits for runnable cleanup </summary>
    public Task WaitForIdleAsync()
    {
        lock (_retentionLock)
            return Task.WhenAll(_retirements.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key));
    }

    public void Dispose()
    {
        CloseAppearanceRetention();
        _workTracker.Dispose();
    }
}
