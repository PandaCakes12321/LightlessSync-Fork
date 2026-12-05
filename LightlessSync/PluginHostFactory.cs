using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.Networking.Http;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.FileCache;
using LightlessSync.Platform;
using LightlessSync.API.Routing;
using LightlessSync.WebAPI.Routing;
using LightlessSync.Interop;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.PlayerData.Services;
using LightlessSync.PlayerData.Sound;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.Chat;
#if LIGHTLESS_TRACY
using LightlessSync.Services.Diagnostics.Profiling;
#endif
using LightlessSync.Services.Events;
using LightlessSync.Services.Images;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.Notifications;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TemporarySync;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI;
using LightlessSync.UI.CommunityBoard;
using LightlessSync.UI.Components;
using LightlessSync.UI.Components.Popup;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Optimization.Rows;
using LightlessSync.UI.PairList;
using LightlessSync.UI.ServerInfoBar;
using LightlessSync.UI.Services;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NReco.Logging.File;
using System.Net;
using System.Net.Http.Headers;

namespace LightlessSync;

internal static class PluginHostFactory
{
    private static readonly ProductInfoHeaderValue UserAgent = new("LightlessSync",
        typeof(PluginHostFactory).Assembly.GetName().Version!.ToString(3));

    public static IHost Build(string traceDirectory, PluginHostDependencies dependencies,
        ShutdownParticipants terminalShutdown, LightlessConfigService mainConfig)
    {
        return new HostBuilder().UseContentRoot(mainConfig.ConfigurationDirectory)
            .UseDefaultServiceProvider(options =>
            {
                options.ValidateScopes = true;
                options.ValidateOnBuild = true;
            })
            .ConfigureLogging(logging => ConfigureLogging(logging, traceDirectory, dependencies))
            .ConfigureServices(services => ConfigureServices(services, dependencies, terminalShutdown, mainConfig))
            .Build();
    }

    private static void ConfigureLogging(ILoggingBuilder logging, string traceDirectory, PluginHostDependencies dependencies)
    {
        logging.ClearProviders();
        logging.AddDalamudLogging(dependencies.PluginLog, dependencies.GameData.HasModifiedGameDataFiles);
        logging.AddFile(Path.Combine(traceDirectory, $"lightless-trace-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.log"), options =>
        {
            options.Append = true;
            options.RollingFilesConvention = FileLoggerOptions.FileRollingConvention.Ascending;
            options.MinLevel = LogLevel.Trace;
            options.FileSizeLimitBytes = 50 * 1024 * 1024;
        });
        logging.SetMinimumLevel(LogLevel.Trace);
    }

    internal static void ConfigureServices(IServiceCollection services, PluginHostDependencies dependencies,
        ShutdownParticipants terminalShutdown, LightlessConfigService mainConfig)
    {
        var configDir = mainConfig.ConfigurationDirectory;

        // Core infrastructure
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new WindowSystem("LightlessSync"));
        services.AddSingleton<FileDialogManager>();
        services.AddSingleton(new Dalamud.Localization("LightlessSync.Localization.", string.Empty, useEmbedded: true));
        services.AddSingleton(dependencies.CommandManager);
        services.AddSingleton(dependencies.Framework);
        services.AddSingleton(dependencies.GameData);
        services.AddSingleton(dependencies.ObjectTable);
        services.AddSingleton(dependencies.ClientState);
        services.AddSingleton(dependencies.Condition);
        services.AddSingleton(dependencies.ChatGui);
        services.AddSingleton(dependencies.GameGui);
        services.AddSingleton(dependencies.DtrBar);
        services.AddSingleton(dependencies.TargetManager);
        services.AddSingleton(dependencies.NotificationManager);
        services.AddSingleton(dependencies.GameInteropProvider);
        services.AddSingleton(dependencies.GameConfig);
        services.AddSingleton(dependencies.AddonLifecycle);
        services.AddSingleton(dependencies.ContextMenu);
        services.AddSingleton(dependencies.SigScanner);
        services.AddSingleton(dependencies.PlayerState);
        services.AddSingleton(dependencies.PluginInterface);
        services.AddSingleton<IUiBuilder>(dependencies.PluginInterface.UiBuilder);
        services.AddSingleton(dependencies.TextureProvider);

