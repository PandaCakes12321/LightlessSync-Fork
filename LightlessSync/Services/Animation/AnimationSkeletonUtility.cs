using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using Microsoft.Extensions.Logging;
using System.Text;

namespace LightlessSync.Services.Animation;

public static class AnimationSkeletonUtility
{
    public static unsafe IReadOnlyList<SkeletonDefinition>? GetActiveSkeletonDefinitions(
        GameObjectHandler handler,
        ILogger? logger = null,
        bool logDetails = false)
    {
        if (handler is null || handler.Address == nint.Zero)
            return null;

        try
        {
            var drawObject = ((Character*)handler.Address)->GameObject.DrawObject;
            if (drawObject == null)
                return null;

            var chara = (CharacterBase*)drawObject;
            var skeleton = chara->Skeleton;
            if (skeleton == null)
                return null;

            var resourceHandles = skeleton->SkeletonResourceHandles;
            var partialCount = skeleton->PartialSkeletonCount;
            if (partialCount <= 0 || resourceHandles == null)
                return null;

            List<SkeletonDefinition> definitions = new(partialCount);
            for (var i = 0; i < partialCount; i++)
            {
                var handle = *(resourceHandles + i);
                if ((nint)handle == nint.Zero)
                    continue;

                if (handle->FileName.Length > 1024)
                    continue;

                var rawName = handle->FileName.ToString();
                if (string.IsNullOrWhiteSpace(rawName))
                    continue;

                var skeletonKey = PapValidationUtility.CanonicalizeSkeletonKey(rawName);
                if (string.IsNullOrEmpty(skeletonKey))
                    skeletonKey = $"partial{i}";

                var boneCount = handle->BoneCount;
                if (boneCount == 0)
                    continue;

                var havokSkeleton = handle->HavokSkeleton;
                if ((nint)havokSkeleton == nint.Zero)
                    continue;

                var definition = CreateSkeletonDefinition(rawName, skeletonKey, havokSkeleton, boneCount);
                if (definition == null)
                    continue;

                definition = definition with
                {
                    SkeletonId = handle->SkeletonData.CharacterId,
                    AnimationTargets = i switch
                    {
                        0 => AnimationSkeletonTarget.Body | (partialCount < 2 || resourceHandles[1] == null
                            ? AnimationSkeletonTarget.Face : AnimationSkeletonTarget.None),
                        1 => AnimationSkeletonTarget.Face,
                        _ => AnimationSkeletonTarget.None,
                    },
                    NormalizedName = $"{definition.NormalizedName}|partial:{i}",
                };
                definition = definition with { RetargetSources = SkeletonRetargeting.ReadSources(definition, handle) };
                definitions.Add(definition);

                if (logDetails)
                {
                    logger?.LogTrace("Local skeleton raw file='{raw}', key='{key}', boneCount={count}",
                        rawName,
                        skeletonKey,
                        boneCount);
                }
            }

            definitions.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.NormalizedName, right.NormalizedName));
            return definitions.Count == 0 ? null : definitions;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not process skeleton data");
            return null;
        }
    }

    public static void DumpLocalSkeletonIndices(
        GameObjectHandler handler,
        ILogger logger,
        string? filter = null)
    {
        var skeletons = GetActiveSkeletonDefinitions(handler, logger);
        if (skeletons == null)
        {
            logger.LogTrace("DumpLocalSkeletonIndices: local skeleton indices are null or not found");
            return;
        }

        var keys = skeletons
            .Select(static skeleton => skeleton.NormalizedName)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        logger.LogTrace("Local skeleton indices found ({count}): {keys}",
            keys.Length,
            string.Join(", ", keys));

        if (string.IsNullOrWhiteSpace(filter))
            return;

        var hits = keys.Where(key =>
                key.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        logger.LogTrace("DumpLocalSkeletonIndices filter='{filter}' hits ({count}): {keys}",
            filter,
            hits.Length,
            string.Join(", ", hits));
    }

    public static unsafe SkeletonDefinition? CreateSkeletonDefinition(
        string rawName,
        string bucketKey,
        hkaSkeleton* skeleton,
        uint boneCountHint,
        string? identity = null,
        string? gamePath = null,
        string? resolvedPath = null)
    {
        if (skeleton == null || skeleton->Bones.Length <= 0 || !SkeletonMappingValidator.HasValidArrayShape(skeleton->Bones))
            return null;

        var skeletonBoneCount = (uint)skeleton->Bones.Length;
        var maxExclusive = boneCountHint == 0
            ? skeletonBoneCount
            : Math.Min(skeletonBoneCount, boneCountHint);
        if (maxExclusive == 0)
            return null;

        int capacity = (int)Math.Min(maxExclusive, ushort.MaxValue + 1u);
        Dictionary<string, ushort> boneNameToIndex = new(capacity, StringComparer.OrdinalIgnoreCase);
        Dictionary<ushort, string> indexToBoneName = new(capacity);
        for (uint boneIndex = 0; boneIndex < maxExclusive && boneIndex <= ushort.MaxValue; boneIndex++)
        {
            var name = skeleton->Bones[(int)boneIndex].Name.String;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var shortIndex = (ushort)boneIndex;
            boneNameToIndex[name] = shortIndex;
            indexToBoneName[shortIndex] = name;
        }

        if (boneNameToIndex.Count == 0)
            return null;

        return new SkeletonDefinition(
            rawName,
            NormalizeSkeletonName(rawName),
            bucketKey,
            (int)maxExclusive,
            string.IsNullOrWhiteSpace(identity) ? NormalizeSkeletonName(rawName) : identity,
            gamePath,
            resolvedPath,
            boneNameToIndex,
            indexToBoneName);
    }

    public static bool TryBuildIncomingSkeletonIdentity(AnimationSkeletonSourceFile source, out string identity)
    {
        identity = string.Empty;
        if (string.IsNullOrWhiteSpace(source.GamePath) || string.IsNullOrWhiteSpace(source.Hash))
            return false;

        identity = BuildIncomingSkeletonIdentity(source.GamePath, source.Hash);
        return true;
    }

    public static string BuildIncomingSkeletonIdentity(string gamePath, string hash)
        => $"INCOMING|{gamePath}|{hash}".ToUpperInvariant();

    public static bool IsIncomingSkeletonIdentity(string identity)
        => identity.StartsWith("INCOMING|", StringComparison.OrdinalIgnoreCase);

    public static string BuildVanillaSkeletonIdentity(string gamePath)
        => $"VANILLA|{NormalizeSkeletonName(gamePath)}".ToUpperInvariant();

    public static bool IsVanillaSkeletonIdentity(string identity)
        => identity.StartsWith("VANILLA|", StringComparison.OrdinalIgnoreCase);

    public static string? NormalizeCacheResolvedPath(string identity, string? resolvedPath)
        => IsIncomingSkeletonIdentity(identity) ? null : resolvedPath;

    public static SkeletonDefinition NormalizeSkeletonDefinitionForCache(SkeletonDefinition definition)
    {
        var normalizedResolvedPath = NormalizeCacheResolvedPath(definition.Identity, definition.ResolvedPath);
        bool sourcesNeedNormalization = definition.RetargetSources.Any(static source =>
            IsIncomingSkeletonIdentity(source.Identity) && source.ResolvedPath != null);
        if (string.Equals(normalizedResolvedPath, definition.ResolvedPath, StringComparison.Ordinal) && !sourcesNeedNormalization)
            return definition;

        return definition with
        {
            ResolvedPath = normalizedResolvedPath,
            RetargetSources = sourcesNeedNormalization
                ? definition.RetargetSources.Select(NormalizeSkeletonDefinitionForCache).ToArray()
                : definition.RetargetSources,
        };
    }

    internal static bool HasSameBoneLayout(SkeletonDefinition expected, SkeletonDefinition actual)
    {
        if (expected.BoneCount != actual.BoneCount || expected.IndexToBoneName.Count != actual.IndexToBoneName.Count)
            return false;
        foreach (var (index, name) in expected.IndexToBoneName)
            if (!actual.IndexToBoneName.TryGetValue(index, out var actualName)
             || !string.Equals(name, actualName, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    public static void AddDefinitionToBucket(
        SkeletonDefinition definition,
        IDictionary<string, List<SkeletonDefinition>> definitionsByBucket)
    {
        if (!definitionsByBucket.TryGetValue(definition.BucketKey, out var bucketDefinitions))
            definitionsByBucket[definition.BucketKey] = bucketDefinitions = [];

        bucketDefinitions.RemoveAll(existing =>
            string.Equals(existing.NormalizedName, definition.NormalizedName, StringComparison.OrdinalIgnoreCase));
        bucketDefinitions.Add(definition);
    }

    public static string BuildSkeletonDefinitionSignature(IReadOnlyCollection<SkeletonDefinition> definitions)
    {
        StringBuilder builder = new(definitions.Count * 96);
        foreach (var definition in definitions
                     .OrderBy(static definition => definition.NormalizedName, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static definition => definition.BoneCount))
        {
            builder.Append(definition.NormalizedName)
                .Append(':')
                .Append(definition.BoneCount)
                .Append(':')
                .Append(definition.Identity)
                .Append(':')
                .Append(definition.GamePath)
                .Append(':')
                .Append(definition.AnimationTargets)
                .Append(':')
                .Append(definition.SkeletonId)
                .Append('|');
            foreach (var source in definition.RetargetSources.OrderBy(static source => source.SkeletonId))
                builder.Append(source.SkeletonId).Append(':').Append(source.BoneCount).Append(':').Append(source.Identity).Append('|');
        }

        return AnimationCacheUtility.HashSignature(builder);
    }

    internal static TargetSkeletonDefinitionSet BuildTargetSkeletonDefinitionSet(
        IReadOnlyCollection<SkeletonDefinition> definitions, string? targetKind = null)
    {
        Dictionary<string, SkeletonDefinition> exact = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<SkeletonDefinition>> byBucket = new(StringComparer.OrdinalIgnoreCase);
        List<SkeletonDefinition> ordered = new(definitions.Count);

        foreach (var definition in definitions)
        {
            if (targetKind != null && !AnimationTargetUtility.IsSkeletonKind(definition, targetKind))
                continue;

            if (exact.TryGetValue(definition.NormalizedName, out var existing))
                ordered.Remove(existing);

            exact[definition.NormalizedName] = definition;
            ordered.Add(definition);
            AddDefinitionToBucket(definition, byBucket);
        }

        return new TargetSkeletonDefinitionSet(string.Empty, exact, byBucket, ordered, ordered.FirstOrDefault());
    }

    public static string NormalizeSkeletonName(string? rawName)
        => string.IsNullOrWhiteSpace(rawName)
            ? string.Empty
            : rawName.Replace('\\', '/').Trim().ToLowerInvariant();

    public static Dictionary<string, SkeletonDefinition> BuildDefinitionMap(IReadOnlyList<SkeletonDefinition>? definitions)
    {
        if (definitions == null || definitions.Count == 0)
            return new Dictionary<string, SkeletonDefinition>(StringComparer.OrdinalIgnoreCase);

        return definitions.ToDictionary(
            static definition => definition.NormalizedName,
            static definition => definition,
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads per-partial skeleton data from the live DrawObject for debug/validation UI.
    /// Must be called on the framework thread.
    /// </summary>
    public static unsafe List<RenderedPartialSkeleton>? GetRenderedPartialSkeletons(
        GameObjectHandler handler)
    {
        if (handler is null || handler.Address == nint.Zero)
            return null;

        try
        {
            var drawObject = ((Character*)handler.Address)->GameObject.DrawObject;
            if (drawObject == null)
                return null;

            var chara = (CharacterBase*)drawObject;
            if (chara->GetModelType() != CharacterBase.ModelType.Human)
                return null;

            var skeleton = chara->Skeleton;
            if (skeleton == null)
                return null;

            var resHandles = skeleton->SkeletonResourceHandles;
            var partialCount = skeleton->PartialSkeletonCount;
            if (partialCount <= 0)
                return null;

            var partialSkeletons = skeleton->PartialSkeletons;

            var result = new List<RenderedPartialSkeleton>();
            for (int i = 0; i < partialCount; i++)
            {
                var handle = *(resHandles + i);

                string rawName = "";
                string skeletonKey = "";
                int handleBoneCount = 0;

                if ((nint)handle != nint.Zero)
                {
                    if (handle->FileName.Length <= 1024)
                        rawName = handle->FileName.ToString() ?? "";
                    skeletonKey = PapValidationUtility.CanonicalizeSkeletonKey(rawName);
                    handleBoneCount = (int)handle->BoneCount;

                    if (string.IsNullOrEmpty(skeletonKey))
                    {
                        var charId = handle->SkeletonData.CharacterId;
                        if (charId > 0 && charId < 0xFFFF)
                            skeletonKey = $"c{charId:D4}";
                    }
                }

                int havokBoneCount = 0;
                if (partialSkeletons != null)
                {
                    var partialSkel = &partialSkeletons[i];
                    var havokAnimSkel = partialSkel->GetHavokAnimatedSkeleton(0);
                    if ((nint)havokAnimSkel != nint.Zero
                        && (nint)havokAnimSkel->Skeleton != nint.Zero)
                    {
                        havokBoneCount = havokAnimSkel->Skeleton->Bones.Length;
                    }
                }

                result.Add(new RenderedPartialSkeleton(
                    i, rawName, skeletonKey, handleBoneCount, havokBoneCount,
                    HandleIsNull: (nint)handle == nint.Zero));
            }

            return result;
        }
        catch
        {
            return null;
        }
    }
}
