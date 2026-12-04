using Dalamud.Plugin.Services;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OtterTex;
using System.Runtime.ExceptionServices;

namespace LightlessSync;

internal sealed class PluginLifecycle(PluginHostDependencies dependencies, IGameLifecycle gameLifecycle) : IAsyncDisposable
{
    private const int TraceFileRetentionCount = 9;
    private static readonly TimeSpan ExternalCleanupTimeout = TimeSpan.FromSeconds(30);

    private readonly ShutdownParticipants _terminalShutdown = new();
    private LightlessConfigService? _mainConfig;
    private IHost? _host;
    private int _disposeStarted;
    private bool _hostStartRequested;
    private bool _hostStarted;
    private bool _nativeModulesInitialized;

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Ignore Dalamud's cancellation deadline. Unfortunately they only give us 60s to load, and it seems to be
        // shared with every other plugin loading at the same time. In some logs I've looked into, we don't even
        // begin executing our own code until ~50s+ into the 60s deadline.
        // Startup still stops early if the game itself is closing.
        CancellationToken startupToken = gameLifecycle.GameShuttingDownToken;
        var timings = new PhaseTimings(TimeProvider.System);
        Task configLoad = Task.CompletedTask;

        try
        {
            InitializeNativeModules();
            timings.CompletePhase("native initialization");
            var traceDirectory = EnsureTraceDirectory();
            await CleanupOldTraceFilesAsync(traceDirectory, startupToken).ConfigureAwait(false);
            timings.CompletePhase("trace cleanup");

            _mainConfig = new LightlessConfigService(dependencies.PluginInterface.ConfigDirectory.FullName);
            configLoad = Task.Run(_mainConfig.ReadCurrent, startupToken);
            _host = PluginHostFactory.Build(traceDirectory, dependencies, _terminalShutdown, _mainConfig);
            MainStyle.Init(_mainConfig, _host.Services.GetRequiredService<UiThemeConfigService>());
            timings.CompletePhase("host build");

            // Construct CharacterSyncAlgebra now to validate field registration.
            // Its constructor does not initialize plugins or file transfers.
            _ = _host.Services.GetRequiredService<CharacterSyncAlgebra>();
            timings.CompletePhase("schema validation");
            await configLoad.ConfigureAwait(false);
            timings.CompletePhase("config wait");

            _hostStartRequested = true;
            await _host.StartAsync(startupToken).ConfigureAwait(false);
            _hostStarted = true;
            timings.CompletePhase("host start");

            _host.Services.GetRequiredService<ILogger<PluginLifecycle>>().LogInformation(
                "Plugin startup completed in {totalMs:0.###} ms: {phases}", timings.Total.TotalMilliseconds, timings.FormatSummary());
        }
        catch
        {
            // The host can fail to build while the config worker is still reading.
            await configLoad.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try
            {
                await DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // keep the original load failure
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        await ShutdownSequence.RunAsync(_hostStarted && _host is not null ? (Func<Task>)PreparePluginForUnloadAsync : null,
                () => _hostStartRequested && _host is not null ? _host.StopAsync() : Task.CompletedTask,
                _terminalShutdown.ShutdownAsync,
                () => FrameworkThreadUtility.RunDuringShutdownAsync(dependencies.Framework, () => _host?.Dispose()), () =>
                {
                    _mainConfig?.Dispose();
                    return Task.CompletedTask;
                }, () =>
                {
                    UnloadNativeModules();
                    return Task.CompletedTask;
                })
            .ConfigureAwait(false);
    }

    private void InitializeNativeModules()
    {
        if (_nativeModulesInitialized)
        {
            return;
        }

        var pluginDirectory = dependencies.PluginInterface.AssemblyLocation.DirectoryName ??
                              throw new InvalidOperationException("plugin assembly directory is unavailable");
        _nativeModulesInitialized = true;
        NativeDll.Initialize(pluginDirectory);
        Bc7FNativeModule.Initialize(pluginDirectory);
        Xubc7NativeModule.Initialize(pluginDirectory);
#if LIGHTLESS_TRACY
        TracyNative.Initialize(pluginDirectory);
#endif
    }

    private void UnloadNativeModules()
    {
        if (!_nativeModulesInitialized)
        {
            return;
        }

        _nativeModulesInitialized = false;
        Exception? failure = null;
#if LIGHTLESS_TRACY
        failure = CaptureFailure(failure, TracyNative.Unload);
#endif
        failure = CaptureFailure(failure, Xubc7NativeModule.Unload);
        failure = CaptureFailure(failure, Bc7FNativeModule.Unload);
        ThrowIfFailed(failure);
    }

    private async Task PreparePluginForUnloadAsync()
    {
        var plugin = _host!.Services.GetRequiredService<LightlessPlugin>();
        var shutdownMode = PluginShutdownModeResolver.Resolve(gameLifecycle, dependencies.Framework);
        if (shutdownMode == PluginShutdownMode.LocalOnly)
        {
            await plugin.PrepareForPluginUnloadAsync(shutdownMode, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        using var cleanupCancellation = CancellationTokenSource.CreateLinkedTokenSource(gameLifecycle.GameShuttingDownToken,
            gameLifecycle.DalamudUnloadingToken);
        cleanupCancellation.CancelAfter(ExternalCleanupTimeout);
        await plugin.PrepareForPluginUnloadAsync(shutdownMode, cleanupCancellation.Token).ConfigureAwait(false);
    }

    private string EnsureTraceDirectory()
    {
        var traceDirectory = Path.Join(dependencies.PluginInterface.ConfigDirectory.FullName, "tracelog");
        Directory.CreateDirectory(traceDirectory);
        return traceDirectory;
    }

    internal static Task CleanupOldTraceFilesAsync(string traceDirectory, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            try
            {
                foreach (var file in new DirectoryInfo(traceDirectory).EnumerateFiles()
                             .OrderByDescending(static file => file.LastWriteTimeUtc)
                             .Skip(TraceFileRetentionCount))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        file.Delete();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Leave locked traces for a later startup.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Trace retention must not prevent the plugin from starting.
            }
        }, cancellationToken);
    }

    private static Exception? CaptureFailure(Exception? failure, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        return failure;
    }

    private static void ThrowIfFailed(Exception? failure)
    {
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
