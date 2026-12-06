using LightlessSync.LightlessConfiguration.Configurations;
using System.Text.Json;

namespace LightlessSync.LightlessConfiguration;

public abstract class ConfigurationServiceBase<T> : IConfigService<T> where T : class, ILightlessConfiguration, new()
{
    private const long UnavailableWriteTime = -1;
    private const FileShare ConfigReadShare = FileShare.Read | FileShare.Delete;
    private static readonly long MissingWriteTime = DateTime.FromFileTimeUtc(0).Ticks;

    private readonly CancellationTokenSource _watchCts = new();
    private readonly Task _watchTask;
    private readonly long _initialWriteTime;
    private Lazy<ConfigSnapshot> _currentConfigInternal;
    private bool _disposed = false;

    private sealed class ConfigSnapshot(T value, long lastWriteTime, bool saveDefaults = false)
    {
        private int _saveDefaults = saveDefaults ? 1 : 0;
        public readonly T Config = value;
        public long LastWriteTime = lastWriteTime;

        public bool TakeDefaultSave()
            => Volatile.Read(ref _saveDefaults) != 0 && Interlocked.Exchange(ref _saveDefaults, 0) != 0;
    }

    public event EventHandler? ConfigSave;
    public event EventHandler? ConfigReload;

    protected ConfigurationServiceBase(string configDirectory)
    {
        ConfigurationDirectory = configDirectory;
        _initialWriteTime = GetConfigLastWriteTime();
        _currentConfigInternal = new(() => TryLoadConfig(GetConfigLastWriteTime()) ?? new(new T(), UnavailableWriteTime));
        _watchTask = WatchForChangesAsync(_watchCts.Token);
    }

    public string ConfigurationDirectory { get; init; }
    public T Current
    {
        get
        {
            ConfigSnapshot current = Volatile.Read(ref _currentConfigInternal).Value;
            if (current.TakeDefaultSave())
            {
                Save();
            }

            return current.Config;
        }
    }
    public abstract string ConfigurationName { get; }
    public string ConfigurationPath => Path.Combine(ConfigurationDirectory, ConfigurationName);

    internal T ReadCurrent() => Volatile.Read(ref _currentConfigInternal).Value.Config;

    T? IConfigService<T>.GetForSave()
    {
        ConfigSnapshot current = Volatile.Read(ref _currentConfigInternal).Value;
        long lastWriteTime = Volatile.Read(ref current.LastWriteTime);
        return lastWriteTime != UnavailableWriteTime && lastWriteTime == GetConfigLastWriteTime(requireReadAccess: true)
            ? current.Config
            : null;
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    public void Save()
    {
        ConfigSave?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateLastWriteTime()
    {
        Lazy<ConfigSnapshot> current = Volatile.Read(ref _currentConfigInternal);
        if (current.IsValueCreated && Volatile.Read(ref current.Value.LastWriteTime) != UnavailableWriteTime)
            Volatile.Write(ref current.Value.LastWriteTime, GetConfigLastWriteTime());
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _disposed) return;
        _disposed = true;
        _watchCts.Cancel();
        _watchTask.GetAwaiter().GetResult();
        _watchCts.Dispose();
    }

    private ConfigSnapshot? TryLoadConfig(long lastWriteTime)
    {
        if (lastWriteTime == UnavailableWriteTime)
            return null;

        try
        {
            (T? config, _) = ReadConfigFile(ConfigurationPath);
            if (config is not null)
                return new(config, lastWriteTime);

            if (FindBackup() is not { } backup)
                return new(new T(), lastWriteTime, saveDefaults: true);

            // The primary may have been replaced while reading the backup.
            if (GetConfigLastWriteTime() != lastWriteTime)
                return null;

            try
            {
                File.Copy(backup.Path, ConfigurationPath, true);
                lastWriteTime = GetConfigLastWriteTime();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return new(backup.Config, lastWriteTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private (T Config, string Path)? FindBackup()
    {
        string configBackupFolder = Path.Join(ConfigurationDirectory, ConfigurationSaveService.BackupFolder);
        try
        {
            foreach (FileInfo file in ConfigurationSaveService.EnumerateBackups(configBackupFolder, ConfigurationName))
            {
                (T? config, bool invalid) = ReadConfigFile(file.FullName);
                if (config is not null)
                    return (config, file.FullName);

                if (invalid)
                    TryDelete(file.FullName);
            }
        }
        catch (DirectoryNotFoundException) { }

        return default;
    }

    private static (T? Config, bool Invalid) ReadConfigFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, ConfigReadShare,
                64 * 1024, FileOptions.SequentialScan);
            T? config = JsonSerializer.Deserialize<T>(stream);
            return (config, config is null);
        }
        catch (JsonException)
        {
            return (null, true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch { }
    }

    private async Task WatchForChangesAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);

                long lastWriteTime = GetConfigLastWriteTime();
                Lazy<ConfigSnapshot> current = Volatile.Read(ref _currentConfigInternal);
                bool loaded = current.IsValueCreated;
                if (lastWriteTime == (loaded ? Volatile.Read(ref current.Value.LastWriteTime) : _initialWriteTime))
                    continue;

                if (loaded)
                {
                    ConfigSnapshot? reloaded = TryLoadConfig(lastWriteTime);
                    if (reloaded is null)
                        continue;

                    Volatile.Write(ref _currentConfigInternal, new Lazy<ConfigSnapshot>(reloaded));
                }
                else if (Volatile.Read(ref current.Value.LastWriteTime) == UnavailableWriteTime)
                {
                    continue;
                }

                ConfigReload?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private long GetConfigLastWriteTime(bool requireReadAccess = false)
    {
        try
        {
            string path = ConfigurationPath;
            if (!requireReadAccess)
                return File.GetLastWriteTimeUtc(path).Ticks;

            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, ConfigReadShare);
            return File.GetLastWriteTimeUtc(handle).Ticks;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return MissingWriteTime; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return UnavailableWriteTime; }
    }
}