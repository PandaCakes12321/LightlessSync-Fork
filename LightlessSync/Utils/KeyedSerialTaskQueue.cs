namespace LightlessSync.Utils;

internal sealed class KeyedSerialTaskQueue<TKey, TItem> where TKey : notnull where TItem : class
{
    private readonly Dictionary<TKey, QueueState> _queues;
    private readonly Func<TItem, Task> _processor;
    private readonly Action<TItem, Exception> _failureHandler;
    private readonly Lock _sync = new();
    private readonly HashSet<Task> _processors = [];
    private Task? _completion;
    private volatile int _workCount;

    public KeyedSerialTaskQueue(
        Func<TItem, Task> processor,
        Action<TItem, Exception> failureHandler,
        IEqualityComparer<TKey>? comparer = null)
    {
        _processor = processor;
        _failureHandler = failureHandler;
        _queues = new(comparer);
    }

    public bool HasWork => _workCount > 0;

    /// <summary> accepts work unless completion has closed admission </summary>
    public bool Enqueue(TKey key, TItem item)
    {
        QueueState queue;
        bool startProcessor;
        lock (_sync)
        {
            if (_completion is not null)
                return false;

            startProcessor = !_queues.TryGetValue(key, out queue!);
            if (startProcessor)
                queue = RegisterProcessor(key, new Queue<TItem>());
            queue.Pending!.Enqueue(item);
            ++_workCount;
        }

        if (startProcessor)
            _ = ProcessAsync(key, queue);
        return true;
    }

    /// <summary> Lets the next item for this key start while the current processor remains tracked for shutdown. </summary>
    public void ReleaseCurrent(TKey key, TItem item)
    {
        QueueState? next = null;
        lock (_sync)
        {
            if (_completion is not null || !_queues.TryGetValue(key, out var queue)
                || !ReferenceEquals(queue.CurrentItem, item))
                return;

            // The old processor still accounts for its current item until it returns.
            Queue<TItem> pending = queue.Pending!;
            queue.Pending = null;
            if (pending.Count == 0)
                _queues.Remove(key);
            else
                next = RegisterProcessor(key, pending);
        }

        if (next is { } queued)
            ThreadPool.UnsafeQueueUserWorkItem(static state => _ = state.Queue.ProcessAsync(state.Key, state.Work),
                (Queue: this, Key: key, Work: queued), preferLocal: false);
    }

    /// <summary> closes admission and joins every accepted processor </summary>
    public Task CompleteAsync()
    {
        lock (_sync)
        {
            return _completion ??= Task.WhenAll(_processors);
        }
    }

    public RemovalResult RemovePending(Predicate<TItem> predicate)
    {
        List<TItem> running = [];
        List<TItem> pending = [];
        lock (_sync)
        {
            foreach (QueueState queue in _queues.Values)
            {
                if (queue.CurrentItem is { } current && predicate(current))
                    running.Add(current);

                Queue<TItem> items = queue.Pending!;
                int pendingCount = items.Count;
                for (int i = 0; i < pendingCount; i++)
                {
                    TItem item = items.Dequeue();
                    if (predicate(item))
                    {
                        pending.Add(item);
                        --_workCount;
                    }
                    else
                    {
                        items.Enqueue(item);
                    }
                }
            }
        }

        return new RemovalResult(running, pending);
    }

    private QueueState RegisterProcessor(TKey key, Queue<TItem> pending)
    {
        QueueState queue = new(pending);
        _queues[key] = queue;
        _processors.Add(queue.Completion.Task);
        return queue;
    }

    private async Task ProcessAsync(TKey key, QueueState queue)
    {
        while (TryTakeNext(key, queue, out TItem? item))
        {
            try
            {
                await _processor(item).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try
                {
                    _failureHandler(item, ex);
                }
                catch
                {
                    // keep later work moving if failure reporting also fails
                }
            }
        }
    }

    private bool TryTakeNext(TKey key, QueueState queue, out TItem item)
    {
        lock (_sync)
        {
            if (queue.CurrentItem is not null)
            {
                queue.CurrentItem = null;
                --_workCount;
            }

            if (queue.Pending is { } pending)
            {
                if (pending.TryDequeue(out item!))
                {
                    queue.CurrentItem = item;
                    return true;
                }
                _queues.Remove(key);
            }

            _processors.Remove(queue.Completion.Task);
            queue.Completion.SetResult();
        }
        item = default!;
        return false;
    }

    private sealed class QueueState(Queue<TItem> pending)
    {
        public Queue<TItem>? Pending { get; set; } = pending;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TItem? CurrentItem { get; set; }
    }

    public readonly record struct RemovalResult(
        IReadOnlyList<TItem> Running,
        IReadOnlyList<TItem> Pending);
}