        // Core singletons
        services.AddSingleton<LightlessMediator>();
        services.AddSingleton<IPlatformPaths>(_ => new PlatformPaths(Dalamud.Utility.Util.GetHostPlatform()));
        services.AddSingleton<IUnixCommandRunner, UnixCommandRunner>();
        services.AddSingleton<CacheFolderValidator>();
        services.AddSingleton<IPlatformFileSystem, PlatformFileSystem>();
        services.AddSingleton<FileCacheMutationService>();
        services.AddSingleton<CacheLeaseRegistry>();
        services.AddSingleton<FileCacheManager>();
        services.AddSingleton<StorageCapacityService>();
        services.AddSingleton<IManagedCachePathIdentitySource>(
            sp => sp.GetRequiredService<FileCacheManager>());
        services.AddSingleton<IManagedCachePathLeaseProvider, ManagedCachePathLeaseProvider>();
        services.AddSingleton<IManagedCacheFileStore, ManagedCacheFileStore>();
        services.AddSingleton<FileCacheIngestionService>();
        services.AddSingleton<CacheSizeTracker>();
        services.AddSingleton<ServerConfigurationManager>();
        services.AddSingleton<ApiConnectionSessionSource>();
        services.AddSingleton<IntonerLayoutCatalogService>();
        services.AddSingleton<IntonerLayoutPersonalLeaseRenewer>();
        services.AddSingleton<Services.OAuth.OAuth2TokenInspector>();
        services.AddSingleton<Services.OAuth.OAuth2CapabilityProbe>();
        services.AddSingleton<Services.OAuth.OAuth2SignInCoordinator>();
        services.AddSingleton<Services.OAuth.OAuth2UidDirectory>();
        services.AddSingleton<Services.OAuth.OAuth2StateService>();
        services.AddTransient<OAuth2StatusPanel>();
        services.AddSingleton<ProfileTagService>();
        services.AddSingleton(sp =>
        {
            var apiController = ActivatorUtilities.CreateInstance<ApiController>(sp);
            terminalShutdown.Register(() =>
                apiController.ShutdownAsync(ServerState.Disconnected, ConnectionDisconnectReason.PluginUnload));
            return apiController;
        });
        services.AddSingleton<PerformanceCollectorService>();
#if LIGHTLESS_TRACY
        services.AddSingleton<TracyProfilerService>();
#endif
        services.AddSingleton<NameplateUpdateHookService>();
        services.AddSingleton<CacheMonitor>();
        services.AddSingleton<HubFactory>();
        services.AddSingleton<FileUploadManager>();
        services.AddSingleton<FileTransferOrchestrator>();
        services.AddSingleton(sp =>
        {
            var plugin = ActivatorUtilities.CreateInstance<LightlessPlugin>(sp);
            terminalShutdown.Register(plugin.PrepareForPluginUnloadAsync);
            return plugin;
        });
        services.AddSingleton<TitleScreenUi>();
        services.AddSingleton<ImageAssetService>();
        services.AddSingleton<LightlessProfileManager>();
        services.AddSingleton<LightlessSync.Services.CommunityBoard.CommunityBoardManager>();
        services.AddSingleton<OptimizationQueueThresholdService>();
        services.AddSingleton<AssetReadinessService>();
        services.AddSingleton<TextureProcessingQueue>();
        services.AddSingleton<ModelProcessingQueue>();
        services.AddSingleton<TextureCompressionService>();
        services.AddSingleton<TextureProcessingMemory>();
        services.AddSingleton<Xubc7TextureDecodePipeline>();
        services.AddSingleton<TextureDerivedCacheService>();
        services.AddSingleton<TextureDownscaleService>();
        services.AddSingleton<TextureDownloadOptimizationService>();
        services.AddSingleton<MdlDecimationPipeline>();
        services.AddSingleton<ModelDecimationService>();
        services.AddSingleton<PairAssetResolutionScheduler>();
        services.AddSingleton<PairAssetResolver>();
        services.AddSingleton<PairAssetOptimizationScheduler>();
        services.AddSingleton<PairModAssetPreparerFactory>();
        services.AddSingleton<PairOptimizationService>();
        services.AddSingleton<PairOutboundDispatchRules>();
        services.AddSingleton<LocalCharacterDataSnapshotStore>();
        services.AddSingleton<IPairOutboundRecipientSource>(sp => sp.GetRequiredService<PairManager>());
        services.AddSingleton<IApiConnectionSessionSource>(sp => sp.GetRequiredService<ApiConnectionSessionSource>());
        services.AddSingleton<ILocalCharacterDataSnapshotProvider>(sp =>
            sp.GetRequiredService<LocalCharacterDataSnapshotStore>());
        services.AddSingleton<GameObjectHandlerFactory>();
        services.AddSingleton<LocalCapturePipeline>();
        services.AddSingleton<PlayerDataFactory>();
        services.AddSingleton<FileDownloadDeduplicator>();
        services.AddSingleton<ShardHealthTracker>();
        services.AddSingleton<DownloadSessionStats>();
        services.AddSingleton<DownloadDecodeLimiter>();
        services.AddSingleton<FileDownloadManager>();
        services.AddSingleton<IFileResourceDownloader, FileResourceDownloader>();
        services.AddSingleton<FileResourceMaterializer>();
        services.AddSingleton<PairProcessingLimiter>();
        services.AddSingleton<PapRebuildArtifactProcessScope>();
        services.AddSingleton<XivDataAnalyzer>();
        services.AddSingleton<CharacterAnalyzer>();
        services.AddSingleton<TokenProvider>();
        services.AddSingleton<ProfileMediaClient>();
        services.AddSingleton<PluginWarningNotificationService>();
        services.AddSingleton<ICompactorContext, PluginCompactorContext>();
        services.AddSingleton<ICompactionExecutor, ExternalCompactionExecutor>();
        services.AddSingleton<FileCompactor>();
        services.AddSingleton<BtrfsCompressionManager>();
        services.AddSingleton<TagHandler>();
        services.AddSingleton<PairRequestService>();
        services.AddSingleton<ZoneChatService>();
        services.AddSingleton<ChatEmoteService>();
        services.AddSingleton<PlayerHeightCalculationService>();
        services.AddSingleton<PlayerHeightThresholdService>();
        services.AddSingleton<PlayerPerformanceService>();
        services.AddSingleton<PenumbraTempCollectionJanitor>();
        services.AddSingleton<LocationShareService>();
        services.AddSingleton<IPartyRosterReader, PartyRosterReader>();
        services.AddSingleton<ITemporarySyncSource, PartyTemporarySyncSource>();
        services.AddSingleton<ITemporarySyncSource, NearbyTemporarySyncSource>();
        services.AddSingleton<TemporarySyncCoordinator>();

