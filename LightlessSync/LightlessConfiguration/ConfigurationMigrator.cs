using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.UI.Models;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LightlessSync.LightlessConfiguration;

public class ConfigurationMigrator(ILogger<ConfigurationMigrator> logger, TransientConfigService transientConfigService,
    ServerConfigService serverConfigService, TempCollectionConfigService tempCollectionConfigService,
    LightlessConfigService lightlessConfigService, PlayerPerformanceConfigService playerPerformanceConfigService) : IHostedService
{
    private readonly ILogger<ConfigurationMigrator> _logger = logger;

    public void Migrate()
    {
        if (transientConfigService.Current.Version == 0)
        {
            _logger.LogInformation("Migrating Transient Config V0 => V1");
            transientConfigService.Current.TransientConfigs.Clear();
            transientConfigService.Current.Version = 1;
            transientConfigService.Save();
        }

        if (transientConfigService.Current.Version == 1)
        {
            _logger.LogInformation("Migrating Transient Config V1 => V2");
            var totalRemoved = 0;
            var configCount = 0;
            var changedCount = 0;
            foreach (var config in transientConfigService.Current.TransientConfigs.Values)
            {
                if (config.NormalizePaths(out var removed))
                    changedCount++;

                totalRemoved += removed;

                configCount++;
            }

            _logger.LogInformation("Transient config normalization: processed {count} entries, updated {updated}, removed {removed} paths", configCount, changedCount, totalRemoved);
            transientConfigService.Current.Version = 2;
            transientConfigService.Save();
        }

        if (transientConfigService.Current.Version == 2)
        {
            _logger.LogInformation("Migrating Transient Config V2 => V3");
            var totalRemoved = 0;
            var totalMoved = 0;
            var configCount = 0;
            var changedCount = 0;
            foreach (var config in transientConfigService.Current.TransientConfigs.Values)
            {
                var changed = false;
                if (config.NormalizePaths(out var removed))
                {
                    changed = true;
                }

                if (config.RepairHumanCommonEmotePetCache(out var moved))
                {
                    changed = true;
                }

                if (changed)
                {
                    changedCount++;
                }

                totalRemoved += removed;
                totalMoved += moved;
                configCount++;
            }

            _logger.LogInformation(
                "Transient config repair: processed {count} entries, updated {updated}, removed {removed} paths, moved {moved} human common emote paths from pet cache",
                configCount,
                changedCount,
                totalRemoved,
                totalMoved);
            transientConfigService.Current.Version = 3;
            transientConfigService.Save();
        }

        if (transientConfigService.Current.Version == 3)
        {
            _logger.LogInformation("Migrating Transient Config V3 => V4");
            var totalRemoved = 0;
            var changedCount = 0;
            foreach (var config in transientConfigService.Current.TransientConfigs.Values)
            {
                if (!config.RemovePetSnapshotResources(out var removed))
                    continue;

                changedCount++;
                totalRemoved += removed;
            }

            _logger.LogInformation(
                "Transient config repair: updated {updated} entries and removed {removed} stale pet skeleton paths",
                changedCount,
                totalRemoved);
            transientConfigService.Current.Version = 4;
            transientConfigService.Save();
        }

        if (serverConfigService.Current.Version == 1)
        {
            _logger.LogInformation("Migrating Server Config V1 => V2");
            var centralServer = serverConfigService.Current.ServerStorage.Snapshot.Find(f => string.Equals(f.ServerName, "Follow the light (Central Server EU)", StringComparison.Ordinal));
            if (centralServer != null)
            {
                centralServer.ServerName = ApiController.MainServer;
            }
            serverConfigService.Current.Version = 2;
            serverConfigService.Save();
        }

        if (serverConfigService.Current.Version == 2)
        {
            _logger.LogInformation("Migrating Server Config V2 => V3");
            var updatedServices = 0;
            foreach (var server in serverConfigService.Current.ServerStorage)
            {
                var authProvider = server.UseOAuth2
                    ? server.AuthProvider == AuthProvider.SecretKey
                        ? AuthProvider.Discord
                        : server.AuthProvider
                    : AuthProvider.SecretKey;

                if (server.AuthProvider == authProvider)
                    continue;

                server.AuthProvider = authProvider;
                updatedServices++;
            }

            _logger.LogInformation("Synchronized authentication providers for {count} service entries", updatedServices);
            serverConfigService.Current.Version = 3;
            serverConfigService.Save();
        }

        if (MigrateGatewayRouting(serverConfigService.Current))
        {
            serverConfigService.Save();
            _logger.LogInformation("Migrated gateway routing to Automatic with main preferred");
        }

        MigrateTempCollectionConfig(tempCollectionConfigService);
        MigrateAnimationSettings(lightlessConfigService);
        MigrateTransferConcurrencyDefaults(lightlessConfigService);
        if (MigrateTextureOptimization(playerPerformanceConfigService.Current))
        {
            playerPerformanceConfigService.Save();
            _logger.LogInformation("Migrated texture optimization settings to V2");
        }
        if (MigrateTriangleSort(lightlessConfigService.Current))
            lightlessConfigService.Save();
    }

    internal static bool MigrateGatewayRouting(ServerConfig config)
    {
        if (config.Version >= 4)
            return false;

        foreach (ServerStorage server in config.ServerStorage)
        {
            server.EnableGateways = true;
            server.PreferredGatewayId = null;
        }
        config.Version = 4;
        return true;
    }

    internal static bool MigrateTriangleSort(LightlessConfig config)
    {
        if ((int)config.VisiblePairSortMode != 6)
            return false;

        config.VisiblePairSortMode = VisiblePairSortMode.TriangleCount;
        return true;
    }

    internal static bool MigrateTextureOptimization(PlayerPerformanceConfig config)
    {
        if (config.Version >= 2)
            return false;

        bool enabled = config.LegacyNonIndexTextureMipTrim == true
            || config.LegacyIndexTextureDownscale == true
            || config.EnableUncompressedTextureCompression;
        config.EnableTextureDownscale = enabled;
        config.EnableUncompressedTextureCompression = enabled;
        config.LegacyNonIndexTextureMipTrim = null;
        config.LegacyIndexTextureDownscale = null;
        config.Version = 2;
        return true;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Migrate();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private void MigrateAnimationSettings(LightlessConfigService lightlessConfigService)
    {
        try
        {
            var configPath = lightlessConfigService.ConfigurationPath;
            if (!File.Exists(configPath))
                return;

            var root = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            if (root == null)
                return;

            if (!root.TryGetPropertyValue("AnimationValidationMode", out _))
                return;

            // Read old values before removing
            var oldMode = 0;
            if (root.TryGetPropertyValue("AnimationValidationMode", out var modeNode) && modeNode is JsonValue modeVal)
                modeVal.TryGetValue<int>(out oldMode);

            var oldRebuild = false;
            if (root.TryGetPropertyValue("AnimationRebuildIncomingPaps", out var rebuildNode) && rebuildNode is JsonValue rebuildVal)
                rebuildVal.TryGetValue<bool>(out oldRebuild);

            // Compute new mode: rebuild>0 -> Repair(2), mode>0 -> Validate(1), else Off(0)
            int newMode;
            if (oldRebuild)
                newMode = 2; // Repair
            else if (oldMode > 0)
                newMode = 1; // Validate
            else
                newMode = 0; // Off

            root["AnimationValidationModeV2"] = newMode;

            root.Remove("AnimationValidationMode");
            root.Remove("AnimationRebuildIncomingPaps");
            root.Remove("AnimationStripUnsupportedInterleavedTracks");
            root.Remove("AnimationAllowOneBasedShift");
            root.Remove("AnimationAllowNeighborIndexTolerance");
            root.Remove("AnimationSkipBucketMatching");

            string updatedJson = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configPath, updatedJson);
            lightlessConfigService.UpdateLastWriteTime();

            _logger.LogInformation("Migrated animation settings: oldMode={oldMode}, oldRebuild={oldRebuild} => newMode={newMode}",
                oldMode, oldRebuild, newMode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to migrate animation settings");
        }
    }

    private void MigrateTransferConcurrencyDefaults(LightlessConfigService lightlessConfigService)
    {
        var config = lightlessConfigService.Current;

        var configured = new TransferConcurrencyRecommendation(
            config.ParallelDownloads,
            config.DownloadDecompressionConcurrency,
            config.MaxConcurrentPairApplications);
        if (configured == TransferConcurrencyLimits.LegacyDefaults)
        {
            var recommendation = TransferConcurrencyLimits.Recommended;
            config.ParallelDownloads = recommendation.ParallelDownloads;
            config.DownloadDecompressionConcurrency = recommendation.ProcessingWorkers;
            config.MaxConcurrentPairApplications = recommendation.ConcurrentPairs;
            _logger.LogInformation(
                "Updated transfer concurrency defaults to downloads={downloads}, processingWorkers={processingWorkers}, pairs={pairs}",
                recommendation.ParallelDownloads,
                recommendation.ProcessingWorkers,
                recommendation.ConcurrentPairs);
        }
        else if (config.DownloadDecompressionConcurrency == TransferConcurrencyLimits.LegacyDefaults.ProcessingWorkers)
        {
            var processingWorkers = TransferConcurrencyLimits.Recommended.ProcessingWorkers;
            config.DownloadDecompressionConcurrency = processingWorkers;
            _logger.LogInformation(
                "Updated transfer processing worker default to processingWorkers={processingWorkers}",
                processingWorkers);
        }

        config.Version = 2;
        lightlessConfigService.Save();
    }

    private void MigrateTempCollectionConfig(TempCollectionConfigService tempCollectionConfigService)
    {
        TempCollectionConfig tempConfig = tempCollectionConfigService.Current;
        if (tempConfig.Version >= 2)
        {
            return;
        }

        var count = tempConfig.OrphanableTempCollectionEntries?.Count ?? 0;
        tempConfig.OrphanableTempCollectionEntries ??= [];
        tempConfig.OrphanableTempCollectionEntries.Clear();
        tempConfig.Version = 2;
        tempCollectionConfigService.Save();
        _logger.LogInformation("Migrated Temp Collection Config to V2 and cleared {count} stale temp collection records", count);
    }

}
