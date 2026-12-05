namespace LightlessSync.FileCache
{
    public sealed partial class CacheMonitor
    {
        /// <summary> captures cache monitoring state </summary>
        internal Dictionary<string, object?> GetDiagnosticInfo()
        {
            var now = _timeProvider.GetUtcNow();
            var penumbraPath = _penumbra.ModDirectory;
            Dictionary<string, object?> result = new()
            {
                ["capturedAt"] = now,
                ["penumbraModDirectory"] = penumbraPath,
                ["penumbraApiAvailable"] = _penumbra.APIAvailable,
                ["cacheDirectory"] = _configService.Current.CacheFolder,
                ["initialScanComplete"] = _configService.Current.InitialScanComplete,
                ["blockCharacterLegacyShpk"] = _configService.Current.BlockCharacterLegacyShpk,
                ["fileCacheInitialized"] = _fileCacheManager.IsInitialized,
                ["monitoringEnabled"] = Volatile.Read(ref _monitoringState) != 0,
            };

            lock (_scanLock)
            {
                result["scan"] = new Dictionary<string, object?>
                {
                    ["state"] = ScanState.ToString(),
                    ["isRunning"] = IsScanRunning,
                    ["fullScanRunning"] = _scanWorkerRunning,
                    ["watcherBatchesProcessing"] = Volatile.Read(ref _watcherProcessing),
                    ["currentFileProgress"] = CurrentFileProgress,
                    ["totalFiles"] = TotalFiles,
                    ["indexedFilesAtScanStart"] = TotalFilesStorage,
                    ["requests"] = _reconciliationRequests.GetDiagnosticInfo(),
                    ["haltReasons"] = HaltScanLocks.Where(entry => entry.Value > 0)
                        .ToDictionary(entry => entry.Key, entry => entry.Value),
                };
            }

            lock (_watcherLock)
            {
                result["penumbraWatcher"] = GetWatcherDiagnosticInfo(PenumbraWatcher, _penumbraWatcherPath);
                result["cacheWatcher"] = GetWatcherDiagnosticInfo(LightlessWatcher, _lightlessWatcherPath);
            }

            result["penumbraChanges"] = _penumbraChanges.GetDiagnosticInfo(now, penumbraPath);
            return result;
        }

        private static Dictionary<string, object?> GetWatcherDiagnosticInfo(FileSystemWatcher? watcher, string? path)
        {
            return new()
            {
                ["path"] = path,
                ["created"] = watcher is not null,
                ["enabled"] = watcher?.EnableRaisingEvents ?? false,
                ["includeSubdirectories"] = watcher?.IncludeSubdirectories,
                ["notifyFilters"] = watcher?.NotifyFilter.ToString(),
                ["bufferSizeBytes"] = watcher?.InternalBufferSize,
            };
        }
    }
}