        services.AddSingleton<TextureMaterialLookupService>();
        services.AddSingleton<TextureMetadataHelper>();

        services.AddSingleton(sp => new Lazy<ApiController>(() => sp.GetRequiredService<ApiController>()));
        services.AddSingleton<PairRuntimeDisposalService>();

        services.AddSingleton(sp => new PairFactory(
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<PairHandlerFactory>(),
            sp.GetRequiredService<LightlessMediator>(), sp.GetRequiredService<PairRuntimeDisposalService>(),
            sp.GetRequiredService<ServerConfigurationManager>(), sp.GetRequiredService<CharacterSyncAlgebra>()));

        services.AddSingleton<TransientResourceManager>();
        services.AddSingleton<SoundActivityMonitor>();

        // Lightless Chara data
        services.AddSingleton<GposeActorService>();
        services.AddSingleton<GposeActorUpdateService>();
        services.AddSingleton<GposeAppearanceService>();
        services.AddSingleton<GposeLobbyMarkerService>();
        services.AddSingleton<GposeLobbyPublisher>();
        services.AddSingleton<GposeLobbyTransport>();
        services.AddSingleton<CharaDataManager>();
        services.AddSingleton<CharaDataFileHandler>();
        services.AddSingleton<CharaDataCharacterHandler>();
        services.AddSingleton<CharaDataNearbyManager>();
        services.AddSingleton<CharaDataGposeTogetherManager>();

