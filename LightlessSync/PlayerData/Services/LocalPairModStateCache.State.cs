using LightlessSync.FileCache;
using LightlessSync.PlayerData.Data;

namespace LightlessSync.PlayerData.Services;

public sealed partial class LocalPairModStateCache
{
    private readonly record struct MappingChange(
        bool MappingChanged, bool TrackingChanged, string? PreviousPath, string? PreviousHash);

    private sealed class CachedObjectState(TransientResourceManager.ResourceObservationSource? source,
        TransientResourceManager.ResourceObservationStamp? captureStamp = null)
    {
        private HashSet<string>? _unresolvedGamePaths;
        private HashSet<string>? _transientManagedGamePaths;

        public TransientResourceManager.ResourceObservationSource? Source { get; } = source;
        public TransientResourceManager.ResourceObservationStamp? CaptureStamp { get; } = captureStamp;
        public Dictionary<string, CachedReplacement> Replacements { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, CachedReplacement> GamePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> Observations { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long LatestObservationSequence { get; private set; }
        public long? LastRefreshCaptureSequence { get; set; }
        public bool IsComplete => (Source is null || CaptureStamp.HasValue) && (_unresolvedGamePaths?.Count ?? 0) == 0;

        public bool IsObservationResolved(string gamePath) => _unresolvedGamePaths?.Contains(gamePath) != true;

        public bool IsTransientManaged(string gamePath) => _transientManagedGamePaths?.Contains(gamePath) == true;

        public bool SetTransientManaged(string gamePath, bool isTransientManaged)
        {
            return isTransientManaged
                ? (_transientManagedGamePaths ??= new(StringComparer.OrdinalIgnoreCase)).Add(gamePath)
                : _transientManagedGamePaths?.Remove(gamePath) == true;
        }

        public void RecordObservation(string gamePath, long sequence, bool resolved)
        {
            Observations[gamePath] = sequence;
            LatestObservationSequence = Math.Max(LatestObservationSequence, sequence);
            if (resolved)
            {
                _unresolvedGamePaths?.Remove(gamePath);
            }
            else
            {
                (_unresolvedGamePaths ??= new(StringComparer.OrdinalIgnoreCase)).Add(gamePath);
            }
        }
    }

    private sealed class CachedReplacement(string key, string resolvedPath, bool isFileSwap, string hash)
    {
        public string? SingleGamePath { get; private set; }
        public HashSet<string>? SharedGamePaths { get; private set; }
        public int GamePathCount => SharedGamePaths?.Count ?? (SingleGamePath is null ? 0 : 1);
        public string Hash { get; set; } = hash;
        public bool IsFileSwap { get; } = isFileSwap;
        public string Key { get; } = key;
        public string ResolvedPath { get; } = resolvedPath;

        public void AddGamePath(string gamePath)
        {
            if (SharedGamePaths is { } paths)
            {
                paths.Add(gamePath);
            }
            else if (SingleGamePath is { } single)
            {
                SharedGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { single, gamePath };
                SingleGamePath = null;
            }
            else
            {
                SingleGamePath = gamePath;
            }
        }

        public void RemoveGamePath(string gamePath)
        {
            if (SharedGamePaths is { } paths)
            {
                paths.Remove(gamePath);
            }
            else if (string.Equals(SingleGamePath, gamePath, StringComparison.OrdinalIgnoreCase))
            {
                SingleGamePath = null;
            }
        }
    }

    private static MappingChange SetMapping(CachedObjectState state, string gamePath, string resolvedPath, bool isFileSwap,
        string hash, bool isTransientManaged)
    {
        state.GamePaths.TryGetValue(gamePath, out var previous);
        var previousPath = previous?.ResolvedPath;
        var previousHash = previous?.Hash;
        if (previous is not null)
        {
            if (previous.IsFileSwap == isFileSwap
                && string.Equals(previous.ResolvedPath, resolvedPath, StringComparison.Ordinal))
            {
                var mappingChanged = !isFileSwap && !string.Equals(previous.Hash, hash, StringComparison.OrdinalIgnoreCase);
                if (mappingChanged)
                {
                    previous.Hash = hash;
                }
                var trackingChanged = state.SetTransientManaged(gamePath, isTransientManaged);
                return new MappingChange(mappingChanged, trackingChanged, previousPath, previousHash);
            }

            previous.RemoveGamePath(gamePath);
            if (previous.GamePathCount == 0)
            {
                state.Replacements.Remove(previous.Key);
            }
        }

        var key = $"{(isFileSwap ? "swap" : "file")}:{resolvedPath}";
        if (!state.Replacements.TryGetValue(key, out var entry))
        {
            state.Replacements[key] = entry = new CachedReplacement(key, resolvedPath, isFileSwap, hash);
        }
        else if (!isFileSwap)
        {
            entry.Hash = hash;
        }

        entry.AddGamePath(gamePath);
        state.SetTransientManaged(gamePath, isTransientManaged);
        state.GamePaths[gamePath] = entry;
        return new MappingChange(true, false, previousPath, previousHash);
    }

    private static HashSet<FileReplacement> BuildLocalReplacements(CachedObjectState state,
        IReadOnlySet<string>? activeTransientGamePaths = null)
    {
        var localReplacements = new HashSet<FileReplacement>(FileReplacementComparer.Instance);
        if (state.Replacements.Count == 0)
        {
            return localReplacements;
        }

        foreach (var entry in state.Replacements.Values.OrderBy(static entry => entry.ResolvedPath, StringComparer.Ordinal))
        {
            FileReplacement replacement;
            if (entry.SingleGamePath is { } gamePath)
            {
                if (activeTransientGamePaths is not null && state.IsTransientManaged(gamePath)
                    && !activeTransientGamePaths.Contains(gamePath))
                {
                    continue;
                }
                replacement = new FileReplacement([gamePath], entry.ResolvedPath) { Hash = entry.Hash };
            }
            else
            {
                var gamePaths = activeTransientGamePaths is null
                    ? entry.SharedGamePaths!
                    : entry.SharedGamePaths!.Where(path =>
                        !state.IsTransientManaged(path) || activeTransientGamePaths.Contains(path));
                replacement = new FileReplacement([.. gamePaths], entry.ResolvedPath) { Hash = entry.Hash };
                if (replacement.GamePaths.Count == 0)
                {
                    continue;
                }
            }

            localReplacements.Add(replacement);
        }

        return localReplacements;
    }
}