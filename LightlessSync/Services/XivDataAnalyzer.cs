using LightlessSync.FileCache;
using LightlessSync.FileFormats;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;

namespace LightlessSync.Services
{
    public sealed class XivDataAnalyzer
    {
        private readonly ILogger<XivDataAnalyzer> _logger;
        private readonly FileCacheManager _fileCacheManager;
        private readonly XivDataStorageService _configService;
        private readonly TaskRegistry<string> _originalLoads = new();

        public XivDataAnalyzer(ILogger<XivDataAnalyzer> logger, FileCacheManager fileCacheManager,
            XivDataStorageService configService)
        {
            _logger = logger;
            _fileCacheManager = fileCacheManager;
            _configService = configService;
        }

        public bool TryGetOriginalTriangles(string hash, out ModelTriangleData? data)
            => _configService.Current.ModelTriangles.TryGetValue(hash, out data);

        public void StoreOriginalTriangles(string hash, ModelTriangleData? data)
        {
            if (data != null && FileCacheKey.TryNormalizeHash(hash, out string normalized)
                && _configService.Current.ModelTriangles.TryAdd(normalized, data))
            {
                _configService.Current.Version = 1;
                _configService.Save();
            }
        }

        public async Task<long> GetTrianglesByHash(string hash)
            => (await GetOriginalTrianglesAsync(hash).ConfigureAwait(false))?.Total ?? 0;

        public long ReadTriangleCount(string filePath) => ReadMetadata(filePath)?.Total ?? 0;

        internal async Task<ImmutableDictionary<string, ModelTriangleSource>> PrepareModelSourcesAsync(
            IReadOnlyDictionary<string, string?> modelHashes, CancellationToken cancellationToken)
        {
            ImmutableDictionary<string, ModelTriangleSource>.Builder sources =
                ImmutableDictionary.CreateBuilder<string, ModelTriangleSource>(StringComparer.OrdinalIgnoreCase);
            foreach ((string path, string? hash) in modelHashes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (hash is null)
                {
                    sources[path] = new ModelTriangleSource(true, null);
                    continue;
                }

                if (!FileCacheKey.TryNormalizeHash(hash, out string normalized))
                {
                    sources[path] = default;
                    continue;
                }

                FileCacheEntity? entry = _fileCacheManager.GetFileCacheByHash(normalized);
                bool isOriginal = entry != null && IsOriginalFile(entry)
                    && string.Equals(path, LoadedModelTriangleReader.NormalizePath(entry.ResolvedFilepath), StringComparison.OrdinalIgnoreCase);
                ModelTriangleData? original = isOriginal ? null
                    : await GetOriginalTrianglesAsync(normalized).WaitAsync(cancellationToken).ConfigureAwait(false);
                sources[path] = new ModelTriangleSource(isOriginal, original);
            }

            return sources.ToImmutable();
        }

        internal Task<ModelTriangleData?> GetOriginalTrianglesAsync(string hash)
        {
            if (!FileCacheKey.TryNormalizeHash(hash, out string normalized))
                return Task.FromResult<ModelTriangleData?>(null);
            if (TryGetOriginalTriangles(normalized, out ModelTriangleData? data))
                return Task.FromResult(data);

            return _originalLoads.GetOrStart(normalized, () => Task.Run(() =>
            {
                if (TryGetOriginalTriangles(normalized, out ModelTriangleData? existing))
                    return existing;

                FileCacheEntity? entry = _fileCacheManager.GetFileCacheByHash(normalized);
                if (entry is null || !IsOriginalFile(entry))
                    return null;

                ModelTriangleData? original = ReadMetadata(entry.ResolvedFilepath);
                FileCacheEntity? current = _fileCacheManager.GetFileCacheByHash(normalized);
                if (current is null || !IsOriginalFile(current)
                    || !string.Equals(entry.ResolvedFilepath, current.ResolvedFilepath, StringComparison.OrdinalIgnoreCase)
                    || entry.LastModifiedTicks != current.LastModifiedTicks)
                    return null;

                StoreOriginalTriangles(normalized, original);
                return original;
            }));
        }

        internal static bool IsOriginalFile(FileCacheEntity entry)
            => string.Equals(entry.Hash, entry.EffectiveContentHash, StringComparison.OrdinalIgnoreCase)
                && !ModelDecimationCache.IsCachedOutput(entry);

        private ModelTriangleData? ReadMetadata(string filePath)
        {
            using var profile = LightlessProfiler.Measure(ProfileZone.PairPerformanceModelParse);
            if (string.IsNullOrEmpty(filePath) || !filePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                return null;

            try
            {
                using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return ModelTriangleReader.TryReadFile(stream, out ModelTriangleData? data) ? data : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not read model triangle metadata from {Path}", filePath);
                return null;
            }
        }
    }
}