        // Game / VFX / IPC
        services.AddSingleton<VfxSpawnManager>();
        services.AddSingleton<BlockedCharacterHandler>();

        services.AddSingleton(sp => new IpcProvider(sp.GetRequiredService<ILogger<IpcProvider>>(),
            dependencies.PluginInterface, sp.GetRequiredService<CharaDataManager>(),
            sp.GetRequiredService<LightlessMediator>()));

        // Tag (Groups) UIs
        services.AddScoped<SelectPairForTagUi>();
        services.AddScoped<RenamePairTagUi>();
        services.AddSingleton<SelectSyncshellForTagUi>();
        services.AddScoped<RenameSyncshellTagUi>();

        // Eventing / utilities
        services.AddSingleton(sp => new EventAggregator(
            configDir, sp.GetRequiredService<ILogger<EventAggregator>>(), sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton<DrawObjectTrackingService>();
        services.AddSingleton<ActorObjectService>();
        services.AddSingleton<ActorDrawReadinessService>();
        services.AddSingleton<DalamudUtilService>();

        // Pairing and Dtr integration
        services.AddSingleton(sp => new PairManager(sp.GetRequiredService<ILogger<PairManager>>(),
            sp.GetRequiredService<PairFactory>(), sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<ServerConfigurationManager>(), sp.GetRequiredService<ActorObjectService>(),
            sp.GetRequiredService<IContextMenu>(), sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<CharacterSyncAlgebra>(), sp.GetRequiredService<PairRuntimeDisposalService>(),
            sp.GetRequiredService<BlacklistService>()));
        services.AddSingleton<PairPauseService>();
        services.AddSingleton<PairInboundFilterPolicy>();
        services.AddSingleton<PairUiService>();
        services.AddSingleton<TextureIconService>();
        services.AddSingleton<PairHandlerFactory>();

        services.AddSingleton<IServerInfoBarEntry, SyncStatusEntry>();
        services.AddSingleton<IServerInfoBarEntry, LightfinderEntry>();

        // Light finder / redraw / context menu
        services.AddSingleton<RedrawManager>();
        services.AddSingleton<LightFinderService>();
        services.AddSingleton<LightFinderSyncshellService>();
        services.AddSingleton(sp => new EstateLocationResolver(sp.GetRequiredService<DalamudUtilService>(),
            dependencies.ClientState, dependencies.PlayerState));
        services.AddSingleton<EstateBroadcastCoordinator>();

        services.AddSingleton<LightFinderPlateHandler>();
        services.AddSingleton<LightFinderNativePlateHandler>();
        services.AddSingleton<LightFinderScannerService>();
        services.AddSingleton<LightFinderPlayerService>();

        services.AddSingleton<ContextMenuService>();

        // IPC callers / manager
        services.AddSingleton(sp => new IpcCallerPenumbra(sp.GetRequiredService<ILogger<IpcCallerPenumbra>>(),
            dependencies.PluginInterface,
            sp.GetRequiredService<DalamudUtilService>(), sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<RedrawManager>()));
        services.AddSingleton<IIpcService>(sp => sp.GetRequiredService<IpcCallerPenumbra>());

        services.AddSyncIntegrations();
        services.AddSingleton<IpcCallerBrio>();
        services.AddSingleton<IpcCallerLifestream>();

        services.AddSingleton<IpcCallerLivePose>();
        services.AddSingleton<IIpcService>(sp => sp.GetRequiredService<IpcCallerLivePose>());

        services.AddSingleton<IIpcService>(sp => sp.GetRequiredService<IpcCallerBrio>());
        services.AddSingleton<IIpcService>(sp => sp.GetRequiredService<IpcCallerLifestream>());

        services.AddSingleton<IntonerIpcAdapter>();
        services.AddSingleton<IIntonerIpcAdapter>(sp => sp.GetRequiredService<IntonerIpcAdapter>());
        services.AddSingleton<IIpcService>(sp => sp.GetRequiredService<IntonerIpcAdapter>());

        services.AddSingleton<IpcManager>();
        services.AddSingleton<BlacklistService>();

        // Notifications / HTTP
        services.AddSingleton<NotificationService>();
        services.AddSingleton<ClientEnvironmentAlertService>();

        // Use Dalamud's HappyEyeballs implementation for IPv4/IPv6 compat.
        // We've had a user report they weren't able to connect to the service because IPv6 was broken
        // on their network. Turns out, .NET HttpClient doesn't implement HappyEyeballs. :-(
        services.AddSingleton<HappyEyeballsCallback>();

        services.AddSingleton(sp =>
        {
            var handler = new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectCallback = CreateConnectCallback(sp.GetRequiredService<HappyEyeballsCallback>()),
            };
            var httpClient = new HttpClient(handler)
            {
                // Warning: this doesn't apply to SendAsync for whatever reason,
                // as documented here: https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultrequestversion?view=net-10.0
                // "The DefaultRequestVersion property doesn't apply to the SendAsync method"
                // HTTP/3 isn't compatible with our HappyEyeballs ConnectCallback.
                // Also, at the time of writing, Dalamud disables HTTP/3 in the runtime anyway.
                DefaultRequestVersion = HttpVersion.Version20,
            };
            httpClient.DefaultRequestHeaders.UserAgent.Add(UserAgent);
            return httpClient;
        });

        services.AddKeyedSingleton<SocketsHttpHandler>(GatewayDirectory.HttpClientKey, (sp, _) => new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = CreateConnectCallback(sp.GetRequiredService<HappyEyeballsCallback>()),
        });
        services.AddKeyedSingleton<HttpClient>(GatewayDirectory.HttpClientKey, (sp, _) => CreateServiceHttpClient(sp));
        services.AddKeyedSingleton<HttpClient>(ServerConfigurationManager.TokenPollHttpClientKey, (sp, _) =>
        {
            HttpClient client = CreateServiceHttpClient(sp);
            client.Timeout = ServerConfigurationManager.XivAuthLoginTimeout;
            return client;
        });
        services.AddSingleton<GatewayRouteService>();

