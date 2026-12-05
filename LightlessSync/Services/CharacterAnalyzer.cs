using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI;
using LightlessSync.Utils;
using Lumina.Data.Files;
using Microsoft.Extensions.Logging;
using System.Buffers.Binary;
using System.Collections.Immutable;
namespace LightlessSync.Services;

public sealed class CharacterAnalyzer : DisposableMediatorSubscriberBase
{
    private static readonly IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> EmptyFileReplacements
        = new Dictionary<ObjectKind, List<FileReplacementData>>();

    private readonly FileCacheManager _fileCacheManager;
    private readonly ILocalCharacterDataSnapshotProvider _localCharacterDataSnapshotProvider;
    private readonly XivDataAnalyzer _xivDataAnalyzer;
    private readonly Dictionary<ObjectKind, List<FileReplacementData>> _currentFileReplacements = [];
    private readonly Dictionary<ObjectKind, List<LocalFileReplacementData>> _currentLocalFileReplacements = [];
    private readonly SemaphoreSlim _analysisAccess = new(1, 1);
    private readonly RuntimeScopeWorkTracker _workTracker = new();
    private CancellationTokenSource? _analysisCts;
    private CancellationTokenSource? _baseAnalysisCts;
    private CharacterAnalysisSummary _latestSummary = CharacterAnalysisSummary.Empty;

    public CharacterAnalyzer(
        ILogger<CharacterAnalyzer> logger,
        LightlessMediator mediator,
        FileCacheManager fileCacheManager,
        XivDataAnalyzer modelAnalyzer,
        ILocalCharacterDataSnapshotProvider localCharacterDataSnapshotProvider)
        : base(logger, mediator)
    {
        Mediator.Subscribe<LocalOutboundStateCommittedMessage>(this, HandleLocalOutboundStateCommitted);
        Mediator.Subscribe<ModelDecimationCompletedMessage>(this, HandleModelDecimationCompleted);
        _fileCacheManager = fileCacheManager;
        _localCharacterDataSnapshotProvider = localCharacterDataSnapshotProvider;
        _xivDataAnalyzer = modelAnalyzer;
    }

    public int CurrentFile { get; internal set; }
    public bool IsAnalysisRunning => Volatile.Read(ref _analysisCts) is not null;
    public int TotalFiles { get; internal set; }
    internal Dictionary<ObjectKind, Dictionary<string, FileDataEntry>> LastAnalysis { get; } = [];
    public CharacterAnalysisSummary LatestSummary => Volatile.Read(ref _latestSummary);

