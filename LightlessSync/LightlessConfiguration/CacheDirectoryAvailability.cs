namespace LightlessSync.LightlessConfiguration;

internal sealed class CacheDirectoryAvailability
{
    private const int RefreshIntervalMs = 1000;
    private readonly Lock _lock = new();
    private string _path = string.Empty;
    private Task<bool>? _check;
    private bool _exists;
    private long _nextCheck;

    public bool IsAvailable(string path)
    {
        lock (_lock)
        {
            long now = Environment.TickCount64;
            if (!string.Equals(_path, path, StringComparison.Ordinal))
                SetResult(path, false, 0);
            if (string.IsNullOrEmpty(path))
                return false;
            if (_check is { IsCompletedSuccessfully: true } completed)
                SetResult(path, completed.Result, now + RefreshIntervalMs);
            if (_check is null && now >= _nextCheck)
                _check = CheckAsync(path);
            return _exists;
        }
    }

    public void Record(string path, bool exists)
    {
        lock (_lock)
            SetResult(path, exists, Environment.TickCount64 + RefreshIntervalMs);
    }

    private void SetResult(string path, bool exists, long nextCheck)
    {
        _path = path;
        _exists = exists;
        _check = null;
        _nextCheck = nextCheck;
    }

    private static Task<bool> CheckAsync(string path) => Task.Run(() => Directory.Exists(path));
}