        // Lightless Config services
        services.AddSingleton(mainConfig);
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(mainConfig);
        AddConfigService(services, _ => new UiThemeConfigService(configDir));
        AddConfigService(services, _ => new ChatConfigService(configDir));
        AddConfigService(services, _ => new TempCollectionConfigService(configDir));
        AddConfigService(services, _ => new ServerConfigService(configDir));
        AddConfigService(services, _ => new NotesConfigService(configDir));
        AddConfigService(services, _ => new PairTagConfigService(configDir));
        AddConfigService(services, _ => new SyncshellTagConfigService(configDir));
        AddConfigService(services, _ => new TransientConfigService(configDir));
        AddConfigService(services, _ => new XivDataStorageService(configDir));
        AddConfigService(services, _ => new PlayerPerformanceConfigService(configDir));
        AddConfigService(services, _ => new CharaDataConfigService(configDir));
        AddConfigService(services, _ => new IntonerLayoutConfigService(configDir));

        services.AddSingleton<ConfigurationMigrator>();
        services.AddSingleton<ConfigurationSaveService>();
        services.AddSingleton<IntonerLayoutSnapshotClient>();
        services.AddSingleton<IntonerLayoutPublisher>();
        services.AddSingleton<IntonerLayoutAutoPublisher>();
        services.AddSingleton<IntonerLayoutPreparer>();
        services.AddSingleton<IIntonerLayoutPreparer>(sp => sp.GetRequiredService<IntonerLayoutPreparer>());
        services.AddSingleton<IntonerLayoutCoordinator>();
        services.AddSingleton<IntonerLayoutReceivePolicy>();
        services.AddSingleton(sp => new IntonerLayoutUiService(
            sp.GetRequiredService<ILogger<IntonerLayoutUiService>>(),
            sp.GetRequiredService<IntonerLayoutCoordinator>(),
            sp.GetRequiredService<IntonerLayoutSnapshotClient>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<DalamudUtilService>()));

