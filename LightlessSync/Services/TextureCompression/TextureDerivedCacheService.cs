using ASCF;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TextureCompression;

internal sealed record DownloadedTexture(string Hash, string Path, Xubc7TextureOutputPolicy Policy, FileGenerationSnapshot Generation, string? OutputHash)
{
    public bool IsCurrent(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (OutputHash is null)
            return false;
        try
        {
            using var stream = File.OpenRead(Path);
            var before = FileGenerationSnapshot.Read(stream.SafeFileHandle);
            // Generation fields can survive an in-place write. Use them only for early rejection.
            if (before.Length != Generation.Length || (Generation.Identity is not null && before != Generation))
                return false;
            var hash = Crypto.ComputeStreamHash(stream, Crypto.HashAlgo.Blake3, token, before.Length);
            return string.Equals(hash, OutputHash, StringComparison.OrdinalIgnoreCase) && before.IsCurrent(Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal readonly record struct DownloadedTextureCandidates(DownloadedTexture? Preferred, DownloadedTexture? Full);

public sealed class TextureDerivedCacheService
{
    public const string Xubc7FolderName = "xubc7";

    private readonly ILogger<TextureDerivedCacheService> _logger;
    private readonly LightlessConfigService _configService;
    private readonly FileCacheManager _fileCacheManager;
    private readonly FileCompactor _fileCompactor;
    private readonly Xubc7TextureDecodePipeline _decodePipeline;
    private readonly TaskRegistry<string> _persistTasks = new();
    private int _availabilityLogged;

    public TextureDerivedCacheService(
        ILogger<TextureDerivedCacheService> logger,
        LightlessConfigService configService,
        FileCacheManager fileCacheManager,
        FileCompactor fileCompactor,
        Xubc7TextureDecodePipeline decodePipeline)
    {
        _logger = logger;
        _configService = configService;
        _fileCacheManager = fileCacheManager;
        _fileCompactor = fileCompactor;
        _decodePipeline = decodePipeline;
    }

    public bool ShouldRequestXubc7Downloads => CanRequestXubc7Downloads(preferXubc7: false);

    internal bool CanRequestXubc7Downloads(bool preferXubc7)
    {
        if (!preferXubc7 && !_configService.Current.PreferXubc7TextureDownloads)
            return false;
        if (_decodePipeline.IsAvailable(out var failureReason))
            return true;

        if (!string.IsNullOrWhiteSpace(failureReason)
            && Interlocked.Exchange(ref _availabilityLogged, 1) == 0)
            _logger.LogDebug("XUBC7 derived texture support unavailable: {Reason}", failureReason);
        return false;
    }

    public string GetPreferredPath(string hash, string originalPath)
        => GetPreferredPath(hash, originalPath, Xubc7TextureOutputPolicy.Full);

    public string GetPreferredPath(string hash, string originalPath, Xubc7TextureOutputPolicy policy)
        => FindPreferredXubc7Path(hash, policy) ?? originalPath;

    internal string? FindPreferredXubc7Path(string hash, Xubc7TextureOutputPolicy policy)
    {
        var config = _configService.Current;
        return config.PreferXubc7TextureDownloads ? FindExistingXubc7Path(config.CacheFolder, hash, policy) : null;
    }

    internal string? FindCachedDownloadSource(string hash, Xubc7TextureOutputPolicy policy)
    {
        var config = _configService.Current;
        bool preferDerived = config.PreferXubc7TextureDownloads;
        string root = config.CacheFolder;
        if (preferDerived && FindExistingXubc7Path(root, hash, policy) is { } derived)
            return derived;

        var sourceKind = policy.PreserveFormat ? DownloadAssetKind.Original : DownloadAssetKind.Texture;
        var original = _fileCacheManager.ResolveDownloadSourcePath(hash, sourceKind, null);
        return original ?? (preferDerived ? null : FindExistingXubc7Path(root, hash, policy));
    }

    public string GetXubc7Path(string hash)
        => GetXubc7Path(hash, Xubc7TextureOutputPolicy.Full);

    public string GetXubc7Path(string hash, Xubc7TextureOutputPolicy policy)
    {
        var root = _configService.Current.CacheFolder;
        if (!string.IsNullOrWhiteSpace(root))
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(root, Xubc7FolderName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogTrace(ex, "Could not create XUBC7 cache directory under {Root}", root);
            }
        }
        return GetOutputPath(root, policy.GetCacheKey(hash));
    }

    private static string GetOutputPath(string root, string key)
        => Path.Combine(root, Xubc7FolderName, key + ".tex");

    public bool HasUsableXubc7Texture(string hash)
        => TryGetExistingXubc7Path(hash, out _);

    public bool HasUsableXubc7Texture(string hash, Xubc7TextureOutputPolicy policy)
        => TryGetExistingXubc7Path(hash, policy, out _);

    public bool TryGetExistingXubc7Path(string hash, out string path)
        => TryGetExistingXubc7Path(hash, Xubc7TextureOutputPolicy.Full, out path);

    public bool TryGetExistingXubc7Path(string hash, Xubc7TextureOutputPolicy policy, out string path)
    {
        path = FindExistingXubc7Path(_configService.Current.CacheFolder, hash, policy) ?? string.Empty;
        return path.Length != 0;
    }

    private static string? FindExistingXubc7Path(string root, string hash, Xubc7TextureOutputPolicy policy)
        => !string.IsNullOrWhiteSpace(root) && FileCacheKey.TryNormalizeHash(hash, out var normalizedHash)
            ? FindExistingXubc7Variant(root, normalizedHash, policy) : null;

    private static string? FindExistingXubc7Variant(string root, string normalizedHash, Xubc7TextureOutputPolicy policy)
    {
        if (!policy.IsFull && FindValidTexture(policy.GetCacheKey(normalizedHash)) is { } partial)
            return partial;
        var full = FindValidTexture(policy.FullSize.GetCacheKey(normalizedHash));
        if (full is not null || policy.PreserveFormat)
            return full;
        return (!policy.IsFull ? FindBc5(policy.Preserved) : null) ?? FindBc5(policy.FullSize.Preserved);

        string? FindBc5(Xubc7TextureOutputPolicy candidate)
        {
            var path = GetOutputPath(root, candidate.GetCacheKey(normalizedHash));
            return TexFileHelper.IsValidBc5TexFile(path) ? path : null;
        }

        string? FindValidTexture(string key)
        {
            var path = GetOutputPath(root, key);
            bool valid = policy.PreserveFormat ? TexFileHelper.IsValidTexFile(path) : TexFileHelper.IsValidBc7TexFile(path);
            return valid ? path : null;
        }
    }

    internal DownloadedTexture? FindReusableTexture(DownloadedTextureCandidates candidates, Xubc7TextureOutputPolicy requestedPolicy, CancellationToken token, bool preferXubc7 = false)
    {
        var config = _configService.Current;
        var root = config.CacheFolder;
        if (!(preferXubc7 || config.PreferXubc7TextureDownloads) || string.IsNullOrWhiteSpace(root))
            return null;
        return Verify(candidates.Preferred) ?? Verify(candidates.Full);

        DownloadedTexture? Verify(DownloadedTexture? texture)
            => texture is not null && IsCompatibleTexturePolicy(texture.Policy, requestedPolicy, texture.Path)
                && CachePathUtils.LocalPathComparer.Equals(texture.Path, GetOutputPath(root, texture.Policy.GetCacheKey(texture.Hash)))
                && texture.IsCurrent(token) ? texture : null;
    }

    public Task<string?> TryPersistDownloadedXubc7Async(
        string hash,
        Stream encodedAscf,
        string profile,
        CancellationToken token,
        IAscfStreamDecodeScheduler? scheduler = null,
        long? encodedLength = null)
        => TryPersistDownloadedXubc7Async(
            hash, encodedAscf, profile, Xubc7TextureOutputPolicy.Full, token, scheduler, encodedLength);

    public async Task<string?> TryPersistDownloadedXubc7Async(
        string hash,
        Stream encodedAscf,
        string profile,
        Xubc7TextureOutputPolicy policy,
        CancellationToken token,
        IAscfStreamDecodeScheduler? scheduler = null,
        long? encodedLength = null)
        => (await PersistDownloadAsync(hash, new(encodedAscf, scheduler, encodedLength), profile, policy, token).ConfigureAwait(false)).Path;

    internal async Task<(string? Path, DownloadedTexture? WrittenFile)> PersistDownloadAsync(
        string hash, Xubc7TextureInput input, string profile, Xubc7TextureOutputPolicy policy, CancellationToken token,
        bool preferXubc7 = false)
    {
        var root = _configService.Current.CacheFolder;
        if (string.IsNullOrWhiteSpace(root) || !FileCacheKey.TryNormalizeHash(hash, out var normalizedHash)
            || policy.PreserveFormat != string.Equals(profile, LightlessFiles.DerivedXubc7PreservedProfile, StringComparison.OrdinalIgnoreCase)
            || !CanRequestXubc7Downloads(preferXubc7))
            return default;

        var destinationPath = GetOutputPath(root, policy.GetCacheKey(normalizedHash));
        DownloadedTexture? writtenFile = null;
        var path = await _persistTasks.GetOrStart(destinationPath, WriteAsync).ConfigureAwait(false);
        return (path, writtenFile);

        async Task<string?> WriteAsync()
        {
            if (FindExistingXubc7Variant(root, normalizedHash, policy) is { } existingPath)
                return existingPath;

            if (!_fileCacheManager.CanMutateCacheFilePath(destinationPath))
            {
                _logger.LogWarning("Skipping XUBC7 derived texture for {Hash}; destination path is outside managed cache roots: {Path}", hash, destinationPath);
                return default;
            }

            var stagingId = Guid.NewGuid();
            var directory = Path.GetDirectoryName(destinationPath)!;
            var texStagingPath = Path.Combine(directory, $"{normalizedHash}.{stagingId:N}.tex.tmp");
            string? expectedSourceHash = policy.PreserveFormat && input.Prefix is null ? normalizedHash : null;
            string? ktx2StagingPath = expectedSourceHash is null && input.Prefix is null && input.Scheduler is null && !policy.IsFull
                ? Path.Combine(directory, $"{normalizedHash}.{stagingId:N}.ktx2.tmp") : null;
            using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(texStagingPath);
            using var ktx2Write = ktx2StagingPath is not null ? _fileCacheManager.BeginManagedCacheWrite(ktx2StagingPath) : null;
            using var destinationWrite = _fileCacheManager.BeginManagedCacheWrite(destinationPath);
            bool published = false;

            try
            {
                Directory.CreateDirectory(directory);
                Xubc7TextureDecodeResult decodeResult = await _decodePipeline.DecodeAsync(
                    input, ktx2StagingPath, texStagingPath, profile, policy.MaxDimension, token, expectedSourceHash).ConfigureAwait(false);

                if (!decodeResult.Succeeded)
                {
                    _logger.LogInformation(
                        "XUBC7 derived texture decode failed for {Hash} ({Profile}): {Reason}",
                        hash,
                        NormalizeProfile(profile),
                        decodeResult.FailureReason ?? "unknown failure");
                    return default;
                }

                await _fileCompactor.CompactWrittenFileAsync(texStagingPath, token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                if (!_fileCacheManager.CanMutateCacheFilePath(destinationPath))
                    return null;
                using var output = File.OpenHandle(texStagingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                bool valid = policy.PreserveFormat ? TexFileHelper.IsValidTexFile(output) : TexFileHelper.IsValidBc7TexFile(output);
                if (!valid)
                {
                    _logger.LogWarning("Rejected invalid XUBC7 derived texture for {Hash} before publication: {Path}", hash, texStagingPath);
                    return default;
                }

                File.Move(texStagingPath, destinationPath, overwrite: true);
                published = true;
                var generation = FileGenerationSnapshot.Read(output);
                if (decodeResult.OutputHash is not null)
                    writtenFile = new(normalizedHash, destinationPath, policy, generation, decodeResult.OutputHash);
                _fileCacheManager.ReportCachePathAddedOrUpdated(destinationPath);
                _logger.LogDebug("Stored XUBC7 derived texture {Hash} -> {Path}", hash, destinationPath);
                return destinationPath;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to persist XUBC7 derived texture {Hash}; falling back to canonical download", hash);
                return default;
            }
            finally
            {
                if (!published)
                    _fileCacheManager.TryDeleteCacheFile(texStagingPath);
                if (ktx2StagingPath is not null)
                    _fileCacheManager.TryDeleteCacheFile(ktx2StagingPath);
            }
        }
    }

    public bool TryClearXubc7Texture(string hash, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(_configService.Current.CacheFolder) || !FileCacheKey.TryNormalizeHash(hash, out var normalizedHash))
        {
            return false;
        }

        bool cleared = false;
        try
        {
            foreach (var path in EnumerateXubc7CachePaths(_configService.Current.CacheFolder, normalizedHash).ToArray())
            {
                if (!File.Exists(path))
                    continue;
                if (!deleteFile)
                    return true;
                cleared = true;
                _fileCacheManager.TryDeleteCacheFile(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to enumerate XUBC7 derived textures for {Hash}", normalizedHash);
            _fileCacheManager.ReportCacheInventoryDirty();
        }

        return cleared;
    }

    internal static IEnumerable<string> EnumerateXubc7CachePaths(string cacheFolder, string hash)
    {
        string normalizedHash = FileCacheKey.NormalizeHash(hash);
        return ManagedAssetPathUtils.EnumerateTextureCachePaths(Path.Combine(cacheFolder, Xubc7FolderName),
            normalizedHash, Xubc7TextureOutputPolicy.GetVariantPrefix(normalizedHash));
    }

    internal static bool IsXubc7Path(string path, string cacheFolder)
        => GetManagedOutputFolder(path, cacheFolder).Equals(Xubc7FolderName, StringComparison.OrdinalIgnoreCase);

    internal static bool TryGetOutputPolicy(string hash, string path, string cacheFolder, out Xubc7TextureOutputPolicy policy)
    {
        policy = Xubc7TextureOutputPolicy.Full;
        return IsXubc7Path(path, cacheFolder)
            && Xubc7TextureCacheKey.TryParseConvertedFileName(hash, Path.GetFileName(path.AsSpan()), out policy);
    }

    internal bool IsCompatibleSourcePath(string hash, string path, Xubc7TextureOutputPolicy? policy)
    {
        var folder = GetManagedOutputFolder(path, _configService.Current.CacheFolder);
        if (folder.Equals(Xubc7FolderName, StringComparison.OrdinalIgnoreCase))
            return policy is { } requested && Xubc7TextureCacheKey.TryParseConvertedFileName(hash, Path.GetFileName(path.AsSpan()), out var sourcePolicy)
                && IsCompatibleTexturePolicy(sourcePolicy, requested, path);
        return !_configService.Current.PreferXubc7TextureDownloads
            || !folder.Equals(TextureDownscaleService.FolderName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCompatibleTexturePolicy(Xubc7TextureOutputPolicy source, Xubc7TextureOutputPolicy requested, string path)
        => source.CanSatisfy(requested) || !requested.PreserveFormat && source.CanSatisfy(requested.Preserved)
            && TexFileHelper.IsValidBc5TexFile(path);

    private static ReadOnlySpan<char> GetOutputFolder(string path)
        => Path.GetFileName(Path.GetDirectoryName(path.AsSpan()));

    private static ReadOnlySpan<char> GetManagedOutputFolder(string path, string cacheFolder)
    {
        var folder = GetOutputFolder(path);
        return ManagedAssetPathUtils.IsDerivedDirectory(folder) && ManagedAssetPathUtils.IsDerivedCachePath(path, cacheFolder)
            ? folder : default;
    }

    private static string NormalizeProfile(string profile)
        => string.IsNullOrWhiteSpace(profile) ? "default" : profile;
}
