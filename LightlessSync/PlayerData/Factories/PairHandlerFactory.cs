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
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Factories;

internal sealed class PairHandlerFactory(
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
    PlayerPerformanceService playerPerformanceService,
    XivDataAnalyzer xivDataAnalyzer,
    PairProcessingLimiter pairProcessingLimiter,
    ServerConfigurationManager serverConfigManager,
    PairAssetOptimizationScheduler assetOptimizationScheduler,
    PairModAssetPreparerFactory assetPreparerFactory,
    PapAnimationService papAnimationService,
    PapRebuildArtifactProcessScope papRebuildProcessScope,
    LightlessConfigService configService,
    BlacklistService blacklistService,
    SoundActivityMonitor soundActivityMonitor,
    PairInboundFilterPolicy inboundFilterPolicy,
    PenumbraIntegration penumbraIntegration,
    PulsarIntegration pulsarIntegration,
    PairIntegrationApplyRunner integrationApplyRunner,
    PairIntegrationCleanupFactory integrationCleanupFactory,
    CharacterSyncAlgebra characterSyncAlgebra)
{
    private readonly ILogger<PairHandler> _logger = loggerFactory.CreateLogger<PairHandler>();

    public IPairHandler Create(Pair pair)
    {
        if (string.IsNullOrWhiteSpace(pair.Ident))
        {
            throw new InvalidOperationException($"Cannot create handler for pair {pair.UserData.UID}: ident is missing.");
        }

        return new PairHandler(
            _logger,
            mediator,
            pair,
            gameObjectHandlerFactory,
            ipcManager,
            downloadManager,
            pluginWarningNotificationManager,
            dalamudUtilService,
            framework,
            actorObjectService,
            actorDrawReadiness,
            fileCacheManager,
            playerPerformanceService,
            xivDataAnalyzer,
            pairProcessingLimiter,
            serverConfigManager,
            assetOptimizationScheduler,
            assetPreparerFactory,
            papAnimationService,
            papRebuildProcessScope,
            configService,
            blacklistService,
            soundActivityMonitor,
            inboundFilterPolicy,
            penumbraIntegration,
            pulsarIntegration,
            integrationApplyRunner,
            integrationCleanupFactory,
            characterSyncAlgebra);
    }
}
