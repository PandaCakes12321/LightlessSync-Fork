using System.Runtime.ExceptionServices;

namespace LightlessSync.WebAPI.Files;

internal sealed class ProgressiveDownloadPipeline
{
    private readonly ProgressiveFileReadStream _stream;
    private readonly CancellationTokenSource _cancellationTokenSource;
    private readonly Task _consumerTask;
    private ExceptionDispatchInfo? _consumerFailure;
    private Exception? _producerFailure;
    private int _finished;

    public ProgressiveDownloadPipeline(
        string path,
        long availableLength,
        Func<ProgressiveFileReadStream, CancellationToken, Task> consumer,
        Func<CancellationToken, ValueTask<IAsyncDisposable>> acquireContext,
        CancellationToken token,
        int recentByteCapacity = 0,
        Task<bool>? shouldConsume = null)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(acquireContext);

        var stream = new ProgressiveFileReadStream(path, availableLength, recentByteCapacity);
        try
        {
            _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token);
            _stream = stream;
            TransferToken = _cancellationTokenSource.Token;
            _consumerTask = ConsumeAsync(consumer, acquireContext, shouldConsume);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public CancellationToken TransferToken { get; }

    public bool WouldUnblockReader(long availableLength) => _stream.WouldUnblockReader(availableLength);

    public bool IsWaitingBeyond(long availableLength) => _stream.IsWaitingBeyond(availableLength);

    public void Publish(long availableLength, ReadOnlySpan<byte> appended = default)
    {
        Volatile.Read(ref _consumerFailure)?.Throw();
        _stream.AdvanceTo(availableLength, appended);
    }

    public Task CompleteAsync()
    {
        BeginFinish();
        _stream.Complete();
        return FinishAsync();
    }

    public async Task AbortAsync(Exception producerFailure)
    {
        ArgumentNullException.ThrowIfNull(producerFailure);

        BeginFinish();
        Volatile.Write(ref _producerFailure, producerFailure);
        _stream.Complete(producerFailure);
        await _cancellationTokenSource.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await FinishAsync(aborting: true).ConfigureAwait(false);
    }

    private async Task ConsumeAsync(
        Func<ProgressiveFileReadStream, CancellationToken, Task> consumer,
        Func<CancellationToken, ValueTask<IAsyncDisposable>> acquireContext,
        Task<bool>? shouldConsume)
    {
        try
        {
            await using (_stream.ConfigureAwait(false))
            {
                if (shouldConsume is not null && !await shouldConsume.WaitAsync(TransferToken).ConfigureAwait(false))
                    return;

                _stream.OwnReadContext(await acquireContext(TransferToken).ConfigureAwait(false));
                await consumer(_stream, TransferToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            var producerFailure = Volatile.Read(ref _producerFailure);
            if (producerFailure is null
                || (!ReferenceEquals(ex, producerFailure) && ex is not OperationCanceledException))
            {
                Volatile.Write(ref _consumerFailure, ExceptionDispatchInfo.Capture(ex));
            }

            await _cancellationTokenSource.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    private async Task FinishAsync(bool aborting = false)
    {
        using var cancellation = _cancellationTokenSource;
        await _consumerTask.ConfigureAwait(aborting ? ConfigureAwaitOptions.SuppressThrowing : ConfigureAwaitOptions.None);

        if (aborting)
            _consumerFailure?.Throw();
    }

    private void BeginFinish()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
            throw new InvalidOperationException("The progressive download pipeline is already complete.");
    }
}