        // Scoped factories / UI
        services.AddScoped<IdDisplayHandler>();
        services.AddScoped(sp => new PairUiEntryFactory(
            sp.GetRequiredService<ILogger<PairUiEntryFactory>>(),
            sp.GetRequiredService<LocationShareService>(),
            sp.GetRequiredService<PlayerPerformanceConfigService>(), sp.GetRequiredService<PlayerPerformanceService>(),
            sp.GetRequiredService<ServerConfigurationManager>(),
            sp.GetRequiredService<IntonerLayoutUiService>(), sp.GetRequiredService<PairUiService>()));
        services.AddScoped<PairLocationIndicatorRenderer>();
        services.AddScoped<PairListFlyoutMenuRenderer>();
        services.AddScoped<PairUiEntryRowRenderer>();
        services.AddScoped<LightFinderPlayerRowRenderer>();
        services.AddScoped<LightFinderSyncshellCardRenderer>();
        services.AddScoped<LightFinderSyncshellRowRenderer>();
        services.AddScoped<CommunityBoardPromotionUi>();
        services.AddScoped<UiFactory>();
        services.AddScoped<SelectTagForPairUi>();
        services.AddScoped<SelectTagForSyncshellUi>();
        services.AddScoped<DownloadUiNotificationController>();
        services.AddScoped<DownloadUiState>();
        services.AddScoped<TransferUiSnapshotBuilder>();
        services.AddSingleton<AnimationCacheMutationService>();
        services.AddSingleton<AnimationRuntimeCacheManager>();
        services.AddSingleton<AnimationCacheSafetyService>();
        services.AddSingleton<SkeletonResourceGuardService>();
        services.AddSingleton<SkeletonMatrixLookupGuardService>();
        services.AddSingleton<SkeletonMappingGuardService>();
        services.AddSingleton<PapHavokRuntimeService>();
        services.AddSingleton<PapAnimationService>();
        services.AddScoped<LightFinderPanel>();
        services.AddScoped<JoinSyncshellUI>();
        services.AddScoped<WindowMediatorSubscriberBase, SettingsUi>();
        services.AddScoped<WindowMediatorSubscriberBase, CompactUi>();
        services.AddScoped<WindowMediatorSubscriberBase, IntroUi>();
        services.AddScoped<WindowMediatorSubscriberBase, DownloadUi>();
        services.AddScoped<WindowMediatorSubscriberBase, QuickProfileUi>();
        services.AddScoped<WindowMediatorSubscriberBase, DataAnalysisUi>();
        services.AddScoped<WindowMediatorSubscriberBase, AnimationValidationExplorerWindow>();
        services.AddScoped<WindowMediatorSubscriberBase>(sp => sp.GetRequiredService<JoinSyncshellUI>());
        services.AddScoped<WindowMediatorSubscriberBase, CreateSyncshellUI>();
        services.AddScoped<WindowMediatorSubscriberBase, EventViewerUI>();
        services.AddScoped<WindowMediatorSubscriberBase, LightlessSync.UI.CommunityBoard.CommunityBoardUi>();
        services.AddScoped<WindowMediatorSubscriberBase, LightlessSync.UI.CommunityBoard.CreatePostingUi>();
        services.AddScoped<WindowMediatorSubscriberBase, LightlessSync.UI.CommunityBoard.EditPostingUi>();
        services.AddScoped<WindowMediatorSubscriberBase, PerformanceGraphUi>();
        services.AddScoped<WindowMediatorSubscriberBase, CharaDataHubUi>();
        services.AddScoped<WindowMediatorSubscriberBase, UpdateNotesUi>();
        services.AddScoped<WindowMediatorSubscriberBase, StorageValidationUi>();
        services.AddScoped<WindowMediatorSubscriberBase, IntonerLayoutSharingUi>();
        services.AddScoped<ZoneChatUi>();
        services.AddScoped<WindowMediatorSubscriberBase>(sp => sp.GetRequiredService<ZoneChatUi>());
        services.AddScoped<LightFinderPopoutUi>();
        services.AddScoped<WindowMediatorSubscriberBase>(sp => sp.GetRequiredService<LightFinderPopoutUi>());