    internal async Task<Dictionary<ObjectKind, Dictionary<string, FileDataEntry>>> CaptureFileAnalysisAsync(
        CancellationToken token, IReadOnlySet<string>? hashes = null)
    {
        await _analysisAccess.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var snapshot = new Dictionary<ObjectKind, Dictionary<string, FileDataEntry>>(LastAnalysis.Count);
            foreach (var (kind, entries) in LastAnalysis)
            {
                token.ThrowIfCancellationRequested();
                var copies = new Dictionary<string, FileDataEntry>(hashes is null ? entries.Count : Math.Min(entries.Count, hashes.Count), entries.Comparer);
                foreach (var (key, entry) in entries)
                {
                    if (hashes is null || hashes.Contains(entry.Hash))
                        copies.Add(key, entry.Copy());
                }
                if (hashes is null || copies.Count != 0)
                    snapshot.Add(kind, copies);
            }
            return snapshot;
        }
        finally
        {
            _analysisAccess.Release();
        }
    }

    public void CancelAnalyze()
    {
        Cancel(Interlocked.Exchange(ref _analysisCts, null));
    }

    public Task ComputeAnalysis(bool print = true, bool recalculate = false)
    {
        return _workTracker.TryRun(token => ComputeAnalysisCoreAsync(print, recalculate, token), out var worker)
            ? worker
            : Task.CompletedTask;
    }

    private async Task ComputeAnalysisCoreAsync(bool print, bool recalculate, CancellationToken shutdownToken)
    {
        using var analysisCts = new CancellationTokenSource();
        Cancel(Interlocked.Exchange(ref _analysisCts, analysisCts));
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(analysisCts.Token, shutdownToken);
        var cancelToken = linkedCancellation.Token;
        var scanHalted = false;
        var updated = false;
        var finished = false;

        Logger.LogDebug("=== Calculating Character Analysis ===");
        try
        {
            var remaining = await SelectAnalysisFilesAsync(file => recalculate || !file.IsComputed, cancelToken).ConfigureAwait(false);

            if (remaining.Count == 0)
            {
                return;
            }

            TotalFiles = remaining.Count;
            CurrentFile = 0;

            Logger.LogDebug("=== Computing {amount} remaining files ===", remaining.Count);

            Mediator.Publish(new HaltScanMessage(nameof(CharacterAnalyzer)));
            scanHalted = true;

            foreach (var file in remaining)
            {
                Logger.LogDebug("Computing file {Key}", file.Key);
                updated |= await RefreshCurrentFileAsync(file, cancelToken, recalculate).ConfigureAwait(false);
                if (ReferenceEquals(Volatile.Read(ref _analysisCts), analysisCts))
                    CurrentFile++;
            }

            await _fileCacheManager.ForceCheckpointAsync(cancelToken).ConfigureAwait(false);
            finished = true;
        }
        catch (OperationCanceledException)
        {
            Logger.LogInformation("File analysis cancelled");
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to analyze files");
        }
        finally
        {
            try
            {
                if (updated && !shutdownToken.IsCancellationRequested)
                    await PublishMeasuredAnalysisAsync(print && finished).ConfigureAwait(false);
            }
            finally
            {
                if (scanHalted)
                    Mediator.Publish(new ResumeScanMessage(nameof(CharacterAnalyzer)));
                Interlocked.CompareExchange(ref _analysisCts, null, analysisCts);
            }
        }
    }

    public Task ShutdownAsync()
    {
        return _workTracker.ShutdownAsync();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
        {
            return;
        }

        try
        {
            _workTracker.Dispose();
        }
        finally
        {
            _analysisAccess.Dispose();
        }
    }

    public async Task UpdateFileEntriesAsync(IEnumerable<string> filePaths, CancellationToken token, bool force = false)
    {
        var paths = filePaths.Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePathForCompare).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (paths.Count > 0)
            await RefreshMatchingEntriesAsync(path => paths.Contains(NormalizePathForCompare(path)), token, force).ConfigureAwait(false);
    }

    private async Task RefreshMatchingEntriesAsync(Predicate<string>? matchesPath, CancellationToken token, bool force,
        ModelDecimationCompletedMessage? model = null)
    {
        bool MatchesHash(FileDataEntry entry)
            => model is not null && string.Equals(entry.Hash, model.Hash, StringComparison.OrdinalIgnoreCase);

        var files = await SelectAnalysisFilesAsync(entry => MatchesHash(entry) || (matchesPath is not null && entry.FilePaths.Exists(matchesPath)),
            token).ConfigureAwait(false);
        var updated = false;
        try
        {
            foreach (var file in files)
            {
                var fallback = MatchesHash(file.Entry) ? model?.SourcePath : null;
                updated |= await RefreshCurrentFileAsync(file, token, force, fallback).ConfigureAwait(false);
            }
        }
        finally
        {
            if (updated)
                await PublishMeasuredAnalysisAsync().ConfigureAwait(false);
        }
    }

    private readonly record struct AnalysisFile(ObjectKind Kind, string Key, FileDataEntry Entry);

    private async Task<List<AnalysisFile>> SelectAnalysisFilesAsync(Predicate<FileDataEntry> include, CancellationToken token)
    {
        await _analysisAccess.WaitAsync(token).ConfigureAwait(false);
        try
        {
            List<AnalysisFile> files = [];
            foreach (var (kind, entries) in LastAnalysis)
            {
                foreach (var (key, entry) in entries)
                {
                    if (include(entry))
                        files.Add(new AnalysisFile(kind, key, entry));
                }
            }
            return files;
        }
        finally
        {
            _analysisAccess.Release();
        }
    }

    private async ValueTask<bool> RefreshCurrentFileAsync(AnalysisFile file, CancellationToken token, bool force, string? fallbackPath = null)
    {
        await _analysisAccess.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!LastAnalysis.TryGetValue(file.Kind, out var entries) || !entries.TryGetValue(file.Key, out var entry)
                || !ReferenceEquals(entry, file.Entry))
                return false;

            await RefreshFileDataEntryAsync(entry, token, force, fallbackPath).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _analysisAccess.Release();
        }
    }

    private async Task PublishMeasuredAnalysisAsync(bool print = false)
    {
        await _analysisAccess.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            PublishSummary();
            if (print)
                PrintAnalysis();
        }
        finally
        {
            _analysisAccess.Release();
        }
    }

    private async Task RefreshFileDataEntryAsync(FileDataEntry entry, CancellationToken token, bool force, string? fallbackPath = null)
    {
        token.ThrowIfCancellationRequested();
        var paths = entry.FilePaths;
        int index = paths.FindIndex(File.Exists);
        if (index > 0)
        {
            (paths[0], paths[index]) = (paths[index], paths[0]);
        }
        else if (index < 0)
        {
            if (!File.Exists(fallbackPath))
                fallbackPath = _fileCacheManager.GetFileCacheByHash(entry.Hash)?.ResolvedFilepath;
            if (File.Exists(fallbackPath))
            {
                paths.Clear();
                paths.Add(fallbackPath);
            }
        }

        await entry.ComputeSizes(_fileCacheManager, token, force).ConfigureAwait(false);
        entry.UpdateTriangles(await ReadEntryTrianglesAsync(entry.Hash, paths.FirstOrDefault(), entry.GamePaths).ConfigureAwait(false));
    }

    private void HandleLocalOutboundStateCommitted(LocalOutboundStateCommittedMessage message)
    {
        if (!message.FileReplacementsInvalidated)
        {
            return;
        }

        var refreshCancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _baseAnalysisCts, refreshCancellation);
        bool interrupted = previous is not null;
        Cancel(previous);
        if (!_workTracker.TryRun(token => ProcessLocalCharacterDataSnapshotUpdateAsync(
                message.ChangedObjectKinds, interrupted, refreshCancellation, token),
                refreshCancellation.Token, out _))
        {
            Interlocked.CompareExchange(ref _baseAnalysisCts, null, refreshCancellation);
            refreshCancellation.CancelDispose();
        }
    }

    private static void Cancel(CancellationTokenSource? cancellation)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void HandleModelDecimationCompleted(ModelDecimationCompletedMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Hash))
            return;

        _workTracker.TryRun(async token =>
        {
            try
            {
                string? source = File.Exists(message.SourcePath) ? NormalizePathForCompare(message.SourcePath) : null;
                Predicate<string>? matchesPath = source is null ? null
                    : path => string.Equals(NormalizePathForCompare(path), source, StringComparison.OrdinalIgnoreCase);
                await RefreshMatchingEntriesAsync(matchesPath, token, force: true, model: message).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "Failed to refresh model analysis for {Hash}", message.Hash);
            }
        }, out _);
    }

    private async Task ProcessLocalCharacterDataSnapshotUpdateAsync(IReadOnlyCollection<ObjectKind> changedKinds, bool interrupted,
        CancellationTokenSource refreshCancellation,
        CancellationToken token)
    {
        using var ownedRefreshCancellation = refreshCancellation;
        var enteredGate = false;
        try
        {
            await _analysisAccess.WaitAsync(token).ConfigureAwait(false);
            enteredGate = true;

            var snapshot = _localCharacterDataSnapshotProvider.CurrentSnapshot;
            var fileReplacements = snapshot?.FileReplacements ?? EmptyFileReplacements;
            var localFileReplacements = _localCharacterDataSnapshotProvider.CurrentLocalFileReplacements;

            bool updated = false;
            foreach (var kind in interrupted ? PairTrackedObjectKinds.All : changedKinds)
            {
                token.ThrowIfCancellationRequested();
                updated |= await ApplyObjectFileStateDeltaAsync(kind,
                    fileReplacements.TryGetValue(kind, out var replacements) ? replacements : [],
                    localFileReplacements.TryGetValue(kind, out var localReplacements) ? localReplacements : [],
                    token).ConfigureAwait(false);
            }

            if (updated || interrupted)
            {
                PublishSummary();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Logger.LogTrace("Character analysis refresh superseded by a newer snapshot");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to refresh character analysis from the local snapshot");
        }
        finally
        {
            if (enteredGate)
            {
                _analysisAccess.Release();
            }

            Interlocked.CompareExchange(ref _baseAnalysisCts, null, refreshCancellation);
        }
    }

    private static string NormalizePathForCompare(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            path = Path.GetFullPath(path);
        }
        catch
        {
            // ignore invalid paths
        }

        return path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .TrimEnd(Path.DirectorySeparatorChar);
    }

    private static string BuildLocalPathEntryKey(string hash, string filePath)
        => $"{hash}|{NormalizePathForCompare(filePath)}";

    private async Task<bool> ApplyObjectFileStateDeltaAsync(
        ObjectKind objectKind,
        IReadOnlyCollection<FileReplacementData> replacements,
        IReadOnlyCollection<LocalFileReplacementData> localReplacements,
        CancellationToken token)
    {
        _currentFileReplacements.TryGetValue(objectKind, out var currentReplacements);
        _currentLocalFileReplacements.TryGetValue(objectKind, out var currentLocalReplacements);
        var localReplacementsChanged = !HaveEqualLocalFileReplacementSets(currentLocalReplacements, localReplacements);
        if (!localReplacementsChanged && HaveEqualFileReplacementSets(currentReplacements, replacements))
        {
            return false;
        }

        var replacementCopy = CloneFileReplacementData(replacements);
        var changedReplacements = replacementCopy;
        HashSet<string>? retainedHashes = null;
        if (!localReplacementsChanged && currentReplacements is { Count: > 0 } && replacementCopy.Count > 0)
        {
            var previousGroups = GroupFileReplacementsByHash(currentReplacements);
            changedReplacements = [];
            retainedHashes = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (hash, group) in GroupFileReplacementsByHash(replacementCopy))
            {
                if (previousGroups.TryGetValue(hash, out var previous) && HaveEqualFileReplacementSets(previous, group))
                    retainedHashes.Add(hash);
                else
                    changedReplacements.AddRange(group);
            }
        }

        var analysisByEntryKey = await BuildFileDataEntriesAsync(changedReplacements, localReplacements, token).ConfigureAwait(false);
        if (retainedHashes is { Count: > 0 } && LastAnalysis.TryGetValue(objectKind, out var existingAnalysis))
        {
            foreach (var (key, entry) in existingAnalysis)
            {
                if (retainedHashes.Contains(entry.Hash))
                    analysisByEntryKey.Add(key, entry);
            }
        }

        token.ThrowIfCancellationRequested();

        if (replacementCopy.Count == 0)
        {
            _currentFileReplacements.Remove(objectKind);
            _currentLocalFileReplacements.Remove(objectKind);
        }
        else
        {
            _currentFileReplacements[objectKind] = replacementCopy;
            _currentLocalFileReplacements[objectKind] = CloneLocalFileReplacementData(localReplacements);
        }

        if (analysisByEntryKey.Count == 0)
        {
            LastAnalysis.Remove(objectKind);
        }
        else
        {
            LastAnalysis[objectKind] = analysisByEntryKey;
        }

        return true;
    }

    private async Task<Dictionary<string, FileDataEntry>> BuildFileDataEntriesAsync(
        IReadOnlyCollection<FileReplacementData> replacements,
        IReadOnlyCollection<LocalFileReplacementData> localReplacements,
        CancellationToken token)
    {
        Dictionary<string, FileDataEntry> data = new(StringComparer.OrdinalIgnoreCase);
        if (replacements.Count == 0)
            return data;

        var activeReplacementsByHash = BuildActiveReplacementsByHash(localReplacements);
        foreach (var fileEntry in replacements)
        {
            token.ThrowIfCancellationRequested();

            var fileCacheEntries = _fileCacheManager.GetAllFileCachesByHash(fileEntry.Hash, ignoreCacheEntries: true, validate: false, token);

            if (activeReplacementsByHash.TryGetValue(fileEntry.Hash, out var activeReplacements))
            {
                foreach (var activeReplacement in activeReplacements)
                {
                    var path = activeReplacement.ResolvedPath;
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    var gamePaths = activeReplacement.GamePaths.Length > 0 ? activeReplacement.GamePaths : fileEntry.GamePaths;
                    data[BuildLocalPathEntryKey(fileEntry.Hash, path)] =
                        await BuildFileDataEntryAsync(fileEntry.Hash, [.. gamePaths], [path], fileCacheEntries, token).ConfigureAwait(false);
                }

                continue;
            }

            if (fileCacheEntries.Count == 0)
            {
                continue;
            }

            data[fileEntry.Hash] =
                await BuildFileDataEntryAsync(fileEntry.Hash, [.. fileEntry.GamePaths], GetDistinctCachePaths(fileCacheEntries),
                    fileCacheEntries, token).ConfigureAwait(false);
        }

        return data;
    }

    private async Task<FileDataEntry> BuildFileDataEntryAsync(
        string hash,
        List<string> gamePaths,
        List<string> filePaths,
        IReadOnlyList<FileCacheEntity> fileCacheEntries,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var resolved = filePaths.FirstOrDefault()
            ?? fileCacheEntries.FirstOrDefault()?.ResolvedFilepath
            ?? string.Empty;

        var extWithDot = Path.GetExtension(resolved);
        var ext = string.IsNullOrEmpty(extWithDot) ? "unk?" : extWithDot.TrimStart('.').ToLowerInvariant();

        long tris = await ReadEntryTrianglesAsync(hash, resolved, gamePaths).ConfigureAwait(false);

        long orig = 0, comp = 0;
        var first = fileCacheEntries.FirstOrDefault();
        if (first?.Size > 0) orig = first.Size.Value;
        if (first?.CompressedSize > 0) comp = first.CompressedSize.Value;
        if (orig <= 0 && !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
        {
            orig = new FileInfo(resolved).Length;
        }

        if (_fileCacheManager.TryGetSizeInfo(hash, out var cached))
        {
            if (orig <= 0 && cached.Original > 0) orig = cached.Original;
            if (comp <= 0 && cached.Compressed > 0) comp = cached.Compressed;
        }

        if (comp <= 0 && orig > 0 && !string.Equals(ext, "tex", StringComparison.OrdinalIgnoreCase))
        {
            comp = orig;
        }

        return new FileDataEntry(
            hash,
            ext,
            gamePaths,
            filePaths,
            orig,
            comp,
            tris,
            fileCacheEntries);
    }

    private ValueTask<long> ReadEntryTrianglesAsync(string hash, string? path, List<string> gamePaths)
    {
        bool physicalModel = path is not null && AssetPathClassifier.IsModelPath(path);
        if (physicalModel && File.Exists(path))
            return ValueTask.FromResult(_xivDataAnalyzer.ReadTriangleCount(path));

        return physicalModel || gamePaths.Exists(AssetPathClassifier.IsModelPath)
            ? new ValueTask<long>(_xivDataAnalyzer.GetTrianglesByHash(hash))
            : ValueTask.FromResult(0L);
    }

    private static Dictionary<string, List<LocalFileReplacementData>> BuildActiveReplacementsByHash(
        IReadOnlyCollection<LocalFileReplacementData> localReplacements)
    {
        Dictionary<string, List<LocalFileReplacementData>> activeReplacementsByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in localReplacements)
        {
            if (string.IsNullOrWhiteSpace(replacement.Hash)
                || string.IsNullOrWhiteSpace(replacement.ResolvedPath)
                || !File.Exists(replacement.ResolvedPath))
            {
                continue;
            }

            if (!activeReplacementsByHash.TryGetValue(replacement.Hash, out var activeReplacements))
            {
                activeReplacements = [];
                activeReplacementsByHash[replacement.Hash] = activeReplacements;
            }

            var pathKey = NormalizePathForCompare(replacement.ResolvedPath);
            var existingIndex = activeReplacements.FindIndex(
                existing => string.Equals(NormalizePathForCompare(existing.ResolvedPath), pathKey, StringComparison.OrdinalIgnoreCase));
            if (existingIndex < 0)
            {
                activeReplacements.Add(replacement with { GamePaths = NormalizeGamePaths(replacement.GamePaths) });
                continue;
            }

            var existing = activeReplacements[existingIndex];
            activeReplacements[existingIndex] = existing with
            {
                GamePaths = NormalizeGamePaths(existing.GamePaths.Concat(replacement.GamePaths)),
            };
        }

        foreach (var replacements in activeReplacementsByHash.Values)
        {
            replacements.Sort(static (left, right) => string.Compare(left.ResolvedPath, right.ResolvedPath, StringComparison.OrdinalIgnoreCase));
        }

        return activeReplacementsByHash;
    }

    private static string[] NormalizeGamePaths(IEnumerable<string>? gamePaths)
    {
        if (gamePaths is null)
        {
            return [];
        }

        return
        [
            .. gamePaths
                .Where(static path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase),
        ];
    }

    private static List<string> GetDistinctCachePaths(IReadOnlyList<FileCacheEntity> entries)
    {
        List<string> paths = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var path = entry.ResolvedFilepath;
            var key = NormalizePathForCompare(path);
            if (key.Length > 0 && seen.Add(key))
                paths.Add(path);
        }
        return paths;
    }

    private static List<FileReplacementData> CloneFileReplacementData(IEnumerable<FileReplacementData> replacements)
    {
        return replacements
            .Select(static replacement => new FileReplacementData
            {
                Hash = replacement.Hash,
                FileSwapPath = replacement.FileSwapPath,
                GamePaths = [.. replacement.GamePaths],
            })
            .ToList();
    }

    private static List<LocalFileReplacementData> CloneLocalFileReplacementData(IEnumerable<LocalFileReplacementData> replacements)
        => replacements
            .Select(static replacement => replacement with { GamePaths = [.. replacement.GamePaths] })
            .ToList();

    private static Dictionary<string, List<FileReplacementData>> GroupFileReplacementsByHash(IReadOnlyCollection<FileReplacementData>? replacements)
    {
        Dictionary<string, List<FileReplacementData>> grouped = new(StringComparer.OrdinalIgnoreCase);
        if (replacements is null)
        {
            return grouped;
        }

        foreach (var replacement in replacements)
        {
            if (!grouped.TryGetValue(replacement.Hash, out var groupedReplacements))
            {
                groupedReplacements = [];
                grouped[replacement.Hash] = groupedReplacements;
            }

            groupedReplacements.Add(replacement);
        }

        return grouped;
    }

    private static bool HaveEqualFileReplacementSets(
        IReadOnlyCollection<FileReplacementData>? existingReplacements,
        IReadOnlyCollection<FileReplacementData>? newReplacements)
    {
        var existing = existingReplacements ?? Array.Empty<FileReplacementData>();
        var current = newReplacements ?? Array.Empty<FileReplacementData>();
        if (ReferenceEquals(existing, current))
        {
            return true;
        }

        if (existing.Count != current.Count)
        {
            return false;
        }

        var comparer = FileReplacementDataComparer.Instance;
        return !existing.Except(current, comparer).Any()
            && !current.Except(existing, comparer).Any();
    }

    private static bool HaveEqualLocalFileReplacementSets(
        IReadOnlyCollection<LocalFileReplacementData>? existingReplacements,
        IReadOnlyCollection<LocalFileReplacementData>? newReplacements)
    {
        var existing = existingReplacements ?? Array.Empty<LocalFileReplacementData>();
        var current = newReplacements ?? Array.Empty<LocalFileReplacementData>();
        if (ReferenceEquals(existing, current))
        {
            return true;
        }

        if (existing.Count != current.Count)
        {
            return false;
        }

        HashSet<LocalFileReplacementKey> existingKeys = [.. existing.Select(BuildLocalFileReplacementKey)];
        foreach (var replacement in current)
        {
            if (!existingKeys.Contains(BuildLocalFileReplacementKey(replacement)))
            {
                return false;
            }
        }

        return true;
    }

    private static LocalFileReplacementKey BuildLocalFileReplacementKey(LocalFileReplacementData replacement)
        => new(
            (replacement.Hash ?? string.Empty).ToLowerInvariant(),
            NormalizePathForCompare(replacement.ResolvedPath).ToLowerInvariant(),
            BuildGamePathKey(replacement.GamePaths));

    private static string BuildGamePathKey(IEnumerable<string> gamePaths)
        => string.Join("\n", NormalizeGamePaths(gamePaths).Select(static path => path.ToLowerInvariant()));

    private readonly record struct LocalFileReplacementKey(string Hash, string ResolvedPath, string GamePaths);

    private void PublishSummary()
    {
        var builder = ImmutableDictionary.CreateBuilder<ObjectKind, CharacterAnalysisObjectSummary>();

        foreach (var (objectKind, entries) in LastAnalysis)
        {
            long totalTriangles = 0;
            long texOriginalBytes = 0;
            long texCompressedBytes = 0;

            foreach (var entry in entries.Values)
            {
                totalTriangles += entry.Triangles;
                if (string.Equals(entry.FileType, "tex", StringComparison.OrdinalIgnoreCase))
                {
                    texOriginalBytes += entry.OriginalSize;
                    texCompressedBytes += entry.CompressedSize;
                }
            }

            builder[objectKind] = new CharacterAnalysisObjectSummary(entries.Count, totalTriangles, texOriginalBytes, texCompressedBytes);
        }

        Volatile.Write(ref _latestSummary, new CharacterAnalysisSummary(builder.ToImmutable()));
        Mediator.Publish(new CharacterDataAnalyzedMessage());
    }

    private void PrintAnalysis()
    {
        if (LastAnalysis.Count == 0) return;
        foreach (var kvp in LastAnalysis)
        {
            int fileCounter = 1;
            int totalFiles = kvp.Value.Count;
            Logger.LogInformation("=== Analysis for {obj} ===", kvp.Key);
            foreach (var entry in kvp.Value.OrderBy(b => b.Value.GamePaths.OrderBy(p => p, StringComparer.Ordinal).First(), StringComparer.Ordinal))
            {
                Logger.LogInformation("File {x}/{y}: {hash}", fileCounter++, totalFiles, entry.Key);
                foreach (var path in entry.Value.GamePaths)
                {
                    Logger.LogInformation("  Game Path: {path}", path);
                }
                if (entry.Value.FilePaths.Count > 1) Logger.LogInformation("  Multiple fitting files detected for {key}", entry.Key);
                foreach (var filePath in entry.Value.FilePaths)
                {
                    Logger.LogInformation("  File Path: {path}", filePath);
                }
                Logger.LogInformation("  Size: {size}, Compressed: {compressed}", UiSharedService.ByteToString(entry.Value.OriginalSize),
                    UiSharedService.ByteToString(entry.Value.CompressedSize));
            }
        }
        foreach (var kvp in LastAnalysis)
        {
            Logger.LogInformation("=== Detailed summary by file type for {obj} ===", kvp.Key);
            foreach (var entry in kvp.Value.Select(v => v.Value).GroupBy(v => v.FileType, StringComparer.Ordinal))
            {
                Logger.LogInformation("{ext} files: {count}, size extracted: {size}, size compressed: {sizeComp}", entry.Key, entry.Count(),
                    UiSharedService.ByteToString(entry.Sum(v => v.OriginalSize)), UiSharedService.ByteToString(entry.Sum(v => v.CompressedSize)));
            }
            Logger.LogInformation("=== Total summary for {obj} ===", kvp.Key);
            Logger.LogInformation("Total files: {count}, size extracted: {size}, size compressed: {sizeComp}", kvp.Value.Count,
            UiSharedService.ByteToString(kvp.Value.Sum(v => v.Value.OriginalSize)), UiSharedService.ByteToString(kvp.Value.Sum(v => v.Value.CompressedSize)));
        }
        Logger.LogInformation("=== Total summary for all currently present objects ===");
        Logger.LogInformation("Total files: {count}, size extracted: {size}, size compressed: {sizeComp}",
            LastAnalysis.Values.Sum(v => v.Values.Count),
            UiSharedService.ByteToString(LastAnalysis.Values.Sum(c => c.Values.Sum(v => v.OriginalSize))),
            UiSharedService.ByteToString(LastAnalysis.Values.Sum(c => c.Values.Sum(v => v.CompressedSize))));
        Logger.LogInformation("IMPORTANT NOTES:\n\r- For Lightless up- and downloads only the compressed size is relevant.\n\r- An unusually high total files count beyond 200 and up will also increase your download time to others significantly.");
    }

    internal sealed class FileDataEntry
    {
        private const string UnknownFormat = "Unknown";

        public string Hash { get; }
        public string FileType { get; }
        public List<string> GamePaths { get; }
        public List<string> FilePaths { get; }

        public long OriginalSize { get; private set; }
        public long CompressedSize { get; private set; }
        public long Triangles { get; private set; }

        public IReadOnlyList<FileCacheEntity> CacheEntries { get; }

        public bool IsComputed => OriginalSize > 0 && CompressedSize > 0;
        private bool IsTexture => string.Equals(FileType, "tex", StringComparison.OrdinalIgnoreCase);

        public FileDataEntry Copy()
        {
            // Let the next snapshot retry a failed or incomplete read.
            if (IsTexture && (_format is null || (_format.IsValueCreated && string.Equals(_format.Value, UnknownFormat, StringComparison.Ordinal))))
                _format = CreateFormatValue();

            return new(Hash, FileType, [.. GamePaths], [.. FilePaths], OriginalSize, CompressedSize, Triangles, CacheEntries)
            {
                _format = this._format,
            };
        }

        public FileDataEntry(
            string hash,
            string fileType,
            List<string> gamePaths,
            List<string> filePaths,
            long originalSize,
            long compressedSize,
            long triangles,
            IReadOnlyList<FileCacheEntity> cacheEntries)
        {
            Hash = hash;
            FileType = fileType;
            GamePaths = gamePaths;
            FilePaths = filePaths;
            OriginalSize = originalSize;
            CompressedSize = compressedSize;
            Triangles = triangles;
            CacheEntries = cacheEntries;
        }

        public async Task ComputeSizes(FileCacheManager fileCacheManager, CancellationToken token, bool force = false)
        {
            if (!force && IsComputed)
                return;

            if (FilePaths.Count == 0 || string.IsNullOrWhiteSpace(FilePaths[0]))
                return;

            var path = FilePaths[0];

            if (!File.Exists(path))
                return;

            var original = new FileInfo(path).Length;
            long compressedLen;
            var cacheEntry = fileCacheManager.GetFileCacheByHash(Hash);
            var hasLocalCachePath = cacheEntry is not null
                && !string.IsNullOrWhiteSpace(cacheEntry.ResolvedFilepath)
                && File.Exists(cacheEntry.ResolvedFilepath);
            if (!hasLocalCachePath)
            {
                compressedLen = CompressedSize > 0 ? CompressedSize : original;
            }
            else
            {
                compressedLen = await fileCacheManager.GetCompressedSizeAsync(Hash, token).ConfigureAwait(false);
            }
            if (compressedLen <= 0 && !IsTexture)
            {
                compressedLen = original;
            }

            fileCacheManager.SetSizeInfo(Hash, original, compressedLen);
            FileCacheManager.ApplySizesToEntries(CacheEntries, original, compressedLen);

            OriginalSize = original;
            CompressedSize = compressedLen;

            if (IsTexture)
                RefreshFormat();
        }

        public Lazy<string> Format => _format ??= CreateFormatValue();
        private Lazy<string>? _format;

        public void RefreshFormat() => _format = CreateFormatValue();
        public void UpdateTriangles(long triangles) => Triangles = triangles;

        private Lazy<string> CreateFormatValue()
        {
            if (!IsTexture)
                return new(static () => string.Empty);

            var path = FilePaths.FirstOrDefault();
            return new(() =>
            {
                if (path is null)
                    return UnknownFormat;

                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                    Span<byte> prefix = stackalloc byte[8];
                    stream.ReadExactly(prefix);
                    var format = (TexFile.TextureFormat)BinaryPrimitives.ReadInt32LittleEndian(prefix[4..]);
                    return format.ToString();
                }
                catch
                {
                    return UnknownFormat;
                }
            });
        }
    }
}
