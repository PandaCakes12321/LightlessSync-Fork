using LightlessSync.API.Data.Enum;

using LightlessSync.Utils;
using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Configurations;

public class TransientConfig : ILightlessConfiguration
{
    public ConcurrentDictionary<string, TransientPlayerConfig> TransientConfigs { get; set; } = [];
    public int Version { get; set; } = 4;

    public readonly record struct MinionOrMountIdentity(byte ObjectKind, uint DataId)
    {
        public bool IsValid => ObjectKind != 0 && DataId != 0;
    }

    public sealed class MinionOrMountTransientCache
    {
        public uint DataId { get; set; }
        public List<string> GamePaths { get; set; } = [];
    }

    public class TransientPlayerConfig
    {
        public SnapshotList<string> GlobalPersistentCache { get; set; } = [];
        public ConcurrentDictionary<uint, SnapshotList<string>> JobSpecificCache { get; set; } = [];
        public ConcurrentDictionary<uint, SnapshotList<string>> JobSpecificPetCache { get; set; } = [];
        public Dictionary<byte, MinionOrMountTransientCache> MinionOrMountCaches { get; set; } = [];

        private readonly Lock _cacheLock = new();

        public TransientPlayerConfig()
        {

        }

        private bool ElevateIfNeeded(uint jobId, string gamePath)
        {
            // check if it's in the job cache of other jobs and elevate if needed
            foreach (var kvp in JobSpecificCache)
            {
                if (kvp.Key == jobId) continue;

                // elevate if the gamepath is included somewhere else
                if (kvp.Value.Contains(gamePath, StringComparer.Ordinal))
                {
                    JobSpecificCache[kvp.Key].Remove(gamePath);
                    GlobalPersistentCache.Add(gamePath);
                    return true;
                }
            }

            return false;
        }

        public int RemovePath(string gamePath, ObjectKind objectKind)
        {
            lock (_cacheLock)
            {
                int removedEntries = 0;
                if (objectKind == ObjectKind.Player)
                {
                    if (GlobalPersistentCache.Remove(gamePath)) removedEntries++;
                    foreach (var kvp in JobSpecificCache)
                    {
                        if (kvp.Value.Remove(gamePath)) removedEntries++;
                    }
                }
                if (objectKind == ObjectKind.Pet)
                {
                    foreach (var kvp in JobSpecificPetCache)
                    {
                        if (kvp.Value.Remove(gamePath)) removedEntries++;
                    }
                }
                return removedEntries;
            }
        }

        public void AddOrElevate(uint jobId, string gamePath)
        {
            lock (_cacheLock)
            {
                AddOrElevateUnsafe(jobId, NormalizePath(gamePath));
            }
        }