        services.AddScoped<WindowMediatorSubscriberBase, EditProfileUi>(sp => new EditProfileUi(
            sp.GetRequiredService<ILogger<EditProfileUi>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<UiSharedService>(),
            sp.GetRequiredService<FileDialogManager>(),
            sp.GetRequiredService<LightlessProfileManager>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<ImageAssetService>(),
            sp.GetRequiredService<ProfileMediaClient>()));
        services.AddScoped<WindowMediatorSubscriberBase, ProfileEditorToolbarUi>();

        services.AddScoped<WindowMediatorSubscriberBase, PopupHandler>();

        services.AddScoped<IPopupHandler, BanUserPopupHandler>();
        services.AddScoped<IPopupHandler, CensusPopupHandler>();

        services.AddScoped<WindowMediatorSubscriberBase, LightlessNotificationUi>();

        services.AddScoped<ShutdownParticipants>();
        services.AddScoped<LocalPairModStateCache>();
        services.AddScoped<CacheCreationService>();
        services.AddScoped<IPairOutboundTransport, PairOutboundTransport>();
        services.AddScoped<PairOutboundDistributionCoordinator>();
        services.AddScoped<VisibleUserDataDistributor>();

        services.AddScoped<UiService>();
        services.AddScoped<CommandManagerService>();
        services.AddScoped<UiSharedService>();
        services.AddScoped<NameplateService>();

