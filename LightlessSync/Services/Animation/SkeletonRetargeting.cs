using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Serialize.Util;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;

namespace LightlessSync.Services.Animation;

internal static unsafe class SkeletonRetargeting
{
    internal sealed class SourceCapture(SkeletonDefinition destination, hkaSkeleton* target)
    {
        private Dictionary<uint, (nint Pointer, SkeletonDefinition Definition)>? _sources;
        private HashSet<uint>? _conflicts;

        internal SkeletonDefinition? Add(uint id, hkaSkeletonMapper* mapper)
        {
            if (mapper == null || _conflicts?.Contains(id) == true)
                return null;
            (nint Pointer, SkeletonDefinition Definition) previous = default;
            bool found = _sources != null && _sources.TryGetValue(id, out previous);
            if (found && previous.Pointer == (nint)mapper->Mapping.SkeletonA.ptr
                && mapper->Mapping.SkeletonB.ptr == target)
                return null;

            SkeletonDefinition? source = CreateSource(destination, id, mapper, target);
            if (source == null)
                return null;
            if (previous.Definition is { } existing)
            {
                if (!AnimationSkeletonUtility.HasSameBoneLayout(existing, source))
                {
                    _sources!.Remove(id);
                    (_conflicts ??= []).Add(id);
                }
                return null;
            }
            (_sources ??= new(4)).Add(id, ((nint)mapper->Mapping.SkeletonA.ptr, source));
            return source;
        }

        internal IReadOnlyList<SkeletonDefinition> GetSources() => _sources == null ? []
            : _sources.Values.Select(static source => source.Definition).OrderBy(static source => source.SkeletonId).ToArray();
    }

    internal static IReadOnlyList<SkeletonDefinition> ReadSources(SkeletonDefinition destination, SkeletonResourceHandle* handle)
    {
        if (handle == null || (handle->SkeletonMapperDict1.Count == 0 && handle->SkeletonMapperDict2.Count == 0))
            return [];
        SourceCapture capture = new(destination, handle->HavokSkeleton);
        foreach (var entry in handle->SkeletonMapperDict1)
            capture.Add(entry.Item1, entry.Item2.Value);
        foreach (var entry in handle->SkeletonMapperDict2)
            capture.Add(entry.Item1, entry.Item2.Value);
        return capture.GetSources();
    }

    internal static SkeletonDefinition? CreateSource(SkeletonDefinition destination, uint sourceId,
        hkaSkeletonMapper* mapper, hkaSkeleton* target)
    {
        if (sourceId == uint.MaxValue || sourceId == destination.SkeletonId
         || !SkeletonMappingValidator.TryValidateRetargetSource(mapper, target))
            return null;
        hkaSkeleton* source = mapper->Mapping.SkeletonA.ptr;
        SkeletonDefinition? definition = AnimationSkeletonUtility.CreateSkeletonDefinition(
            source->Name.String ?? destination.RawName, destination.BucketKey, source, (uint)source->Bones.Length,
            destination.Identity, destination.GamePath, destination.ResolvedPath);
        return definition is null ? null : definition with { SkeletonId = sourceId };
    }

    internal static IReadOnlyList<SkeletonDefinition> ReadSources(SkeletonDefinition destination,
        hkaSkeleton* target, hkRootLevelContainer* root, SkeletonFileData file,
        Action<SkeletonDefinition, nint> capturePose)
    {
        if (root == null || !SkeletonMappingValidator.HasValidArrayShape(root->NamedVariants))
            return [];
        SourceCapture capture = new(destination, target);
        int next = 0;
        foreach (uint sourceId in file.MapperSkeletonIds)
        {
            if (sourceId == uint.MaxValue || (sourceId >> 16) is 4 or 5)
                continue;
            // Mapper registration follows container order, independently of display names.
            for (int dictionary = 0; dictionary < file.MappersPerSource; ++dictionary)
            {
                hkaSkeletonMapper* mapper = null;
                while (next < root->NamedVariants.Length)
                {
                    var variant = root->NamedVariants[next++];
                    if (!string.Equals(variant.ClassName.String, "hkaSkeletonMapper", StringComparison.Ordinal))
                        continue;
                    mapper = (hkaSkeletonMapper*)variant.Variant.ptr;
                    break;
                }
                if (mapper == null)
                    return [];
                if (capture.Add(sourceId, mapper) is { } source)
                    capturePose(source, (nint)mapper->Mapping.SkeletonA.ptr);
            }
        }
        return capture.GetSources();
    }

    internal static string ReferencePoseIdentity(SkeletonDefinition definition)
        => definition.SkeletonId is { } id ? $"{definition.Identity}|SKELETON:{id:X8}" : definition.Identity;
}
