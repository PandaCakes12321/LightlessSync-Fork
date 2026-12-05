using LightlessSync.LightlessConfiguration.Configurations;
using System.Text.Json;

namespace LightlessSync.LightlessConfiguration;

public abstract class ConfigurationServiceBase<T> : IConfigService<T> where T : class, ILightlessConfiguration, new()
{
    private readonly CancellationTokenSource _watchCts = new();
    private readonly Task _watchTask;
    private DateTime _configLastWriteTime;
    private Lazy<T> _currentConfigInternal;
    private int _saveDefaultConfigPending;
    private bool _disposed = false;

    public event EventHandler? ConfigSave;
    public event EventHandler? ConfigReload;

    protected ConfigurationServiceBase(string configDirectory)
    {
        ConfigurationDirectory = configDirectory;
        _currentConfigInternal = LazyConfig();
        _watchTask = WatchForChangesAsync(_watchCts.Token);
    }

    public string ConfigurationDirectory { get; init; }
    public T Current
    {
        get
        {
            var current = ReadCurrent();
            if (Interlocked.Exchange(ref _saveDefaultConfigPending, 0) != 0)
            {
                Save();
            }

            return current;
        }
    }
    public abstract string ConfigurationName { get; }
    public string ConfigurationPath => Path.Combine(ConfigurationDirectory, ConfigurationName);

    internal T ReadCurrent() => Volatile.Read(ref _currentConfigInternal).Value;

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
        _configLastWriteTime = GetConfigLastWriteTime();
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _disposed) return;
        _disposed = true;
        _watchCts.Cancel();
        _watchTask.GetAwaiter().GetResult();
        _watchCts.Dispose();
    }

    protected T LoadConfig()
    {
        T? config = null;
        if (File.Exists(ConfigurationPath))
        {
            try
            {
                using var stream = OpenConfigReadStream(ConfigurationPath);
                config = JsonSerializer.Deserialize<T>(stream);
            }
            catch
            {
            }
        }

        config ??= AttemptToLoadBackup();
        if (config is null)
        {
            config = new T();
            Interlocked.Exchange(ref _saveDefaultConfigPending, 1);
        }

        _configLastWriteTime = GetConfigLastWriteTime();
        return config;
    }

    private T? AttemptToLoadBackup()
    {
        var configBackupFolder = Path.Join(ConfigurationDirectory, ConfigurationSaveService.BackupFolder);
        if (!Directory.Exists(configBackupFolder))
            return null;

        List<FileInfo> existingBackups;
        try
        {
            existingBackups = new DirectoryInfo(configBackupFolder)
                .EnumerateFiles(ConfigurationSaveService.GetBackupSearchPattern(ConfigurationName))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToList();
        }
        catch
        {
            return null;
        }

        foreach (var file in existingBackups)
        {
            T? config;
            try
            {
                using var stream = OpenConfigReadStream(file.FullName);
                config = JsonSerializer.Deserialize<T>(stream);
            }
            catch
            {
                TryDelete(file.FullName);
                continue;
            }

            if (config is null)
            {
                TryDelete(file.FullName);
                continue;
            }

            try { File.Copy(file.FullName, ConfigurationPath, true); }
            catch { }
            return config;
        }

        return null;
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch { }
    }

    private static FileStream OpenConfigReadStream(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);

    private async Task WatchForChangesAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);

                var lastWriteTime = GetConfigLastWriteTime();
                if (lastWriteTime != _configLastWriteTime)
                {
                    var reloaded = LazyConfig();
                    _ = reloaded.Value;
                    Volatile.Write(ref _currentConfigInternal, reloaded);
                    ConfigReload?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private DateTime GetConfigLastWriteTime()
    {
        try { return new FileInfo(ConfigurationPath).LastWriteTimeUtc; }
        catch { return DateTime.MinValue; }
    }


    private Lazy<T> LazyConfig()
    {
        _configLastWriteTime = GetConfigLastWriteTime();
        return new Lazy<T>(LoadConfig);
    }
}