        // Hosted services
#if LIGHTLESS_TRACY
        services.AddHostedService(sp => sp.GetRequiredService<TracyProfilerService>());
#endif
        // begin cache loading before synchronous hook initialization
        services.AddHostedService(sp => sp.GetRequiredService<FileCacheManager>());
        services.AddHostedService(sp => sp.GetRequiredService<TextureProcessingQueue>());
        services.AddHostedService(sp => sp.GetRequiredService<ModelProcessingQueue>());
        services.AddHostedService(sp => sp.GetRequiredService<FileDownloadManager>());
        services.AddHostedService(sp => sp.GetRequiredService<PairOptimizationService>());
        services.AddHostedService(sp => sp.GetRequiredService<PapAnimationService>());
        services.AddHostedService(sp => sp.GetRequiredService<ConfigurationSaveService>());
        // Stable actor visibility includes draw-link eligibility, so establish that
        // requirement before the actor snapshot owner begins publishing observations.
        services.AddHostedService(sp => sp.GetRequiredService<DrawObjectTrackingService>());
        services.AddHostedService(sp => sp.GetRequiredService<ActorObjectService>());
        services.AddHostedService(sp => sp.GetRequiredService<ActorDrawReadinessService>());
        services.AddHostedService<NativeActorDrawProgressService>();
        services.AddHostedService(sp => sp.GetRequiredService<LightlessMediator>());
        services.AddHostedService(sp => sp.GetRequiredService<TemporarySyncCoordinator>());
        services.AddHostedService(sp => sp.GetRequiredService<IntonerLayoutCoordinator>());
        services.AddHostedService(sp => sp.GetRequiredService<IntonerLayoutReceivePolicy>());
        services.AddHostedService(sp => sp.GetRequiredService<IntonerLayoutPersonalLeaseRenewer>());
        services.AddHostedService(sp => sp.GetRequiredService<IntonerLayoutAutoPublisher>());
        services.AddHostedService(sp => sp.GetRequiredService<ZoneChatService>());
        services.AddHostedService(sp => sp.GetRequiredService<NotificationService>());
        services.AddHostedService(sp => sp.GetRequiredService<ClientEnvironmentAlertService>());
        services.AddHostedService(sp => sp.GetRequiredService<StorageCapacityService>());
        services.AddHostedService(sp => sp.GetRequiredService<CacheSizeTracker>());
        services.AddHostedService(sp => sp.GetRequiredService<CacheMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<ConfigurationMigrator>());
        services.AddHostedService(sp => sp.GetRequiredService<PenumbraTempCollectionJanitor>());
        services.AddHostedService(sp => sp.GetRequiredService<DalamudUtilService>());
        services.AddHostedService(sp => sp.GetRequiredService<PerformanceCollectorService>());
        services.AddHostedService<ServerInfoBarService>();
        services.AddHostedService(sp => sp.GetRequiredService<EventAggregator>());
        services.AddHostedService(sp => sp.GetRequiredService<IpcProvider>());
        services.AddHostedService(sp => sp.GetRequiredService<AnimationCacheSafetyService>());
        services.AddHostedService(sp => sp.GetRequiredService<SkeletonResourceGuardService>());
        services.AddHostedService(sp => sp.GetRequiredService<SkeletonMatrixLookupGuardService>());
        services.AddHostedService(sp => sp.GetRequiredService<SkeletonMappingGuardService>());
        services.AddHostedService<MaterialPathGuardService>();
        services.AddHostedService(sp => sp.GetRequiredService<AnimationRuntimeCacheManager>());
        services.AddHostedService(sp => sp.GetRequiredService<LightlessPlugin>());
        services.AddHostedService(sp => sp.GetRequiredService<ContextMenuService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderService>());
        services.AddHostedService(sp => sp.GetRequiredService<EstateBroadcastCoordinator>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderPlateHandler>());
        services.AddHostedService(sp => sp.GetRequiredService<PlayerPerformanceService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderNativePlateHandler>());
    }

    // Dalamud's callback has a bug: it never completes if both IPv4/IPv6 are canceled or time out.
    // This leaks a connection pool thread, and blocks later connections to that host.
    // This is a workaround for that.
    private static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> CreateConnectCallback(
        HappyEyeballsCallback happyEyeballs)
        => async (context, token) => await happyEyeballs.ConnectCallback(context, token).AsTask()
            .WaitAsync(token).ConfigureAwait(false);

    private static HttpClient CreateServiceHttpClient(IServiceProvider services)
    {
        var handler = services.GetRequiredKeyedService<SocketsHttpHandler>(GatewayDirectory.HttpClientKey);
        HttpClient client = new(handler, disposeHandler: false);
        client.DefaultRequestHeaders.UserAgent.Add(UserAgent);
        return client;
    }

    private static void AddConfigService<TService>(IServiceCollection services, Func<IServiceProvider, TService> factory)
        where TService : class, IConfigService<ILightlessConfiguration>
    {
        services.AddSingleton(factory);
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<TService>());
    }
}

internal sealed record PluginHostDependencies(
    IDalamudPluginInterface PluginInterface,
    ICommandManager CommandManager,
    IDataManager GameData,
    IFramework Framework,
    IObjectTable ObjectTable,
    IClientState ClientState,
    ICondition Condition,
    IChatGui ChatGui,
    IGameGui GameGui,
    IDtrBar DtrBar,
    IPluginLog PluginLog,
    ITargetManager TargetManager,
    INotificationManager NotificationManager,
    ITextureProvider TextureProvider,
    IContextMenu ContextMenu,
    IGameInteropProvider GameInteropProvider,
    IGameConfig GameConfig,
    ISigScanner SigScanner,
    IAddonLifecycle AddonLifecycle,
    IPlayerState PlayerState);
