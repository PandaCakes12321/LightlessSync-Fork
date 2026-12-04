using LightlessSync.WebAPI.Files.Models;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace LightlessSync.WebAPI.Files;

public readonly record struct DownloadClaim(bool IsOwner, Task<DownloadExecutionResult> Completion)
{
    internal FileDownloadDeduplicator.Operation? Operation { get; init; }
    internal bool IsRetiring { get; init; }
    internal CancellationToken WorkToken => Operation?.WorkToken ?? CancellationToken.None;
}

public sealed class FileDownloadDeduplicator
{
    private readonly ConcurrentDictionary<string, Operation> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public DownloadClaim Claim(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return new DownloadClaim(false, Task.FromResult(DownloadExecutionResult.Completed));
        }

        Operation? created = null;
        var operation = _inFlight.GetOrAdd(hash,
            static (_, state) => state[0] = new(),
            new Span<Operation?>(ref created));
        return new DownloadClaim(ReferenceEquals(operation, created), operation.Completion)
        {
            Operation = operation
        };
    }

    internal DownloadClaim Claim(string hash, Demand demand)
    {
        var claim = Claim(hash);
        if (claim.Operation is not { } operation)
            return claim;
        if (!claim.IsOwner && !operation.TryRetain())
            return claim with { IsRetiring = true };
        demand.Add(operation, claim.IsOwner);
        return claim;
    }

    internal async Task<DownloadClaim> ClaimAfterRetirementAsync(string hash, Demand demand, DownloadClaim claim)
    {
        while (claim.IsRetiring)
        {
            var result = await claim.Completion.WaitAsync(demand.Token).ConfigureAwait(false);
            if (result.NoFailureRecorded)
                break;

            demand.Token.ThrowIfCancellationRequested();
            claim = Claim(hash, demand);
        }
        return claim;
    }

    internal static ValueTask<(DownloadExecutionFailureKind Failure, int Count)> WaitForSharedAsync(
        List<Task<DownloadExecutionResult>> downloads, CancellationToken token)
    {
        (DownloadExecutionFailureKind Failure, int Count) summary = default;
        var completedPrefix = summary;
        int firstPending = -1;
        for (int i = 0; i < downloads.Count; ++i)
        {
            var task = downloads[i];
            if (task.IsCompletedSuccessfully)
            {
                CountOutcome(task.Result, ref summary);
                continue;
            }

            if (firstPending >= 0)
                return WaitForGroupAsync(Task.WhenAll<DownloadExecutionResult>(CollectionsMarshal.AsSpan(downloads)[firstPending..]),
                    completedPrefix, token);

            completedPrefix = summary;
            firstPending = i;
        }

        return firstPending < 0 ? ValueTask.FromResult(summary) : WaitForOneAsync(downloads[firstPending], summary, token);

        static async ValueTask<(DownloadExecutionFailureKind Failure, int Count)> WaitForOneAsync(
            Task<DownloadExecutionResult> pending, (DownloadExecutionFailureKind Failure, int Count) summary, CancellationToken token)
        {
            CountOutcome(await pending.WaitAsync(token).ConfigureAwait(false), ref summary);
            return summary;
        }

        static async ValueTask<(DownloadExecutionFailureKind Failure, int Count)> WaitForGroupAsync(
            Task<DownloadExecutionResult[]> pending, (DownloadExecutionFailureKind Failure, int Count) summary, CancellationToken token)
        {
            foreach (var result in await pending.WaitAsync(token).ConfigureAwait(false))
                CountOutcome(result, ref summary);
            return summary;
        }

        static void CountOutcome(DownloadExecutionResult result, ref (DownloadExecutionFailureKind Failure, int Count) summary)
        {
            if (!result.NoFailureRecorded)
                ++summary.Count;
            if (result.FailureKind > summary.Failure)
                summary.Failure = result.FailureKind;
        }
    }

    public void Complete(string hash, DownloadClaim claim, DownloadExecutionResult result)
    {
        if (string.IsNullOrWhiteSpace(hash) || !claim.IsOwner || claim.Operation is not { } operation)
        {
            return;
        }

        if (_inFlight.TryRemove(new KeyValuePair<string, Operation>(hash, operation)))
        {
            operation.Finish(result);
        }
    }

    internal sealed class Demand(CancellationToken token) : IDisposable
    {
        private readonly Lock _sync = new();
        private List<(Operation Operation, bool OwnsWork)>? _operations = [];
        internal CancellationToken Token { get; } = token;

        internal void Add(Operation operation, bool ownsWork)
        {
            lock (_sync)
            {
                if (_operations is { } operations)
                {
                    operations.Add((operation, ownsWork));
                    return;
                }
            }
            operation.Release();
        }

        public void Dispose() => Release();

        internal bool Release()
        {
            List<(Operation Operation, bool OwnsWork)>? operations;
            lock (_sync)
            {
                operations = _operations;
                _operations = null;
            }
            bool sharedWorkContinues = false;
            if (operations is not null)
                foreach (var (operation, ownsWork) in operations)
                    sharedWorkContinues |= operation.Release() && ownsWork;
            return sharedWorkContinues;
        }
    }

    internal sealed class Operation
    {
        private readonly Lock _sync = new();
        private readonly TaskCompletionSource<DownloadExecutionResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? _work;
        private Task? _stopping;
        private BatchLifetime? _batch;
        private int _viewers = 1;
        private bool _finished;

        internal Task<DownloadExecutionResult> Completion => _completion.Task;

        internal CancellationToken WorkToken
        {
            get
            {
                lock (_sync)
                    return _finished || _viewers == 0 ? new(true) : (_work ??= new()).Token;
            }
        }

        internal bool TryRetain()
        {
            lock (_sync)
            {
                if (_finished || _viewers == 0)
                    return false;
                ++_viewers;
                return true;
            }
        }

        internal bool Release()
        {
            lock (_sync)
            {
                if (_finished) return false;
                if (--_viewers != 0) return true;
                _stopping = _work?.CancelAsync();
                _batch?.FileRetired(finished: false, wasNeeded: true);
                return false;
            }
        }

        internal void JoinBatch(BatchLifetime batch)
        {
            lock (_sync)
            {
                _batch = batch;
                if (_viewers == 0)
                    batch.FileRetired(finished: false, wasNeeded: true);
            }
        }

        internal void Finish(DownloadExecutionResult result)
        {
            CancellationTokenSource? source;
            Task? stopping;
            lock (_sync)
            {
                _finished = true;
                source = _work;
                _work = null;
                stopping = _stopping;
                _batch?.FileRetired(finished: true, wasNeeded: _viewers != 0);
                _batch = null;
            }

            if (source is not null)
            {
                if (stopping is null || stopping.IsCompletedSuccessfully)
                    source.Dispose();
                else
                    _ = DisposeAfterCancellationAsync(source, stopping);
            }
            _completion.TrySetResult(result);
        }

        private static async Task DisposeAfterCancellationAsync(CancellationTokenSource source, Task stopping)
        {
            await stopping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            source.Dispose();
        }
    }

    internal sealed class BatchLifetime(int fileCount) : IAsyncDisposable
    {
        private readonly Lock _sync = new();
        private readonly CancellationTokenSource _source = new();
        private int _needed = fileCount;
        private int _remaining = fileCount;
        private Task? _stopping;

        internal CancellationToken Token => _source.Token;

        internal void FileRetired(bool finished, bool wasNeeded)
        {
            lock (_sync)
            {
                if (finished) --_remaining;
                if (wasNeeded) --_needed;
                if (_needed == 0 && _remaining != 0)
                    _stopping ??= _source.CancelAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_stopping is { } stopping)
                await stopping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _source.Dispose();
        }
    }
}
