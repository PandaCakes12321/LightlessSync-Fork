using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.PlayerData.Services;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace LightlessSync;

internal class LightlessPlugin(
    ILogger<LightlessPlugin> logger,
    LightlessConfigService lightlessConfigService,
    ServerConfigurationManager serverConfigurationManager,
    DalamudUtilService dalamudUtil,
    FileCacheManager fileCacheManager,
    CharacterAnalyzer characterAnalyzer,
    PairManager pairManager,
    PairRuntimeDisposalService pairRuntimeDisposalService,
    TransientResourceManager transientResourceManager,
    IFramework framework,
    IServiceScopeFactory serviceScopeFactory,
    IUiBuilder uiBuilder,
    TitleScreenUi titleScreenUi,
    LightlessMediator mediator) : MediatorSubscriberBase(logger, mediator), IHostedService
{
    private static readonly Version MinimumStorageValidationVersion = new(3, 1, 0);

    private readonly WindowSystem _titleScreenWindowSystem = CreateTitleScreenWindowSystem(titleScreenUi);

    private readonly RuntimeScopeLifecycle<IServiceScope> _runtimeLifecycle = new(scope =>
        DisposeRuntimeScopeAsync(framework, scope, scope.ServiceProvider.GetRequiredService<ShutdownParticipants>()));

    private readonly Lock _uiRequestLock = new();
    private readonly Lock _terminalShutdownLock = new();
    private Task? _terminalShutdown;
    private UiOpenRequest? _pendingUiOpenRequest;
    private bool _titleScreenWindowSystemActive;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version!;
        Logger.LogInformation("Launching {name} {major}.{minor}.{build}", "Lightless Sync", version.Major, version.Minor,
            version.Build);
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(LightlessPlugin),
            Services.Events.EventSeverity.Informational,
            $"Starting Lightless Sync {version.Major}.{version.Minor}.{version.Build}")));

        Mediator.Subscribe<SwitchToMainUiMessage>(this, (_) => StartCharacterManager());
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => DalamudUtilOnLogIn());
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => DalamudUtilOnLogOut());

        UIColors.Initialize(lightlessConfigService);
        Mediator.StartQueueProcessing();

        uiBuilder.OpenConfigUi += OnOpenConfigUi;
        uiBuilder.OpenMainUi += OnOpenMainUi;
        uiBuilder.Draw += OnDrawTitleScreen;
        if (dalamudUtil.IsLoggedIn)
        {
            StartCharacterManager();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Logger.LogDebug("Halting LightlessPlugin");
        var terminalShutdown = PrepareForPluginUnloadAsync(PluginShutdownMode.LocalOnly, cancellationToken);
        Logger.LogDebug("Client logout");
        return ShutdownSequence.RunAsync(() =>
        {
            uiBuilder.OpenConfigUi -= OnOpenConfigUi;
            uiBuilder.OpenMainUi -= OnOpenMainUi;
            uiBuilder.Draw -= OnDrawTitleScreen;
            UnsubscribeAll();
            return Task.CompletedTask;
        }, () => terminalShutdown);
    }

    internal Task PrepareForPluginUnloadAsync(PluginShutdownMode shutdownMode, CancellationToken cancellationToken)
    {
        Logger.LogDebug("Preparing runtime scope for plugin unload");
        lock (_terminalShutdownLock)
        {
            return _terminalShutdown ??= BeginTerminalShutdown(shutdownMode, cancellationToken);
        }
    }

    internal Task PrepareForPluginUnloadAsync()
    {
        return PrepareForPluginUnloadAsync(PluginShutdownMode.LocalOnly, CancellationToken.None);
    }

    private async Task ClearPairRuntimeStateAsync(PluginShutdownMode shutdownMode, CancellationToken cancellationToken)
    {
        try
        {
            await pairManager.ClearAllPairRuntimeDataAsync("plugin unload", shutdownMode, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning("External plugin unload cleanup was canceled");
        }
    }

    private void CheckVersion()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        var currentVersion = ver == null ? new Version(0, 0, 0) : NormalizeVersion(ver);
        var currentVersionText = FormatVersion(currentVersion);
        var minimumValidationVersionText = FormatVersion(MinimumStorageValidationVersion);
        var lastSeen = lightlessConfigService.Current.LastSeenVersion ?? string.Empty;
        var lastValidated = lightlessConfigService.Current.LastValidatedVersion ?? string.Empty;
        var skippedValidation = lightlessConfigService.Current.SkippedInitialValidation;
        Logger.LogInformation("Last seen version: {lastSeen}, current version: {currentVersion}", lastSeen,
            currentVersionText);
        Logger.LogInformation(
            "Last validated version: {lastValidated}, skipped validation: {skippedValidation}, minimum validation version: {minimumValidationVersion}",
            lastValidated, skippedValidation, minimumValidationVersionText);
        Logger.LogInformation("User has valid setup: {hasValidSetup}", lightlessConfigService.Current.HasValidSetup());
        Logger.LogInformation("Server has valid config: {hasValidConfig}", serverConfigurationManager.HasValidConfig());

        if (!lightlessConfigService.Current.HasValidSetup() || !serverConfigurationManager.HasValidConfig())
            return;

        if (ShouldPromptStorageValidation(lastValidated, skippedValidation, currentVersion))
        {
            Logger.LogInformation(
                "Storage validation is required for minimum version {minimumValidationVersion}, triggering storage validation",
                minimumValidationVersionText);
            Mediator.Publish(new StartStorageValidationMessage());
        }

        // Show update notes if version has changed and user has valid setup
        if (!string.Equals(lastSeen, currentVersionText, StringComparison.Ordinal))
        {
            Mediator.Publish(new UiToggleMessage(typeof(UpdateNotesUi)));
        }
    }

    private static bool ShouldPromptStorageValidation(string lastValidatedVersion, bool skippedValidation,
        Version currentVersion)
    {
        if (currentVersion.CompareTo(MinimumStorageValidationVersion) < 0)
        {
            return false;
        }

        return !TryParseVersion(lastValidatedVersion, out var validatedVersion)
            || validatedVersion.CompareTo(MinimumStorageValidationVersion) < 0
            || (skippedValidation && validatedVersion.CompareTo(currentVersion) != 0);
    }

    private static bool TryParseVersion(string versionText, out Version version)
    {
        if (Version.TryParse(versionText, out var parsed) && parsed != null)
        {
            version = NormalizeVersion(parsed);
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    private static Version NormalizeVersion(Version version)
    {
        return new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
    }

    private static string FormatVersion(Version version)
    {
        return $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }

    private void DalamudUtilOnLogIn()
    {
        Logger.LogDebug("Client login");
        titleScreenUi.IsOpen = false;
        StartCharacterManager();
    }

    private void DalamudUtilOnLogOut()
    {
        Logger.LogDebug("Client logout");
        pairRuntimeDisposalService.EndGpose();
        _ = ObserveRuntimeShutdownAsync(BeginRuntimeShutdown(false));
    }

    private void OnOpenConfigUi()
    {
        OpenUi(UiOpenRequest.Config);
    }

    private void OnOpenMainUi()
    {
        OpenUi(UiOpenRequest.Main);
    }

    private void OpenUi(UiOpenRequest request)
    {
        if (!dalamudUtil.IsLoggedIn)
        {
            lock (_uiRequestLock)
            {
                _pendingUiOpenRequest = null;
            }

            ToggleTitleScreenUi();
            return;
        }

        lock (_uiRequestLock)
        {
            _pendingUiOpenRequest = request;
        }

        if (_runtimeLifecycle.TryUseCurrent(OpenPendingUi))
        {
            return;
        }

        StartCharacterManager();
    }

    private void OnDrawTitleScreen()
    {
        if (_titleScreenWindowSystemActive)
        {
            _titleScreenWindowSystem.Draw();
        }
    }

    private void ToggleTitleScreenUi()
    {
        _titleScreenWindowSystemActive = true;
        titleScreenUi.Toggle();
    }

    private void StartCharacterManager()
    {
        if (!dalamudUtil.IsLoggedIn)
        {
            return;
        }

        var kind = HasValidRuntimeSetup() ? RuntimeScopeKind.Full : RuntimeScopeKind.UiOnly;
        _runtimeLifecycle.TryStartLaunch(kind, WaitForPlayerAndLaunchCharacterManager, out _);
    }

    private async Task WaitForPlayerAndLaunchCharacterManager(RuntimeScopeLaunchContext launchContext)
    {
        IServiceScope? newScope = null;
        ShutdownParticipants? shutdownParticipants = null;
        var cancellationToken = launchContext.CancellationToken;
        try
        {
            if (!CanContinueRuntimeLaunch(launchContext))
            {
                return;
            }

            while (!await dalamudUtil.GetIsPlayerPresentAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            Logger.LogDebug("Launching Managers");
            await fileCacheManager.WaitForInitializationAsync(cancellationToken).ConfigureAwait(false);
            if (!CanContinueRuntimeLaunch(launchContext))
            {
                return;
            }

            newScope = serviceScopeFactory.CreateScope();
            var serviceProvider = newScope.ServiceProvider;
            shutdownParticipants = serviceProvider.GetRequiredService<ShutdownParticipants>();
            serviceProvider.GetRequiredService<UiService>();
            serviceProvider.GetRequiredService<CommandManagerService>();
            if (launchContext.Kind == RuntimeScopeKind.Full)
            {
                serviceProvider.GetRequiredService<TransientResourceManager>();
                serviceProvider.GetRequiredService<CacheCreationService>();
                serviceProvider.GetRequiredService<VisibleUserDataDistributor>();
                serviceProvider.GetRequiredService<NotificationService>();
                serviceProvider.GetRequiredService<NameplateService>();
            }

            if (!CanContinueRuntimeLaunch(launchContext) || !_runtimeLifecycle.TryPublish(launchContext, newScope))
            {
                return;
            }

            newScope = null;
            _runtimeLifecycle.TryUseCurrent(OpenPendingUi);

            if (launchContext.Kind == RuntimeScopeKind.UiOnly)
            {
                Mediator.Publish(new SwitchToIntroUiMessage());
                return;
            }

            CheckVersion();

#if !DEBUG
            if (lightlessConfigService.Current.LogLevel != LogLevel.Information)
            {
                Mediator.Publish(
                    new NotificationMessage(
                        "Abnormal Log Level",
                        $"Your log level is set to '{lightlessConfigService.Current.LogLevel}' which is not recommended for normal usage. Set it to '{LogLevel.Information}' in \"Lightless Settings -> Debug\" unless instructed otherwise.",
                        LightlessConfiguration.Models.NotificationType.Error,
                        TimeSpan.FromSeconds(15000)
                    )
                );
            }
#endif
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogDebug("Runtime manager launch cancelled");
        }
        catch (Exception ex)
        {
            Logger.LogCritical(ex, "Error during launch of managers");
        }
        finally
        {
            if (newScope is not null)
            {
                await DisposeRuntimeScopeAsync(framework, newScope, shutdownParticipants).ConfigureAwait(false);
            }
        }
    }

    private bool CanContinueRuntimeLaunch(RuntimeScopeLaunchContext launchContext)
    {
        return dalamudUtil.IsLoggedIn && !launchContext.CancellationToken.IsCancellationRequested;
    }

    private void OpenPendingUi(IServiceScope runtimeScope)
    {
        UiOpenRequest? pendingUiOpenRequest;
        lock (_uiRequestLock)
        {
            pendingUiOpenRequest = _pendingUiOpenRequest;
            _pendingUiOpenRequest = null;
        }

        if (!pendingUiOpenRequest.HasValue)
        {
            return;
        }

        OpenUi(runtimeScope.ServiceProvider.GetRequiredService<UiService>(), pendingUiOpenRequest.Value);
    }

    private Task BeginRuntimeShutdown(bool terminal)
    {
        var transition = _runtimeLifecycle.BeginShutdown(terminal);
        lock (_uiRequestLock)
        {
            _pendingUiOpenRequest = null;
        }

        return transition;
    }

    private Task BeginTerminalShutdown(PluginShutdownMode shutdownMode, CancellationToken cancellationToken)
    {
        var prepareRetirements = pairRuntimeDisposalService.PrepareForUnloadAsync(shutdownMode);
        var runtimeActivationShutdown = pairManager.CloseRuntimeActivationAdmissionAsync();
        var runtimeShutdown = BeginRuntimeShutdown(true);
        // Stop services in dependency order, but still run later cleanup if an earlier step fails.
        return ShutdownSequence.RunAsync(() => prepareRetirements, () => runtimeActivationShutdown, () => runtimeShutdown,
            () => ClearPairRuntimeStateAsync(shutdownMode, cancellationToken), characterAnalyzer.ShutdownAsync,
            pairRuntimeDisposalService.ShutdownAsync, transientResourceManager.ShutdownAsync);
    }

    private async Task ObserveRuntimeShutdownAsync(Task shutdownTask)
    {
        try
        {
            await shutdownTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "Runtime scope shutdown failed");
        }
    }

    private static Task DisposeRuntimeScopeAsync(IFramework framework, IServiceScope runtimeScope,
        ShutdownParticipants? shutdownParticipants)
    {
        return ShutdownSequence.RunAsync(shutdownParticipants is null ? null : shutdownParticipants.ShutdownAsync,
            () => FrameworkThreadUtility.RunDuringShutdownAsync(framework, runtimeScope.Dispose));
    }

    private bool HasValidRuntimeSetup()
    {
        return lightlessConfigService.Current.HasValidSetup() && serverConfigurationManager.HasValidConfig();
    }

    private static WindowSystem CreateTitleScreenWindowSystem(TitleScreenUi titleScreenUi)
    {
        var windowSystem = new WindowSystem("LightlessTitleScreen");
        windowSystem.AddWindow(titleScreenUi);
        return windowSystem;
    }

    private static void OpenUi(UiService uiService, UiOpenRequest request)
    {
        if (request == UiOpenRequest.Config)
        {
            uiService.ToggleUi();
        }
        else
        {
            uiService.ToggleMainUi();
        }
    }

    private enum UiOpenRequest
    {
        Config,
        Main,
    }
}