        public HashSet<string> CapturePlayerPaths(uint jobId)
        {
            lock (_cacheLock)
            {
                JobSpecificCache.TryGetValue(jobId, out var jobPaths);
                return GlobalPersistentCache.Snapshot.Concat(jobPaths?.Snapshot ?? [])
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        public void AddPetPaths(uint jobId, IEnumerable<string> gamePaths)
        {
            lock (_cacheLock)
            {
                var petCache = JobSpecificPetCache.GetOrAdd(jobId, static _ => new());
                foreach (var gamePath in gamePaths)
                {
                    if (!string.IsNullOrEmpty(gamePath))
                        petCache.Add(gamePath);
                }
            }
        }

        public void ClearPlayerPaths(uint? jobId)
        {
            lock (_cacheLock)
            {
                if (jobId is null)
                    GlobalPersistentCache.Clear();
                else if (JobSpecificCache.TryGetValue(jobId.Value, out var paths))
                    paths.Clear();
            }
        }

        public int ClearAllPaths()
        {
            lock (_cacheLock)
            {
                var removedEntries = GlobalPersistentCache.Count
                    + JobSpecificCache.Values.Sum(static paths => paths.Count)
                    + JobSpecificPetCache.Values.Sum(static paths => paths.Count)
                    + MinionOrMountCaches.Values.Sum(static cache => cache?.GamePaths.Count ?? 0);

                GlobalPersistentCache.Clear();
                JobSpecificCache.Clear();
                JobSpecificPetCache.Clear();

                var emptiedCaches = new Dictionary<byte, MinionOrMountTransientCache>();
                foreach (var (objectKind, cache) in MinionOrMountCaches)
                {
                    if (cache is not null)
                        emptiedCaches[objectKind] = new() { DataId = cache.DataId };
                }

                MinionOrMountCaches = emptiedCaches;
                return removedEntries;
            }
        }

        public bool ReplaceMinionOrMountIdentity(MinionOrMountIdentity identity)
        {
            lock (_cacheLock)
            {
                if (!identity.IsValid)
                {
                    return false;
                }

                if (MinionOrMountCaches.TryGetValue(identity.ObjectKind, out var cache) &&
                    cache is not null &&
                    cache.DataId == identity.DataId)
                {
                    return false;
                }

                MinionOrMountCaches = new Dictionary<byte, MinionOrMountTransientCache>(MinionOrMountCaches)
                {
                    [identity.ObjectKind] = new() { DataId = identity.DataId }
                };
                return true;
            }
        }

        public bool TryGetMinionOrMountPaths(MinionOrMountIdentity identity, out IReadOnlyList<string> gamePaths)
        {
            lock (_cacheLock)
            {
                if (!TryGetMinionOrMountCacheUnsafe(identity, out var cache))
                {
                    gamePaths = [];
                    return false;
                }

                gamePaths = cache.GamePaths;
                return true;
            }
        }

        public int AddMinionOrMountPaths(MinionOrMountIdentity identity, IEnumerable<string> gamePaths)
        {
            lock (_cacheLock)
            {
                if (!TryGetMinionOrMountCacheUnsafe(identity, out var cache))
                {
                    return 0;
                }

                var seen = new HashSet<string>(cache.GamePaths, StringComparer.OrdinalIgnoreCase);
                var updatedPaths = new List<string>(cache.GamePaths);
                var added = 0;
                foreach (var gamePath in gamePaths)
                {
                    var normalized = NormalizePath(gamePath);
                    if (string.IsNullOrEmpty(normalized) || !seen.Add(normalized))
                    {
                        continue;
                    }

                    updatedPaths.Add(normalized);
                    added++;
                }

                if (added != 0)
                {
                    ReplaceMinionOrMountCacheUnsafe(identity, updatedPaths);
                }

                return added;
            }
        }

        public int RemoveMinionOrMountPaths(MinionOrMountIdentity identity, IEnumerable<string> gamePaths)
        {
            lock (_cacheLock)
            {
                if (!TryGetMinionOrMountCacheUnsafe(identity, out var cache))
                {
                    return 0;
                }

                var pathsToRemove = gamePaths.Select(NormalizePath)
                    .Where(static path => !string.IsNullOrEmpty(path))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (pathsToRemove.Count == 0)
                {
                    return 0;
                }

                var updatedPaths = cache.GamePaths.Where(path => !pathsToRemove.Contains(path)).ToList();
                var removed = cache.GamePaths.Count - updatedPaths.Count;
                if (removed != 0)
                {
                    ReplaceMinionOrMountCacheUnsafe(identity, updatedPaths);
                }

                return removed;
            }
        }

        private void AddOrElevateUnsafe(uint jobId, string gamePath)
        {
            if (string.IsNullOrEmpty(gamePath))
            {
                return;
            }

            if (GlobalPersistentCache.Contains(gamePath, StringComparer.Ordinal))
            {
                return;
            }

            if (ElevateIfNeeded(jobId, gamePath))
            {
                return;
            }

            var jobCache = JobSpecificCache.GetOrAdd(jobId, static _ => new());

            if (!jobCache.Contains(gamePath, StringComparer.Ordinal))
            {
                jobCache.Add(gamePath);
            }
        }

        public bool NormalizePaths(out int removedEntries)
        {
            lock (_cacheLock)
            {
                var changed = false;
                removedEntries = 0;

                GlobalPersistentCache = NormalizeList(GlobalPersistentCache.Snapshot, ref changed, ref removedEntries);

                foreach (var jobId in JobSpecificCache.Keys.ToList())
                {
                    JobSpecificCache[jobId] = NormalizeList(JobSpecificCache[jobId].Snapshot, ref changed, ref removedEntries);
                }

                foreach (var jobId in JobSpecificPetCache.Keys.ToList())
                {
                    JobSpecificPetCache[jobId] = NormalizeList(JobSpecificPetCache[jobId].Snapshot, ref changed, ref removedEntries);
                }

                var normalizedCaches = new Dictionary<byte, MinionOrMountTransientCache>();
                foreach (var (objectKind, cache) in MinionOrMountCaches.ToList())
                {
                    if (objectKind == 0 || cache is null || cache.DataId == 0)
                    {
                        removedEntries += cache?.GamePaths.Count ?? 0;
                        changed = true;
                        continue;
                    }

                    var normalizedPaths = NormalizeList(cache.GamePaths, ref changed, ref removedEntries);
                    normalizedCaches[objectKind] = new MinionOrMountTransientCache
                    {
                        DataId = cache.DataId, GamePaths = [.. normalizedPaths]
                    };
                }

                MinionOrMountCaches = normalizedCaches;
                return changed;
            }
        }

        public bool RepairHumanCommonEmotePetCache(out int movedEntries)
        {
            lock (_cacheLock)
            {
                movedEntries = 0;

                foreach (var kvp in JobSpecificPetCache)
                {
                    var petCache = kvp.Value;
                    var snapshot = petCache.Snapshot;
                    for (var index = snapshot.Count - 1; index >= 0; index--)
                    {
                        var normalized = NormalizePath(snapshot[index]);
                        if (!IsHumanCommonEmotePapPath(normalized))
                        {
                            continue;
                        }

                        petCache.Remove(snapshot[index]);
                        AddOrElevateUnsafe(kvp.Key, normalized);
                        movedEntries++;
                    }
                }

                return movedEntries > 0;
            }
        }

        public bool RemovePetSnapshotResources(out int removedEntries)
        {
            lock (_cacheLock)
            {
                removedEntries = 0;
                foreach (var petCache in JobSpecificPetCache.Values)
                {
                    foreach (var path in petCache.Snapshot)
                    {
                        if (IsPetSnapshotResourcePath(path) && petCache.Remove(path))
                            ++removedEntries;
                    }
                }

                return removedEntries > 0;
            }
        }

        private static SnapshotList<string> NormalizeList(IReadOnlyList<string> entries, ref bool changed, ref int removedEntries)
        {
            if (entries.Count == 0)
                return [];

            SnapshotList<string> result = [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                var normalized = NormalizePath(entry);
                if (string.IsNullOrEmpty(normalized))
                {
                    changed = true;
                    continue;
                }

                if (!string.Equals(entry, normalized, StringComparison.Ordinal))
                {
                    changed = true;
                }

                if (seen.Add(normalized))
                {
                    result.Add(normalized);
                }
                else
                {
                    changed = true;
                }
            }

            removedEntries += entries.Count - result.Count;

            return result;
        }

        private bool TryGetMinionOrMountCacheUnsafe(MinionOrMountIdentity identity, out MinionOrMountTransientCache cache)
        {
            if (identity.IsValid &&
                MinionOrMountCaches.TryGetValue(identity.ObjectKind, out var candidate) &&
                candidate is not null &&
                candidate.DataId == identity.DataId)
            {
                cache = candidate;
                return true;
            }

            cache = null!;
            return false;
        }

        private void ReplaceMinionOrMountCacheUnsafe(MinionOrMountIdentity identity, List<string> gamePaths)
        {
            MinionOrMountCaches = new Dictionary<byte, MinionOrMountTransientCache>(MinionOrMountCaches)
            {
                [identity.ObjectKind] = new() { DataId = identity.DataId, GamePaths = gamePaths }
            };
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;

            return path.Replace("\\", "/", StringComparison.Ordinal).ToLowerInvariant();
        }

        public static bool IsHumanCommonEmotePapPath(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            var normalized = NormalizePath(path);
            return normalized.StartsWith("chara/human/", StringComparison.Ordinal)
                && normalized.Contains("/animation/", StringComparison.Ordinal)
                && normalized.Contains("/bt_common/emote/", StringComparison.Ordinal)
                && normalized.EndsWith(".pap", StringComparison.Ordinal);
        }

        public static bool IsPetSnapshotResourcePath(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            return AssetPathClassifier.IsSklbPath(NormalizePath(path));
        }
    }
}
