using System.Collections.Concurrent;

namespace LightlessSync.Utils;

public sealed class TaskRegistry<HandleType> where HandleType : notnull
{
    private readonly ConcurrentDictionary<HandleType, Lazy<Task>> _activeTasks;

    public TaskRegistry() : this(EqualityComparer<HandleType>.Default) { }

    public TaskRegistry(IEqualityComparer<HandleType> comparer)
    {
        _activeTasks = new(comparer);
    }

    public Task GetOrStart(HandleType handle, Func<Task> taskFactory)
    {
        Lazy<Task> entry = _activeTasks.GetOrAdd(handle,
            static (key, state) => state.Registry.CreateEntry(key, state.Factory),
            (Registry: this, Factory: taskFactory));
        return entry.Value;
    }

    public Task<T> GetOrStart<T>(HandleType handle, Func<Task<T>> taskFactory)
    {
        Lazy<Task> entry = _activeTasks.GetOrAdd(handle,
            static (key, state) => state.Registry.CreateEntry(key, state.Factory),
            (Registry: this, Factory: taskFactory));
        return (Task<T>)entry.Value;
    }

    public bool TryGetExisting(HandleType handle, out Task task)
    {
        if (_activeTasks.TryGetValue(handle, out Lazy<Task>? entry))
        {
            task = entry.Value;
            if (!task.IsCompleted)
            {
                return true;
            }
        }

        task = Task.CompletedTask;
        return false;
    }

    public IReadOnlyList<Task> GetExistingTasks(Func<HandleType, bool> matches)
    {
        List<Task> tasks = [];
        foreach (HandleType handle in _activeTasks.Keys)
        {
            if (matches(handle) && TryGetExisting(handle, out Task task))
                tasks.Add(task);
        }

        return tasks;
    }

    private Lazy<Task> CreateEntry(HandleType handle, Func<Task> taskFactory)
    {
        Lazy<Task> entry = null!;
        entry = new Lazy<Task>(() => ExecuteAndRemove(handle, entry, taskFactory), LazyThreadSafetyMode.ExecutionAndPublication);
        return entry;
    }

    private Lazy<Task> CreateEntry<T>(HandleType handle, Func<Task<T>> taskFactory)
    {
        Lazy<Task> entry = null!;
        entry = new Lazy<Task>(() => ExecuteAndRemove(handle, entry, taskFactory), LazyThreadSafetyMode.ExecutionAndPublication);
        return entry;
    }

    private async Task ExecuteAndRemove(HandleType handle, Lazy<Task> entry, Func<Task> taskFactory)
    {
        try
        {
            await taskFactory().ConfigureAwait(false);
        }
        finally
        {
            _activeTasks.TryRemove(new KeyValuePair<HandleType, Lazy<Task>>(handle, entry));
        }
    }

    private async Task<T> ExecuteAndRemove<T>(HandleType handle, Lazy<Task> entry, Func<Task<T>> taskFactory)
    {
        try
        {
            return await taskFactory().ConfigureAwait(false);
        }
        finally
        {
            _activeTasks.TryRemove(new KeyValuePair<HandleType, Lazy<Task>>(handle, entry));
        }
    }
}
