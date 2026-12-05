namespace LightlessSync.Utils;

public sealed class ValueProgress<T> : IProgress<T>
{
    private readonly Lock _lock = new();
    private T? _value;

    public T? Value
    {
        get
        {
            lock (_lock)
                return _value;
        }
        set
        {
            lock (_lock)
                _value = value;
        }
    }

    public void Report(T value) => Value = value;

    public void Clear() => Value = default;
}
