using Dalamud.Plugin.Services;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.PlayerData.Sound;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TextureCompression;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Factories;

internal sealed class PairHandlerFactory
{
    private readonly ILogger<PairHandler> _logger;
    private readonly LightlessMediator _mediator;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly IpcManager _ipcManager;
    private readonly FileDownloadManager _downloadManager;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly ActorObjectService _actorObjectService;
    private readonly ActorDrawReadinessService _actorDrawReadiness;
    private readonly IFramework _framework;
    private readonly FileCacheManager _fileCacheManager;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly XivDataAnalyzer _xivDataAnalyzer;
    private readonly PairProcessingLimiter _pairProcessingLimiter;
    private readonly ServerConfigurationManager _serverConfigManager;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly PairAssetResolver _assetResolver;
    private readonly PairAssetOptimizationScheduler _assetOptimizationScheduler;
    private readonly PapAnimationService _papAnimationService;
    private readonly PapRebuildArtifactProcessScope _papRebuildProcessScope;
    private readonly LightlessConfigService _configService;
    private readonly BlacklistService _blacklistService;
    private readonly SoundActivityMonitor _soundActivityMonitor;
    private readonly PairInboundFilterPolicy _inboundFilterPolicy;
    private readonly PairRedrawEventTracker _redrawEventTracker;
    private readonly PenumbraIntegration _penumbraIntegration;
    private readonly PulsarIntegration _pulsarIntegration;
    private readonly PairIntegrationApplyRunner _integrationApplyRunner;
    private readonly PairIntegrationCleanupFactory _integrationCleanupFactory;
    private readonly CharacterSyncAlgebra _characterSyncAlgebra;

    public PairHandlerFactory(
        ILoggerFactory loggerFactory,
        LightlessMediator mediator,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        IpcManager ipcManager,
        FileDownloadManager downloadManager,
        PluginWarningNotificationService pluginWarningNotificationManager,
        DalamudUtilService dalamudUtilService,
        ActorObjectService actorObjectService,
        ActorDrawReadinessService actorDrawReadiness,
        IFramework framework,
        FileCacheManager fileCacheManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PlayerPerformanceService playerPerformanceService,
        XivDataAnalyzer xivDataAnalyzer,
        PairProcessingLimiter pairProcessingLimiter,
        ServerConfigurationManager serverConfigManager,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        PairAssetResolver assetResolver,
        PairAssetOptimizationScheduler assetOptimizationScheduler, PapAnimationService papAnimationService,
        PapRebuildArtifactProcessScope papRebuildProcessScope,
        LightlessConfigService configService,
        BlacklistService blacklistService,
        SoundActivityMonitor soundActivityMonitor, PairInboundFilterPolicy inboundFilterPolicy,
        PairRedrawEventTracker redrawEventTracker, PenumbraIntegration penumbraIntegration,
        PulsarIntegration pulsarIntegration, PairIntegrationApplyRunner integrationApplyRunner,
        PairIntegrationCleanupFactory integrationCleanupFactory, CharacterSyncAlgebra characterSyncAlgebra)
    {
        _logger = loggerFactory.CreateLogger<PairHandler>();
        _mediator = mediator;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _ipcManager = ipcManager;
        _downloadManager = downloadManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtilService = dalamudUtilService;
        _actorObjectService = actorObjectService;
        _actorDrawReadiness = actorDrawReadiness;
        _framework = framework;
        _fileCacheManager = fileCacheManager;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _playerPerformanceService = playerPerformanceService;
        _xivDataAnalyzer = xivDataAnalyzer;
        _pairProcessingLimiter = pairProcessingLimiter;
        _serverConfigManager = serverConfigManager;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _assetResolver = assetResolver;
        _assetOptimizationScheduler = assetOptimizationScheduler;
        _papAnimationService = papAnimationService;
        _papRebuildProcessScope = papRebuildProcessScope;
        _configService = configService;
        _blacklistService = blacklistService;
        _soundActivityMonitor = soundActivityMonitor;
        _inboundFilterPolicy = inboundFilterPolicy;
        _redrawEventTracker = redrawEventTracker;
        _penumbraIntegration = penumbraIntegration;
        _pulsarIntegration = pulsarIntegration;
        _integrationApplyRunner = integrationApplyRunner;
        _integrationCleanupFactory = integrationCleanupFactory;
        _characterSyncAlgebra = characterSyncAlgebra;
    }

    public IPairHandler Create(Pair pair)
    {
        if (string.IsNullOrWhiteSpace(pair.Ident))
        {
            throw new InvalidOperationException($"Cannot create handler for pair {pair.UserData.UID}: ident is missing.");
        }

        return new PairHandler(
            _logger,
            _mediator,
            pair,
            _gameObjectHandlerFactory,
            _ipcManager,
            _downloadManager,
            _pluginWarningNotificationManager,
            _dalamudUtilService,
            _framework,
            _actorObjectService,
            _actorDrawReadiness,
            _fileCacheManager,
            _playerPerformanceConfigService,
            _playerPerformanceService,
            _xivDataAnalyzer,
            _pairProcessingLimiter,
            _serverConfigManager,
            _textureDownscaleService,
            _modelDecimationService,
            _assetResolver,
            _assetOptimizationScheduler, _papAnimationService, _papRebuildProcessScope,
            _configService,
            _blacklistService,
            _soundActivityMonitor, _inboundFilterPolicy, _redrawEventTracker, _penumbraIntegration, _pulsarIntegration,
            _integrationApplyRunner, _integrationCleanupFactory, _characterSyncAlgebra);
    }
}
