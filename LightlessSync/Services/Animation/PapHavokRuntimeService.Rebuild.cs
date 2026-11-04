using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using FFXIVClientStructs.Havok.Common.Base.Object;
using FFXIVClientStructs.Havok.Common.Base.System.IO.IStream;
using FFXIVClientStructs.Havok.Common.Base.System.IO.OStream;
using FFXIVClientStructs.Havok.Common.Base.Types;
using FFXIVClientStructs.Havok.Common.Serialize.Resource;
using FFXIVClientStructs.Havok.Common.Serialize.Util;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal sealed partial class PapHavokRuntimeService
{
    // created using https://github.com/0ceal0t/Dalamud-VFXEditor > full credit to 0ceal0t for VFXEeditor
    private const string HavokInterleavedVtblSig = "48 89 07 48 8B CD 48 89 77 38";
    private const string HavokSplineCtorSig = "48 89 5C 24 ?? 57 48 83 EC 40 48 8B DA 48 8B F9 E8 ?? ?? ?? ?? 48 8D 05 ?? ?? ?? ??";
    private const string HavokInterleavedConversionCtorSig = "48 89 5C 24 ?? 48 89 6C 24 ?? 56 57 41 55 41 56 41 57 48 83 EC ?? 0F 29 74 24";
    private const string PapAlreadyFitsIncomingTargetStateReason = "PAP already fit incoming target skeleton state";
    private const uint HavokPackfileMagic0 = 0x57E0E057;
    private const uint HavokPackfileMagic1 = 0x10C0C010;
    private const uint HavokTagfileMagic0 = 0xCAB00D1E;
    private const uint HavokTagfileMagic1 = 0xD011FACE;
    private const int HavokBinaryHeaderSize = 64;
    private const int MaxHavokPayloadBytes = 64 * 1024 * 1024;

    /// <summary> releases native rebuild resources after restoring the original animation graph </summary>
    internal sealed unsafe class RebuildScope : IDisposable
    {
        private bool _disposed;
        private hkResource* _resource;

        public PapRebuildAllocations Allocations { get; } = new();
        private PapAnimationReplacement? _replacements;
        public PapAnimationReplacement Replacements => _replacements ??= new(AnimationContainer);

        /// <summary>
        /// The root container from the loaded HKX resource. Only valid after TryLoadPapResource.
        /// </summary>
        public hkRootLevelContainer* RootContainer { get; private set; }

        /// <summary>
        /// The animation container from the loaded HKX resource. Only valid after TryLoadPapResource.
        /// </summary>
        public hkaAnimationContainer* AnimationContainer { get; private set; }
        public HashSet<nint> SharedInterleavedAnimations { get; private set; } = [];
        public PapAnnotationRepair AnnotationRepair { get; } = new();

        public void ApplyReplacements() => _replacements?.Apply(Allocations);

        /// <summary>
        /// Loads an HKX resource from PAP bytes, extracts the animation container, and tracks
        /// the resource for cleanup. Combines TryLoadHavokResourceFromBytes +
        /// TryGetHavokAnimationContainer into one call.
        /// </summary>
        public bool TryLoadPapResource(PreparedPapHavok papHavokBytes, out string failureReason)
        {
            if (!TryLoadPapHavokResourceFromBytes(papHavokBytes, out _resource, out failureReason))
                return false;

            if (!TryGetHavokAnimationContainer(_resource, out var rootContainer, out var animContainer, out failureReason))
                return false;

            RootContainer = rootContainer;
            AnimationContainer = animContainer;
            SharedInterleavedAnimations = FindSharedInterleavedAnimations(animContainer);
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            using var profile = OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild.release");
            AnnotationRepair.Dispose();
            _replacements?.Dispose();
            if (_resource != null)
                ((hkReferencedObject*)_resource)->RemoveReference();
            Allocations.Dispose();
        }
    }

    internal readonly record struct PapHavokFileRebuildResult(bool Success, bool Changed, string Reason);

    private sealed class AccessCacheEntry<TValue>
    {
        public AccessCacheEntry(TValue value)
        {
            Value = value;
            LastAccessUtc = DateTime.UtcNow;
        }

        public TValue Value { get; }
        public DateTime LastAccessUtc { get; set; }
    }

    private enum CompressedSalvageOutputKind
    {
        Interleaved,
        Spline,
    }

    private sealed record TargetSkeletonSelectionCacheEntry(
        bool Success,
        SkeletonDefinition? TargetDefinition,
        string FailureReason);

    internal delegate bool TryReadSkeletonFileDelegate(out SkeletonFileData? file, out string failureReason);

    private sealed class TargetTrackStripPlan : IDisposable
    {
        private int[]? _keptTrackIndices;
        private short[]? _keptBoneIndices;

        public TargetTrackStripPlan(int[] keptTrackIndices, short[] keptBoneIndices, int keptCount, int removedTrackCount)
        {
            _keptTrackIndices = keptTrackIndices;
            _keptBoneIndices = keptBoneIndices;
            KeptCount = keptCount;
            RemovedTrackCount = removedTrackCount;
        }

        public int KeptCount { get; }
        public int RemovedTrackCount { get; }

        public ReadOnlySpan<int> KeptTrackIndices
            => _keptTrackIndices is null ? ReadOnlySpan<int>.Empty : _keptTrackIndices.AsSpan(0, KeptCount);

        public ReadOnlySpan<short> KeptBoneIndices
            => _keptBoneIndices is null ? ReadOnlySpan<short>.Empty : _keptBoneIndices.AsSpan(0, KeptCount);

        public void Dispose()
        {
            if (_keptTrackIndices != null)
            {
                ArrayPool<int>.Shared.Return(_keptTrackIndices);
                _keptTrackIndices = null;
            }

            if (_keptBoneIndices != null)
            {
                ArrayPool<short>.Shared.Return(_keptBoneIndices);
                _keptBoneIndices = null;
            }
        }
    }

    private readonly Dictionary<string, AccessCacheEntry<IReadOnlyDictionary<string, SkeletonDefinition>>> _incomingSkeletonDefinitionCache = new(StringComparer.Ordinal);
    private const int MaxIncomingSkeletonDefinitionCacheEntries = 128;
    private readonly Dictionary<string, AccessCacheEntry<TargetSkeletonDefinitionSet>> _targetSkeletonDefinitionCache = new(StringComparer.Ordinal);
    private const int MaxTargetSkeletonDefinitionCacheEntries = 128;
    internal sealed record SkeletonReferencePose(hkQsTransformf[] Transforms, float[]? Floats)
    {
        internal hkaSkeleton.Partition[]? Partitions { get; init; }
        internal int BoneCount { get; init; }
    }

    internal readonly record struct DecompressionLayout(int TransformCount, int FloatCount);

    private readonly Dictionary<string, AccessCacheEntry<SkeletonReferencePose>> _skeletonReferencePoseCache = new(StringComparer.Ordinal);
    private const int MaxSkeletonReferencePoseCacheEntries = 128;

    private unsafe delegate HkaSplineCompressedAnimation* HavokSplineCtorDelegate(
        HkaSplineCompressedAnimation* spline,
        HkaInterleavedUncompressedAnimation* interleaved);

    // hkaInterleavedUncompressedAnimation(const hkaAnimation& source) decompresses animations
    // to interleaved format by calling sampleTracks per frame.
    private unsafe delegate HkaInterleavedUncompressedAnimation* HavokInterleavedConversionCtorDelegate(
        HkaInterleavedUncompressedAnimation* destination,
        hkaAnimation* sourceAnimation);

    // Scalar deleting destructor from vtable[0]. flags=0 frees internal Havok-allocated
    // arrays (Transforms, Floats) without freeing the struct itself.
    private unsafe delegate void* HavokInterleavedDtorDelegate(
        HkaInterleavedUncompressedAnimation* animation,
        ulong flags);

    [StructLayout(LayoutKind.Sequential)]
    internal struct HkaInterleavedUncompressedAnimation
    {
        public hkaAnimation Animation;
        public hkArray<hkQsTransformf> Transforms;
        public hkArray<float> Floats;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HkaSplineCompressedAnimation
    {
        public hkaAnimation Animation;
        public int NumFrames;
        public int NumBlocks;
        public int MaxFramesPerBlock;
        public int MaskAndQuantizationSize;
        public float BlockDuration;
        public float BlockInverseDuration;
        public float FrameDuration;
        public uint Padding1;
        public hkArray<uint> BlockOffsets;
        public hkArray<uint> FloatBlockOffsets;
        public hkArray<uint> TransformOffsets;
        public hkArray<uint> FloatOffsets;
        public hkArray<byte> Data;
        public int Endian;
        public uint Padding2;
    }

    // m_skeleton is null after HKX deserialization.
    // We set it to a dummy skeleton before calling the conversion ctor.
    [StructLayout(LayoutKind.Explicit, Size = 0xC0)]
    internal unsafe struct HkaPredictiveCompressedAnimation
    {
        [FieldOffset(0x00)] public hkaAnimation Animation;
        [FieldOffset(0x48)] public hkArray<ushort> IntData;
        [FieldOffset(0x60)] public int PresenceMaskOffset;
        [FieldOffset(0x6C)] public int DynamicFloatIndicesOffset;
        [FieldOffset(0x70)] public int StaticTransformIndicesOffset;
        [FieldOffset(0x78)] public int RotationIndicesOffset;
        [FieldOffset(0x9C)] public int NumBones;
        [FieldOffset(0xA0)] public int NumFloatSlots;
        [FieldOffset(0xA4)] public int NumFrames;
        [FieldOffset(0xB0)] public hkaSkeleton* Skeleton;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x58)]
    internal unsafe struct HkaQuantizedCompressedAnimation
    {
        [FieldOffset(0x00)] public hkaAnimation Animation;
        [FieldOffset(0x38)] public hkArray<byte> Data;
        [FieldOffset(0x50)] public hkaSkeleton* Skeleton;
    }

    private IntPtr ResolveHavokInterleavedAnimationVtbl(ISigScanner sigScanner)
    {
        try
        {
            var interleavedVtbl = sigScanner.ScanText(HavokInterleavedVtblSig) - 4;
            var interleavedVtblOffset = Marshal.ReadInt32(interleavedVtbl);
            return interleavedVtbl + 4 + interleavedVtblOffset;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Havok interleaved animation vtable");
            return IntPtr.Zero;
        }
    }

    private HavokSplineCtorDelegate? ResolveHavokSplineCtor(ISigScanner sigScanner)
    {
        try
        {
            var splineCtorAddress = sigScanner.ScanText(HavokSplineCtorSig);
            return Marshal.GetDelegateForFunctionPointer<HavokSplineCtorDelegate>(splineCtorAddress);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Havok spline animation constructor");
            return null;
        }
    }

    private HavokInterleavedConversionCtorDelegate? ResolveHavokInterleavedConversionCtor(ISigScanner sigScanner)
    {
        try
        {
            var ctorAddress = sigScanner.ScanText(HavokInterleavedConversionCtorSig);
            return Marshal.GetDelegateForFunctionPointer<HavokInterleavedConversionCtorDelegate>(ctorAddress);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Havok interleaved animation conversion constructor");
            return null;
        }
    }

    private HavokInterleavedDtorDelegate? ResolveHavokInterleavedDtor()
    {
        if (_havokInterleavedAnimationVtbl == IntPtr.Zero)
            return null;

        try
        {
            // vtable[0] is the scalar deleting destructor
            var dtorAddress = Marshal.ReadIntPtr(_havokInterleavedAnimationVtbl);
            return Marshal.GetDelegateForFunctionPointer<HavokInterleavedDtorDelegate>(dtorAddress);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Havok interleaved animation destructor from vtable");
            return null;
        }
    }

    private unsafe SkeletonDefinition? ParseSkeletonFile(
        SkeletonDefinitionSource source, SkeletonFileData file, out string failureReason)
    {
        failureReason = string.Empty;
        var bucketKey = PapValidationUtility.CanonicalizeSkeletonKey(source.GamePath);
        if (string.IsNullOrEmpty(bucketKey))
        {
            failureReason = "Skeleton name could not be normalized";
            return null;
        }

        hkResource* resource = null;

        try
        {
            if (!TryLoadHavokResourceFromBytes(file.HavokBytes, out resource, out failureReason))
            {
                return null;
            }

            if (!TryGetHavokAnimationContainer(resource, out var root, out var animContainer, out failureReason))
                return null;

            if (animContainer->Skeletons.Length <= 0)
            {
                failureReason = "Havok animation container had no skeletons";
                return null;
            }

            var skeleton = animContainer->Skeletons[0].ptr;
            if (skeleton == null)
            {
                failureReason = "Havok skeleton pointer was null";
                return null;
            }

            var definition = AnimationSkeletonUtility.CreateSkeletonDefinition(
                source.GamePath,
                bucketKey,
                skeleton,
                (uint)skeleton->Bones.Length,
                source.Identity,
                source.GamePath,
                source.LocalPath);
            if (definition == null)
            {
                failureReason = "Havok skeleton had no usable bone layout";
                return null;
            }
            definition = definition with { SkeletonId = file.SkeletonId };
            if (!TryCacheSkeletonReferencePoses(SkeletonRetargeting.ReferencePoseIdentity(definition), skeleton, skeleton, out failureReason))
                return null;

            string sourcePoseFailure = string.Empty;
            var sources = SkeletonRetargeting.ReadSources(definition, skeleton, root, file, (snapshot, pointer) =>
            {
                if (!TryCacheSkeletonReferencePoses(SkeletonRetargeting.ReferencePoseIdentity(snapshot),
                        (hkaSkeleton*)pointer, skeleton, out string reason))
                    sourcePoseFailure = reason;
            });
            if (!string.IsNullOrEmpty(sourcePoseFailure))
            {
                failureReason = sourcePoseFailure;
                return null;
            }
            return definition with { RetargetSources = sources };
        }
        catch (Exception ex)
        {
            failureReason = $"Could not parse SKLB skeleton data: {ex.GetType().Name}";
            _logger.LogWarning(ex, "Could not parse SKLB skeleton data for {hashTag}", source.HashTag);
            return null;
        }
        finally
        {
            if (resource != null)
                ((hkReferencedObject*)resource)->RemoveReference();
        }
    }

    private bool TryGetCachedSkeletonDefinition(string identity, out SkeletonDefinition definition)
    {
        definition = null!;

        if (_skeletonCapabilityCache.TryGetValue(identity, out var cachedDefinition) && cachedDefinition != null)
        {
            var normalizedDefinition = AnimationSkeletonUtility.NormalizeSkeletonDefinitionForCache(cachedDefinition);
            if (!ReferenceEquals(normalizedDefinition, cachedDefinition))
                _skeletonCapabilityCache[identity] = normalizedDefinition;

            definition = normalizedDefinition;
            return true;
        }

        if (!_animationRuntimeCacheManager.TryGetSkeletonCapability(identity, out var cached))
            return false;

        definition = AnimationSkeletonUtility.NormalizeSkeletonDefinitionForCache(cached);
        _skeletonCapabilityCache[identity] = definition;
        return true;
    }

    private bool TryGetCachedReferencePoses(string identity, out SkeletonReferencePose referencePoses)
    {
        return TryGetAccessCachedValue(_skeletonReferencePoseCache, identity, out referencePoses)
               && referencePoses.Transforms.Length > 0;
    }

    internal unsafe bool TryCacheSkeletonReferencePoses(string identity, hkaSkeleton* skeleton, hkaSkeleton* floatSkeleton,
        out string failureReason)
    {
        failureReason = string.Empty;
        if (skeleton == null
         || !SkeletonMappingValidator.HasValidArrayShape(skeleton->Bones)
         || skeleton->Bones.Length is <= 0 or > short.MaxValue
         || !SkeletonMappingValidator.HasValidArrayShape(skeleton->ReferencePose)
         || skeleton->ReferencePose.Length < skeleton->Bones.Length
         || skeleton->ReferencePose.Length > short.MaxValue)
        {
            failureReason = "Skeleton reference pose array was invalid";
            return false;
        }

        if (!TryGetCachedReferencePoses(identity, out _))
        {
            hkQsTransformf[] poses = new ReadOnlySpan<hkQsTransformf>(
                skeleton->ReferencePose.Data, skeleton->ReferencePose.Length).ToArray();
            float[]? floats = null;
            if (floatSkeleton != null
             && SkeletonMappingValidator.HasValidArrayShape(floatSkeleton->FloatSlots)
             && floatSkeleton->FloatSlots.Length <= short.MaxValue
             && SkeletonMappingValidator.HasValidArrayShape(floatSkeleton->ReferenceFloats)
             && floatSkeleton->ReferenceFloats.Length >= floatSkeleton->FloatSlots.Length)
            {
                ReadOnlySpan<float> values = new(floatSkeleton->ReferenceFloats.Data, floatSkeleton->FloatSlots.Length);
                bool finite = true;
                foreach (float value in values)
                    finite &= float.IsFinite(value);
                if (finite)
                    floats = values.ToArray();
            }
            hkaSkeleton.Partition[]? partitions = null;
            if (skeleton == floatSkeleton
                && SkeletonMappingValidator.HasValidArrayShape(skeleton->Partitions)
                && skeleton->Partitions.Length <= short.MaxValue)
            {
                partitions = new hkaSkeleton.Partition[skeleton->Partitions.Length];
                for (int i = 0; i < partitions.Length; ++i)
                    partitions[i] = new() { StartBoneIndex = skeleton->Partitions[i].StartBoneIndex, NumBones = skeleton->Partitions[i].NumBones };
            }
            StoreAccessCachedValue(_skeletonReferencePoseCache, identity,
                new(poses, floats) { BoneCount = skeleton->Bones.Length, Partitions = partitions }, MaxSkeletonReferencePoseCacheEntries);
        }
        return true;
    }

    internal static bool TryResolveSkeletonReferenceSource(SkeletonDefinition definition,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingFiles, out AnimationSkeletonSourceFile source)
    {
        source = null!;
        if (AnimationSkeletonUtility.IsVanillaSkeletonIdentity(definition.Identity))
        {
            if (string.IsNullOrWhiteSpace(definition.GamePath)
             || !string.Equals(AnimationSkeletonUtility.BuildVanillaSkeletonIdentity(definition.GamePath),
                    definition.Identity, StringComparison.OrdinalIgnoreCase))
                return false;

            source = new(definition.GamePath, string.Empty, null);
            return true;
        }

        foreach (var candidate in incomingFiles)
        {
            if (!string.IsNullOrWhiteSpace(candidate.ResolvedPath)
             && AnimationSkeletonUtility.TryBuildIncomingSkeletonIdentity(candidate, out var identity)
             && string.Equals(identity, definition.Identity, StringComparison.OrdinalIgnoreCase))
            {
                source = candidate;
                return true;
            }
        }
        return false;
    }

    internal bool TryGetSkeletonReferencePoses(SkeletonDefinition definition,
        out SkeletonReferencePose poses, out string failureReason)
    {
        failureReason = string.Empty;
        if (TryGetCachedReferencePoses(SkeletonRetargeting.ReferencePoseIdentity(definition), out poses))
            return true;
        failureReason = $"Reference poses for skeleton '{definition.Identity}' were not prepared";
        return false;
    }

    private bool TryLoadSkeletonReferencePoses(SkeletonDefinition definition,
        AnimationSkeletonSourceFile source, SkeletonFileData file, out SkeletonReferencePose poses, out string failureReason)
    {
        poses = null!;
        var loaded = ParseSkeletonFile(new(definition.Identity, source.GamePath,
            source.ResolvedPath, source.Hash ?? source.GamePath), file, out failureReason);
        if (loaded != null && loaded.SkeletonId != definition.SkeletonId)
            loaded = loaded.RetargetSources.FirstOrDefault(candidate => candidate.SkeletonId == definition.SkeletonId);
        if (loaded == null)
            return false;
        return TryCompleteSkeletonReferencePoseLoad(definition, loaded, out poses, out failureReason);
    }

    internal bool TryCompleteSkeletonReferencePoseLoad(SkeletonDefinition definition,
        SkeletonDefinition loaded, out SkeletonReferencePose poses, out string failureReason)
    {
        poses = null!;
        failureReason = string.Empty;
        if (definition.SkeletonId != loaded.SkeletonId || !AnimationSkeletonUtility.HasSameBoneLayout(definition, loaded))
        {
            lock (_skeletonReferencePoseCache)
                _skeletonReferencePoseCache.Remove(SkeletonRetargeting.ReferencePoseIdentity(definition));
            failureReason = $"Reference pose skeleton '{definition.Identity}' did not match its cached bone layout";
            return false;
        }

        if (TryGetCachedReferencePoses(SkeletonRetargeting.ReferencePoseIdentity(definition), out poses))
            return true;
        failureReason = $"Reference poses for skeleton '{definition.Identity}' were not available";
        return false;
    }

    /// <summary>
    /// Reads the local player's base body skeleton reference poses from the live DrawObject
    /// and caches them under the given identity. Skips if already cached. Must run on framework thread.
    ///
    /// NOTE: Only used in debug code (track strip feature in the debug panel).
    /// </summary>
    private unsafe void TryCacheLocalPlayerReferencePoses(string cacheIdentity)
    {
        if (TryGetCachedReferencePoses(cacheIdentity, out _))
            return;

        if (!_actors.TryGetLiveLocalPlayer(out var localPlayer))
            return;

        var localPlayerObject = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)localPlayer;
        if (localPlayerObject->DrawObject == null)
            return;

        var chara = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)localPlayerObject->DrawObject;
        var skeleton = chara->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletonCount <= 0)
            return;

        var handle = *skeleton->SkeletonResourceHandles;
        if ((nint)handle == nint.Zero || (nint)handle->HavokSkeleton == nint.Zero)
            return;

        var havokSkel = handle->HavokSkeleton;
        if (TryCacheSkeletonReferencePoses(cacheIdentity, havokSkel, havokSkel, out _))
            _logger.LogDebug("[PapStrip] cached {count} reference poses from local player skeleton (identity={identity})",
                havokSkel->ReferencePose.Length, cacheIdentity);
    }

    private void StoreSkeletonDefinition(SkeletonDefinition definition)
    {
        definition = AnimationSkeletonUtility.NormalizeSkeletonDefinitionForCache(definition);
        _skeletonCapabilityCache[definition.Identity] = definition;
        _animationRuntimeCacheManager.UpsertSkeletonCapability(definition);
    }

    private static bool TryGetAccessCachedValue<TValue>(
        IDictionary<string, AccessCacheEntry<TValue>> cache,
        string key,
        out TValue value)
    {
        lock (cache)
        {
            if (cache.TryGetValue(key, out var cached))
            {
                cached.LastAccessUtc = DateTime.UtcNow;
                value = cached.Value;
                return true;
            }

            value = default!;
            return false;
        }
    }

    private static void StoreAccessCachedValue<TValue>(
        IDictionary<string, AccessCacheEntry<TValue>> cache,
        string key,
        TValue value,
        int maxEntries)
    {
        lock (cache)
        {
            cache[key] = new AccessCacheEntry<TValue>(value);
            TrimAccessOrderedCache(cache, maxEntries);
        }
    }

    private static void TrimAccessOrderedCache<TValue>(
        IDictionary<string, AccessCacheEntry<TValue>> cache,
        int maxEntries)
    {
        if (cache.Count <= maxEntries)
            return;

        var keysToRemove = cache
            .OrderBy(static pair => pair.Value.LastAccessUtc)
            .Take(Math.Max(0, cache.Count - maxEntries))
            .Select(static pair => pair.Key)
            .ToList();

        foreach (var key in keysToRemove)
            cache.Remove(key);
    }

    private bool TryGetOrParseSkeletonDefinition(
        SkeletonDefinitionSource source,
        SkeletonFileData? file,
        out SkeletonDefinition? definition,
        out string failureReason)
    {
        definition = null;
        failureReason = string.Empty;

        if (TryGetCachedSkeletonDefinition(source.Identity, out var cached))
        {
            definition = cached;
            return true;
        }

        if (file?.HavokBytes is not { Length: > 8 })
        {
            failureReason = "Skeleton Havok bytes were not available";
            return false;
        }

        definition = ParseSkeletonFile(source, file, out failureReason);
        if (definition == null)
        {
            if (string.IsNullOrWhiteSpace(failureReason))
                failureReason = $"Could not parse skeleton data for '{source.GamePath}'";

            return false;
        }

        definition = AnimationSkeletonUtility.NormalizeSkeletonDefinitionForCache(definition);
        StoreSkeletonDefinition(definition);
        return true;
    }

    internal async Task<ushort[]?> GetIncomingSkeletonReportBoneIndicesAsync(
        AnimationSkeletonSourceFile source,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!AnimationSkeletonUtility.TryBuildIncomingSkeletonIdentity(source, out string identity))
            return null;

        if (TryGetCachedSkeletonDefinition(identity, out SkeletonDefinition cachedDefinition))
        {
            ushort[] cached = cachedDefinition.BoneNameToIndex.Values.ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            return cached;
        }

        bool TryReadIncomingFile(out SkeletonFileData? file, out string failureReason)
            => SkeletonFileData.TryRead(source.ResolvedPath, out file, out failureReason);

        SkeletonFileData? file = await ReadSkeletonFileAsync(TryReadIncomingFile, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (file == null)
            return null;

        ushort[]? indices = await RunOnHavokWorkerAsync(
            () => GetIncomingSkeletonReportBoneIndicesOnFrameworkThread(source, file, cancellationToken),
            cancellationToken,
            $"read incoming skeleton indices {source.Hash}",
            "penumbra.havok.sklb_parse").ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return indices;
    }

    internal static Task<SkeletonFileData?> ReadSkeletonFileAsync(
        TryReadSkeletonFileDelegate read,
        CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool success = read(out SkeletonFileData? file, out _);
            cancellationToken.ThrowIfCancellationRequested();
            return success && file?.HavokBytes is { Length: > 8 } ? file : null;
        }, cancellationToken);

    internal ushort[]? GetIncomingSkeletonReportBoneIndicesOnFrameworkThread(
        AnimationSkeletonSourceFile source,
        SkeletonFileData file,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ushort[]? indices = null;
        if (AnimationSkeletonUtility.TryBuildIncomingSkeletonIdentity(source, out string identity)
         && TryGetOrParseSkeletonDefinition(new(identity, source.GamePath, source.ResolvedPath, source.Hash!),
                file, out SkeletonDefinition? definition, out _)
         && definition != null)
        {
            indices = definition.BoneNameToIndex.Values.ToArray();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return indices;
    }

    private static IReadOnlyList<PapValidationResult> ValidatePapsAgainstTargetSkeletons(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        TargetSkeletonDefinitionSet targetSkeletons,
        AnimationValidationMode mode,
        CancellationToken cancellationToken)
    {
        var results = new PapValidationResult[papMetadataEntries.Count];
        for (var i = 0; i < papMetadataEntries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[i] = PapValidationUtility.IsPapCompatibleWithTargetSkeletons(
                    papMetadataEntries[i],
                    targetSkeletons,
                    mode,
                    out var reason)
                ? new PapValidationResult(true, string.Empty)
                : new PapValidationResult(false, reason);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    private static IReadOnlyList<PapTargetFitResult> CheckPapsFitTargetSkeletons(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        TargetSkeletonDefinitionSet targetSkeletons,
        CancellationToken cancellationToken)
    {
        var results = new PapTargetFitResult[papMetadataEntries.Count];
        for (var i = 0; i < papMetadataEntries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[i] = PapValidationUtility.DoesPapFitTargetSkeletonsAsIs(
                    papMetadataEntries[i],
                    targetSkeletons,
                    out var reason)
                ? new PapTargetFitResult(true, PapAlreadyFitsIncomingTargetStateReason)
                : new PapTargetFitResult(false, reason);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    private static T[] CreateRepeatedResult<T>(T result, int count)
    {
        var results = new T[count];
        Array.Fill(results, result);
        return results;
    }

    private unsafe PapHavokFileRebuildResult TryRebuildPapHavokForIncomingSkeletonOnFrameworkThread(
        PreparedPapHavok papHavokBytes,
        PapMetadata papMetadata,
        TargetSkeletonDefinitionSet targetSkeletons,
        string hash,
        bool allowInterleavedTrackStrip,
        string outputPath)
    {
        using var scope = new RebuildScope();
        Dictionary<string, TargetSkeletonSelectionCacheEntry> targetSelectionCache = new(StringComparer.Ordinal);
        var strippedTrackCount = 0;

        try
        {
            bool TrySelectTargetSkeletonCached(
                PapBindingMetadata bindingMetadata,
                out SkeletonDefinition targetDefinition,
                out string failureReason)
            {
                var cacheKey = BuildTargetSelectionCacheKey(bindingMetadata);
                if (targetSelectionCache.TryGetValue(cacheKey, out var cached))
                {
                    if (cached.Success)
                    {
                        targetDefinition = cached.TargetDefinition!;
                        failureReason = string.Empty;
                        return true;
                    }

                    targetDefinition = null!;
                    failureReason = cached.FailureReason;
                    return false;
                }

                if (PapValidationUtility.TryResolveAnimationSkeleton(bindingMetadata, papMetadata.SkeletonId, targetSkeletons, out targetDefinition, out failureReason))
                {
                    targetSelectionCache[cacheKey] = new TargetSkeletonSelectionCacheEntry(true, targetDefinition, string.Empty);
                    return true;
                }

                targetSelectionCache[cacheKey] = new TargetSkeletonSelectionCacheEntry(false, null, failureReason);
                return false;
            }

            var fitResult = PapValidationUtility.DoesPapFitTargetSkeletonsAsIs(
                papMetadata,
                targetSkeletons,
                out string fitReason);
            if (fitResult)
                return new(true, false, PapAlreadyFitsIncomingTargetStateReason);

            bool TryRebuildBinding(
                hkaAnimationContainer* animationContainer,
                int bindingIndex,
                out bool changed,
                out int strippedTracks,
                out string failureReason)
            {
                changed = false;
                strippedTracks = 0;
                failureReason = string.Empty;

                var binding = animationContainer->Bindings[bindingIndex].ptr;
                if (binding == null)
                    return true;

                var bindingMetadata = BuildBindingMetadata(binding);

                if (!TrySelectTargetSkeletonCached(bindingMetadata, out var targetDefinition, out failureReason))
                    return false;

                TargetTrackStripPlan? stripPlan = null;
                try
                {
                    if (!TryBuildTargetTrackStripPlan(
                            binding->TransformTrackToBoneIndices,
                            targetDefinition.BoneCount,
                            out stripPlan,
                            out failureReason))
                    {
                        return false;
                    }

                    if (stripPlan is null)
                        return true;

                    if (!allowInterleavedTrackStrip)
                    {
                        failureReason = $"PAP binding '{bindingMetadata.RawSkeletonName}' referenced {stripPlan.RemovedTrackCount} unsupported transform track(s) for target skeleton '{targetDefinition.RawName}'";
                        return false;
                    }

                    if (!TryStripUnsupportedTracksTargetOnly(
                            binding,
                            targetDefinition,
                            stripPlan.KeptTrackIndices,
                            stripPlan.KeptBoneIndices,
                            scope,
                            out failureReason))
                    {
                        return false;
                    }

                    strippedTracks = stripPlan.RemovedTrackCount;
                    changed = true;
                }
                finally
                {
                    stripPlan?.Dispose();
                }

                var targetRawName = targetDefinition.RawName;
                var currentRawName = binding->OriginalSkeletonName.String ?? string.Empty;
                if (string.Equals(currentRawName, targetRawName, StringComparison.OrdinalIgnoreCase))
                    return true;

                scope.Replacements.RenameSkeleton(binding, targetRawName, scope.Allocations);
                return true;
            }

            using (OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild.load"))
            {
                if (!scope.TryLoadPapResource(papHavokBytes, out var loadReason))
                    return new(false, false, loadReason);
            }

            var container = scope.RootContainer;
            var animContainer = scope.AnimationContainer;

            if (animContainer->Bindings.Length <= 0)
                return new(true, false, PapAlreadyFitsIncomingTargetStateReason);

            var changed = false;
            for (int i = 0; i < animContainer->Bindings.Length; i++)
            {
                if (!TryRebuildBinding(animContainer, i, out var bindingChanged, out var bindingStrippedTracks, out var failureReason))
                    return new(false, false, failureReason);

                strippedTrackCount += bindingStrippedTracks;
                changed |= bindingChanged;
            }

            if (!changed)
                return new(true, false, PapAlreadyFitsIncomingTargetStateReason);

            scope.ApplyReplacements();
            if (!TrySaveHavokContainerToFile(container, outputPath, out var saveReason))
                return new(false, false, saveReason);

            var resultReason = strippedTrackCount > 0
                ? $"Rebuilt PAP for incoming target skeleton, stripping {strippedTrackCount} unsupported transform track(s), because: {fitReason}"
                : $"Rebuilt PAP for incoming target skeleton state, because: {fitReason}";
            return new(true, true, resultReason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not rebuild PAP HKX for incoming target skeleton state {hash}", hash);
            return new(false, false, ex is InvalidDataException ? ex.Message
                : $"Exception during PAP rebuild: {ex.GetType().Name}");
        }
    }

    internal async Task<PapHavokRebuildResult> TryRebuildPapHavokForIncomingSkeletonAsync(
        PreparedPapHavok payload,
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        string hash,
        bool allowInterleavedTrackStrip,
        CancellationToken cancellationToken)
    {
        var targets = await GetTargetSkeletonDefinitionsAsync(1, incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths, targetSkeletonSignature, cancellationToken).ConfigureAwait(false);
        if (targets.Definitions == null)
            return new(false, false, null, targets.FailureReason);

        PreparedSkeletonReferencePose[] referencePoses = allowInterleavedTrackStrip
            ? await ReadRequiredReferencePosesAsync(papMetadata, targets.Definitions, incomingSklbFiles, cancellationToken).ConfigureAwait(false)
            : [];
        PapHavokRebuildResult result;
        try
        {
            result = await RunRebuildWithOutputFileAsync(outputPath => RunOnHavokWorkerAsync(() =>
            {
                foreach (var prepared in referencePoses)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryGetCachedReferencePoses(SkeletonRetargeting.ReferencePoseIdentity(prepared.Definition), out _))
                        continue;
                    if (prepared.File == null || prepared.Source is not { } source)
                        return new PapHavokFileRebuildResult(false, false, prepared.FailureReason);
                    if (!TryLoadSkeletonReferencePoses(prepared.Definition, source,
                            prepared.File, out _, out var failureReason))
                        return new PapHavokFileRebuildResult(false, false, failureReason);
                }

                return TryRebuildPapHavokForIncomingSkeletonOnFrameworkThread(payload, papMetadata,
                    targets.Definitions, hash, allowInterleavedTrackStrip, outputPath);
            }, cancellationToken, $"rebuild PAP HKX {hash}", "penumbra.havok.pap_rebuild"), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var prepared in referencePoses)
                prepared.File = null;
        }
        return await payload.CompleteRebuildAsync(result, cancellationToken).ConfigureAwait(false);
    }

    /// <summary> owns the serialized file until queued native work, managed read and cleanup have finished </summary>
    /// <param name="rebuild"> queues a callback whose task cannot complete before its native resources and stream are released </param>
    /// <param name="cancellationToken"> checked before queueing and after callback completion </param>
    /// <returns> bounded serialized bytes or the native result after temporary output cleanup </returns>
    internal static async Task<PapHavokRebuildResult> RunRebuildWithOutputFileAsync(
        Func<string, Task<PapHavokFileRebuildResult>> rebuild, CancellationToken cancellationToken)
    {
        string outputPath = Path.Combine(Path.GetTempPath(), $"lightless_pap_out_{Guid.NewGuid():N}.hkx");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PapHavokFileRebuildResult result = await rebuild(outputPath).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!result.Success || !result.Changed)
                return new(result.Success, result.Changed, null, result.Reason);

            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var profile = OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild.read");
                bool read = TryReadSavedHavokPayload(outputPath, hkResult.hkResultEnum.Success,
                    out byte[]? bytes, out string reason);
                cancellationToken.ThrowIfCancellationRequested();
                return read ? new PapHavokRebuildResult(true, true, bytes, result.Reason)
                    : new(false, false, null, reason);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await Task.Run(() => DeleteTempFile(outputPath)).ConfigureAwait(false);
        }
    }

#if DEBUG
    /// <summary>
    /// Debug tool: reads a PAP from disk, strips all transform tracks referencing bone indices
    /// >= maxBoneCount, recompresses, and writes the result to outputPapPath.
    /// </summary>
    internal async Task<string> DebugStripPapToMaxBoneIndexAsync(
        string inputPapPath,
        string outputPapPath,
        int maxBoneCount,
        CancellationToken cancellationToken)
    {
        var input = await Task.Run(() =>
        {
            bool read = PapFileUtility.TryReadHavokBytesFromPap(inputPapPath, out byte[]? bytes, out PapFileLayout? layout, out string reason);
            return (Read: read, Bytes: bytes, Layout: layout, Reason: reason);
        }, cancellationToken).ConfigureAwait(false);
        if (!input.Read || input.Bytes == null || input.Layout == null)
            return $"Failed to read PAP: {input.Reason}";
        (PreparedPapHavok? payload, AnimationRejection? rejection) = await PreparedPapHavok.CreateOwnedAsync(input.Bytes, cancellationToken, input.Layout.MaxHavokBindingIndex).ConfigureAwait(false);
        using var prepared = payload;
        if (payload == null)
            return $"Failed to prepare HKX: {rejection!.Reason}";
        PapHavokRebuildResult result = await RunRebuildWithOutputFileAsync(
            outputPath => RunOnHavokWorkerAsync(
                () => DebugStripPapToMaxBoneIndexOnFrameworkThread(payload, maxBoneCount, outputPath),
                cancellationToken,
                "debug PAP strip",
                "penumbra.havok.debug_strip"), cancellationToken).ConfigureAwait(false);
        result = await payload.CompleteRebuildAsync(result, cancellationToken).ConfigureAwait(false);
        if (!result.Success || result.HavokBytes == null)
            return result.Reason;
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return PapFileUtility.TryRewritePapWithHavokPayload(input.Layout, result.HavokBytes, outputPapPath, out string reason)
                ? $"OK: {result.Reason}, written to {outputPapPath}"
                : $"Failed to write output PAP: {reason}";
        }, cancellationToken).ConfigureAwait(false);
    }

    private unsafe PapHavokFileRebuildResult DebugStripPapToMaxBoneIndexOnFrameworkThread(
        PreparedPapHavok papHavokBytes,
        int maxBoneCount,
        string outputPath)
    {
        using var scope = new RebuildScope();

        try
        {
            TryCacheLocalPlayerReferencePoses("debug");

            if (!scope.TryLoadPapResource(papHavokBytes, out string reason))
                return new(false, false, $"Failed to load HKX: {reason}");

            var animContainer = scope.AnimationContainer;

            if (animContainer->Bindings.Length <= 0)
                return new(false, false, "PAP HKX had no animation bindings");

            var totalStripped = 0;
            var bindingsProcessed = 0;

            for (int i = 0; i < animContainer->Bindings.Length; i++)
            {
                var binding = animContainer->Bindings[i].ptr;
                if (binding == null)
                    continue;

                var animation = binding->Animation.ptr;
                if (animation == null)
                    continue;

                if (!TryBuildTargetTrackStripPlan(
                        binding->TransformTrackToBoneIndices,
                        maxBoneCount,
                        out var stripPlan,
                        out reason))
                {
                    return new(false, false, $"Binding {i}: strip plan failed: {reason}");
                }

                if (stripPlan is null)
                {
                    bindingsProcessed++;
                    continue; // all tracks already fit
                }

                using (stripPlan)
                {
                    if (!TryStripUnsupportedTracksTargetOnly(
                            binding,
                            new SkeletonDefinition("debug", "debug", "debug", maxBoneCount, "debug", null, null, new(), new()),
                            stripPlan.KeptTrackIndices,
                            stripPlan.KeptBoneIndices,
                            scope,
                            out reason))
                    {
                        return new(false, false, $"Binding {i}: strip failed: {reason}");
                    }

                    totalStripped += stripPlan.RemovedTrackCount;
                }

                bindingsProcessed++;
            }

            scope.ApplyReplacements();
            if (!TrySaveHavokContainerToFile(scope.RootContainer, outputPath, out reason))
                return new(false, false, $"Failed to save HKX: {reason}");

            return new(true, true, $"{bindingsProcessed} binding(s), {totalStripped} track(s) stripped");
        }
        catch (Exception ex)
        {
            return new(false, false, $"Exception: {ex.GetType().Name}: {ex.Message}");
        }
    }
#endif

    private bool TryReadSkeletonFileFromGame(string? gamePath, out SkeletonFileData? file, out string failureReason)
    {
        file = null;
        failureReason = string.Empty;

        var normalizedPath = NormalizeGamePath(gamePath);
        if (string.IsNullOrEmpty(normalizedPath))
        {
            failureReason = "Skeleton game path was empty";
            return false;
        }

        try
        {
            var gameFile = _dataManager.GetFile(normalizedPath);
            if (gameFile?.Data is not { Length: > 12 } sklbBytes)
            {
                failureReason = $"Vanilla SKLB '{normalizedPath}' was not available";
                return false;
            }

            return SkeletonFileData.TryParse(sklbBytes, out file, out failureReason);
        }
        catch (Exception ex)
        {
            failureReason = $"Could not load vanilla SKLB '{normalizedPath}': {ex.GetType().Name}";
            return false;
        }
    }

    private static string NormalizeGamePath(string? rawPath)
        => string.IsNullOrWhiteSpace(rawPath)
            ? string.Empty
            : rawPath.Replace('\\', '/').Trim().TrimStart('/');

    private static TargetSkeletonDefinitionSet EmptyTargetSkeletonDefinitionSet(string targetSkeletonSignature)
        => new(
            targetSkeletonSignature,
            new Dictionary<string, SkeletonDefinition>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, List<SkeletonDefinition>>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<SkeletonDefinition>(),
            null);

    private static TargetSkeletonDefinitionSet BuildResolvedTargetSkeletonDefinitionSet(
        string targetSkeletonSignature,
        SkeletonDefinition? baseDefinition,
        SkeletonDefinition? faceDefinition,
        SkeletonDefinition? otherDefinition)
    {
        List<SkeletonDefinition> definitions = [];
        if (baseDefinition != null)
            definitions.Add(baseDefinition);
        if (faceDefinition != null)
            definitions.Add(faceDefinition);
        if (otherDefinition != null)
            definitions.Add(otherDefinition);

        if (definitions.Count == 0)
            return EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);

        var targetSkeletons = AnimationSkeletonUtility.BuildTargetSkeletonDefinitionSet(definitions);
        return targetSkeletons with { Signature = targetSkeletonSignature };
    }

    private static bool TryBuildIncomingTargetSkeletonDefinitionSet(
        string targetSkeletonSignature,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyDictionary<string, SkeletonDefinition> incomingDefinitionCache,
        out TargetSkeletonDefinitionSet targetSkeletons,
        out string failureReason)
    {
        failureReason = string.Empty;
        SkeletonDefinition? baseDefinition = null;
        SkeletonDefinition? faceDefinition = null;
        SkeletonDefinition? otherDefinition = null;
        AnimationSkeletonSourceFile? baseSource = null;
        AnimationSkeletonSourceFile? faceSource = null;
        AnimationSkeletonSourceFile? otherSource = null;

        foreach (var source in incomingSklbFiles
                     .OrderBy(static entry => entry.GamePath, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static entry => entry.Hash, StringComparer.OrdinalIgnoreCase))
        {
            var normalizedName = AnimationSkeletonUtility.NormalizeSkeletonName(source.GamePath);
            if (!incomingDefinitionCache.TryGetValue(normalizedName, out var candidate))
                continue;

            switch (GetTargetSkeletonKind(source.GamePath))
            {
                case "base":
                    if (baseDefinition == null)
                    {
                        baseDefinition = candidate;
                        baseSource = source;
                        continue;
                    }

                    if (!string.Equals(baseDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleIncomingTargetSkeletonsReason(
                            "base",
                            baseSource,
                            baseDefinition,
                            source,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
                case "face":
                    if (faceDefinition == null)
                    {
                        faceDefinition = candidate;
                        faceSource = source;
                        continue;
                    }

                    if (!string.Equals(faceDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleIncomingTargetSkeletonsReason(
                            "face",
                            faceSource,
                            faceDefinition,
                            source,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
                default:
                    if (otherDefinition == null)
                    {
                        otherDefinition = candidate;
                        otherSource = source;
                        continue;
                    }

                    if (!string.Equals(otherDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleIncomingTargetSkeletonsReason(
                            "non base",
                            otherSource,
                            otherDefinition,
                            source,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
            }
        }

        targetSkeletons = BuildResolvedTargetSkeletonDefinitionSet(
            targetSkeletonSignature,
            baseDefinition,
            faceDefinition,
            otherDefinition);
        return targetSkeletons.Ordered.Count > 0;
    }

    private static bool TryBuildVanillaTargetSkeletonDefinitionSet(
        string targetSkeletonSignature,
        IReadOnlyList<SkeletonDefinitionLoad> definitions,
        out TargetSkeletonDefinitionSet targetSkeletons,
        out string failureReason)
    {
        failureReason = string.Empty;
        SkeletonDefinition? baseDefinition = null;
        SkeletonDefinition? faceDefinition = null;
        SkeletonDefinition? otherDefinition = null;
        string? baseGamePath = null;
        string? faceGamePath = null;
        string? otherGamePath = null;
        List<string> loadFailures = [];

        foreach (var load in definitions)
        {
            string gamePath = load.Source.GamePath;
            if (load.Definition is not { } candidate)
            {
                if (!string.IsNullOrWhiteSpace(load.FailureReason))
                    loadFailures.Add($"{gamePath}: {load.FailureReason}");
                continue;
            }

            switch (GetTargetSkeletonKind(gamePath))
            {
                case "base":
                    if (baseDefinition == null)
                    {
                        baseDefinition = candidate;
                        baseGamePath = gamePath;
                        continue;
                    }

                    if (!string.Equals(baseDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleVanillaTargetSkeletonsReason(
                            "base",
                            baseGamePath,
                            baseDefinition,
                            gamePath,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
                case "face":
                    if (faceDefinition == null)
                    {
                        faceDefinition = candidate;
                        faceGamePath = gamePath;
                        continue;
                    }

                    if (!string.Equals(faceDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleVanillaTargetSkeletonsReason(
                            "face",
                            faceGamePath,
                            faceDefinition,
                            gamePath,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
                default:
                    if (otherDefinition == null)
                    {
                        otherDefinition = candidate;
                        otherGamePath = gamePath;
                        continue;
                    }

                    if (!string.Equals(otherDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleVanillaTargetSkeletonsReason(
                            "non base",
                            otherGamePath,
                            otherDefinition,
                            gamePath,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
            }
        }

        targetSkeletons = BuildResolvedTargetSkeletonDefinitionSet(
            targetSkeletonSignature,
            baseDefinition,
            faceDefinition,
            otherDefinition);
        if (targetSkeletons.Ordered.Count > 0)
            return true;

        failureReason = BuildMissingTargetSkeletonReason(loadFailures);
        return false;
    }

    private static string BuildMissingTargetSkeletonReason(IReadOnlyList<string> loadFailures)
    {
        const string baseReason = "No incoming or vanilla target skeletons were available";
        if (loadFailures.Count == 0)
            return baseReason;

        var shownFailures = loadFailures
            .Take(3)
            .ToArray();
        var detail = string.Join("; ", shownFailures);
        if (loadFailures.Count > shownFailures.Length)
            detail += $"; +{loadFailures.Count - shownFailures.Length} more";

        return $"{baseReason} ({detail})";
    }

    private static string GetTargetSkeletonKind(string? rawName)
    {
        if (AnimationTargetUtility.IsFaceSkeletonName(rawName))
            return "face";

        if (AnimationTargetUtility.IsBaseSkeletonName(rawName))
            return "base";

        return "other";
    }

    private static string BuildMultipleIncomingTargetSkeletonsReason(
        string kind,
        AnimationSkeletonSourceFile? firstSource,
        SkeletonDefinition firstDefinition,
        AnimationSkeletonSourceFile secondSource,
        SkeletonDefinition secondDefinition)
        => $"Multiple incoming {kind} target skeletons were collected for one object context (first={FormatIncomingTargetSkeletonCandidate(firstSource, firstDefinition)}, second={FormatIncomingTargetSkeletonCandidate(secondSource, secondDefinition)})";

    private static string BuildMultipleVanillaTargetSkeletonsReason(
        string kind,
        string? firstGamePath,
        SkeletonDefinition firstDefinition,
        string secondGamePath,
        SkeletonDefinition secondDefinition)
        => $"Multiple vanilla {kind} target skeletons were collected for one object context (first={FormatVanillaTargetSkeletonCandidate(firstGamePath, firstDefinition)}, second={FormatVanillaTargetSkeletonCandidate(secondGamePath, secondDefinition)})";

    private static string FormatIncomingTargetSkeletonCandidate(
        AnimationSkeletonSourceFile? source,
        SkeletonDefinition definition)
    {
        var sourcePath = source?.GamePath ?? definition.GamePath ?? "<unknown>";
        var sourceHash = string.IsNullOrWhiteSpace(source?.Hash) ? "<none>" : source!.Hash;
        return $"{sourcePath}|hash={sourceHash}|identity={definition.Identity}|bones={definition.BoneCount}";
    }

    private static string FormatVanillaTargetSkeletonCandidate(string? gamePath, SkeletonDefinition definition)
    {
        var sourcePath = string.IsNullOrWhiteSpace(gamePath) ? definition.GamePath ?? "<unknown>" : gamePath;
        return $"{sourcePath}|identity={definition.Identity}|bones={definition.BoneCount}";
    }

    internal static unsafe PapBindingMetadata BuildBindingMetadata(hkaAnimationBinding* binding)
        => BuildBindingMetadata(binding, binding->OriginalSkeletonName.String ?? string.Empty, out _);

    private static unsafe PapBindingMetadata BuildBindingMetadata(hkaAnimationBinding* binding,
        string rawSkeletonName, out int rejectedTrackCount)
    {
        var animation = binding->Animation.ptr;
        var animationType = animation != null ? animation->Type.ToString() : "Unknown";
        hkArray<short> tracks = binding->TransformTrackToBoneIndices;
        short[] transformBoneIndices = new short[tracks.Length];
        int maximumIndex = -1;
        rejectedTrackCount = 0;
        for (int i = 0; i < tracks.Length; ++i)
        {
            short index = transformBoneIndices[i] = tracks[i];
            if (index < 0)
                ++rejectedTrackCount;
            else
                maximumIndex = Math.Max(maximumIndex, index);
        }

        return new PapBindingMetadata(
            rawSkeletonName,
            AnimationSkeletonUtility.NormalizeSkeletonName(rawSkeletonName),
            animation != null ? animation->NumberOfTransformTracks : tracks.Length,
            maximumIndex,
            transformBoneIndices,
            rejectedTrackCount > 0,
            binding->PartitionIndices.Length > 0,
            animation != null && animation->AnnotationTracks.Length > 0,
            animationType,
            animation != null && IsTrackStrippableCompressedAnimationType(animation->Type));
    }

    private static string BuildTargetSelectionCacheKey(PapBindingMetadata bindingMetadata)
        => string.Concat(bindingMetadata.NormalizedSkeletonName, "|", bindingMetadata.RawSkeletonName);

    private static bool TryBuildTargetTrackStripPlan(
        hkArray<short> transformTrackToBoneIndices,
        int targetBoneCount,
        out TargetTrackStripPlan? stripPlan,
        out string failureReason)
    {
        stripPlan = null;
        failureReason = string.Empty;

        if (targetBoneCount <= 0)
        {
            failureReason = "Target skeleton had no bones";
            return false;
        }

        var keptTrackCount = 0;
        var removedTrackCount = 0;
        for (int i = 0; i < transformTrackToBoneIndices.Length; i++)
        {
            var rawIndex = transformTrackToBoneIndices[i];
            if (rawIndex < 0 || rawIndex >= targetBoneCount)
            {
                removedTrackCount++;
                continue;
            }

            keptTrackCount++;
        }

        if (removedTrackCount == 0)
            return true;

        if (keptTrackCount == 0)
        {
            failureReason = "Track stripping removed every transform track";
            return false;
        }

        var keptTrackIndices = ArrayPool<int>.Shared.Rent(keptTrackCount);
        var keptBoneIndices = ArrayPool<short>.Shared.Rent(keptTrackCount);
        try
        {
            var keptIndex = 0;
            for (int i = 0; i < transformTrackToBoneIndices.Length; i++)
            {
                var rawIndex = transformTrackToBoneIndices[i];
                if (rawIndex < 0 || rawIndex >= targetBoneCount)
                    continue;

                keptTrackIndices[keptIndex] = i;
                keptBoneIndices[keptIndex] = rawIndex;
                keptIndex++;
            }

            stripPlan = new TargetTrackStripPlan(keptTrackIndices, keptBoneIndices, keptTrackCount, removedTrackCount);
            return true;
        }
        catch
        {
            ArrayPool<int>.Shared.Return(keptTrackIndices);
            ArrayPool<short>.Shared.Return(keptBoneIndices);
            throw;
        }
    }

    private unsafe bool TryStripUnsupportedTracksTargetOnly(
        hkaAnimationBinding* binding,
        SkeletonDefinition targetDefinition,
        ReadOnlySpan<int> keptTrackIndices,
        ReadOnlySpan<short> keptBoneIndices,
        RebuildScope scope,
        out string failureReason)
    {
        if (!CanStripBindingTracks(binding, out failureReason))
            return false;

        var animation = binding->Animation.ptr;
        if (binding->PartitionIndices.Length != 0)
        {
            if (animation->Type != hkaAnimation.AnimationType.InterleavedAnimation
                || !SkeletonMappingValidator.HasValidArrayShape(binding->PartitionIndices)
                || !IsTrackPrefix(keptTrackIndices)
                || targetDefinition == null
                || !TryGetSkeletonReferencePoses(targetDefinition, out var references, out failureReason)
                || references.Partitions == null || references.BoneCount != targetDefinition.BoneCount)
            {
                failureReason = "Track stripping requires a verified direct partition owner and unchanged source prefix";
                return false;
            }
            if (!SkeletonMappingValidator.TryValidatePartitionRanges(
                    new ReadOnlySpan<short>(binding->PartitionIndices.Data, binding->PartitionIndices.Length),
                    references.Partitions, references.BoneCount, references.BoneCount, false,
                    out int consumedTracks, out var failure))
            {
                failureReason = failure.Reason;
                return false;
            }
            if (consumedTracks > keptTrackIndices.Length)
            {
                failureReason = "Track stripping would remove partition source samples";
                return false;
            }
        }

        if (animation->Type == hkaAnimation.AnimationType.InterleavedAnimation)
        {
            if (scope.SharedInterleavedAnimations.Contains((nint)animation))
            {
                var copy = CopyInterleavedAnimation((HkaInterleavedUncompressedAnimation*)animation,
                    animation, keptTrackIndices, scope.Allocations);
                if (!TryApplyStrippedTrackMapping(binding, &copy->Animation, keptTrackIndices,
                        keptBoneIndices, scope.AnnotationRepair, out failureReason))
                    return false;
                return scope.Replacements.TryReplace(binding, &copy->Animation, out failureReason);
            }

            return TryStripUnsupportedInterleavedTracksTargetOnly(
                binding,
                animation,
                keptTrackIndices,
                keptBoneIndices,
                scope.AnnotationRepair,
                out failureReason);
        }

        if (!IsTrackStrippableCompressedAnimationType(animation->Type))
        {
            failureReason = $"Unsupported Havok animation type '{animation->Type}' for track stripping";
            return false;
        }

        return TryStripUnsupportedCompressedTracksTargetOnly(
            binding,
            animation,
            targetDefinition,
            keptTrackIndices,
            keptBoneIndices,
            scope,
            out failureReason);
    }

    internal static unsafe HashSet<nint> FindSharedInterleavedAnimations(hkaAnimationContainer* container)
    {
        Dictionary<nint, nint> owners = [];
        HashSet<nint> shared = [];
        for (int i = 0; i < container->Bindings.Length; ++i)
        {
            hkaAnimationBinding* binding = container->Bindings[i].ptr;
            if (binding == null || binding->Animation.ptr == null
                || binding->Animation.ptr->Type != hkaAnimation.AnimationType.InterleavedAnimation)
                continue;
            nint animation = (nint)binding->Animation.ptr;
            if (owners.TryGetValue(animation, out nint owner) && owner != (nint)binding)
                shared.Add(animation);
            else
                owners[animation] = (nint)binding;
        }
        return shared;
    }

    internal static unsafe bool CanStripBindingTracks(hkaAnimationBinding* binding, out string failureReason)
    {
        failureReason = string.Empty;

        if (binding == null || binding->Animation.ptr == null)
        {
            failureReason = "Binding animation pointer was null";
            return false;
        }

        if (!SkeletonMappingValidator.HasValidArrayShape(binding->TransformTrackToBoneIndices)
            || binding->TransformTrackToBoneIndices.Length != binding->Animation.ptr->NumberOfTransformTracks)
        {
            failureReason = $"Binding transform-track count {binding->TransformTrackToBoneIndices.Length} did not match animation track count {binding->Animation.ptr->NumberOfTransformTracks}";
            return false;
        }

        return true;
    }

    private static bool IsTrackPrefix(ReadOnlySpan<int> tracks)
    {
        if (tracks.IsEmpty)
            return false;
        for (int i = 0; i < tracks.Length; ++i)
            if (tracks[i] != i)
                return false;
        return true;
    }

    private static bool IsTrackStrippableCompressedAnimationType(hkaAnimation.AnimationType animationType)
        => animationType is hkaAnimation.AnimationType.SplineCompressedAnimation
            or hkaAnimation.AnimationType.QuantizedCompressedAnimation
            or hkaAnimation.AnimationType.PredictiveCompressedAnimation;

    // Spline decompresses without a skeleton, predictive and quantized require references.
    private static bool RequiresSkeletonForDecompression(hkaAnimation.AnimationType animationType)
        => animationType is hkaAnimation.AnimationType.PredictiveCompressedAnimation
            or hkaAnimation.AnimationType.QuantizedCompressedAnimation;

    internal static unsafe bool TryGetDecompressionReferences(hkaAnimationBinding* binding, SkeletonReferencePose references,
        out DecompressionLayout layout, out string failureReason)
    {
        layout = default;
        failureReason = string.Empty;
        hkaAnimation* animation = binding == null ? null : binding->Animation.ptr;
        if (animation == null || animation->NumberOfTransformTracks is < 0 or > short.MaxValue
            || animation->NumberOfFloatTracks is < 0 or > short.MaxValue
            || !SkeletonMappingValidator.HasValidArrayShape(binding->TransformTrackToBoneIndices)
            || binding->TransformTrackToBoneIndices.Length != animation->NumberOfTransformTracks)
        {
            failureReason = "Invalid decompression track counts or transform map";
            return false;
        }
        int mappedBoneCount = 0;
        foreach (short index in new ReadOnlySpan<short>(binding->TransformTrackToBoneIndices.Data, binding->TransformTrackToBoneIndices.Length))
            mappedBoneCount = Math.Max(mappedBoneCount, index + 1);
        int encodedBones;
        int encodedFloats;
        int activeBones = 0;
        int activeFloats = 0;
        SkeletonMappingValidationFailure failure;
        if (animation->Type == hkaAnimation.AnimationType.PredictiveCompressedAnimation)
        {
            var predictive = (HkaPredictiveCompressedAnimation*)animation;
            encodedBones = predictive->NumBones;
            encodedFloats = predictive->NumFloatSlots;
            if (!SkeletonMappingValidator.HasValidArrayShape(predictive->IntData))
            {
                failureReason = "Invalid predictive decompression integer data";
                return false;
            }
            if (!SkeletonMappingValidator.TryValidatePredictiveRotationTable(
                    new ReadOnlySpan<ushort>(predictive->IntData.Data, predictive->IntData.Length),
                    predictive->RotationIndicesOffset, encodedBones, false, out failure))
            {
                failureReason = failure.Reason;
                return false;
            }
            if ((encodedFloats > 0 || animation->NumberOfFloatTracks > 0)
                && (predictive->DynamicFloatIndicesOffset < 0
                    || predictive->DynamicFloatIndicesOffset > predictive->IntData.Length
                    || predictive->StaticTransformIndicesOffset != predictive->DynamicFloatIndicesOffset))
            {
                failureReason = "Dynamic predictive float tracks cannot be repaired";
                return false;
            }
            int boneMasks = (encodedBones + 15) / 16;
            int floatMasks = (encodedFloats + 15) / 16;
            int offset = predictive->PresenceMaskOffset;
            if (encodedBones is < 0 or > short.MaxValue || encodedFloats is < 0 or > short.MaxValue
                || offset < 0 || offset > predictive->IntData.Length - boneMasks - floatMasks)
            {
                failureReason = "Predictive decompression presence masks were invalid";
                return false;
            }
            for (int i = 0; i < encodedBones; i++)
                activeBones += (predictive->IntData.Data[offset + i / 16] >> (i % 16)) & 1;
            for (int i = 0; i < encodedFloats; i++)
                activeFloats += (predictive->IntData.Data[offset + boneMasks + i / 16] >> (i % 16)) & 1;
        }
        else if (animation->Type == hkaAnimation.AnimationType.QuantizedCompressedAnimation)
        {
            hkArray<byte> data = ((HkaQuantizedCompressedAnimation*)animation)->Data;
            if (data.Length < QuantizedAnimationHeader.Size || !SkeletonMappingValidator.HasValidArrayShape(data))
            {
                failureReason = "Invalid quantized decompression data";
                return false;
            }
            ReadOnlySpan<byte> bytes = new(data.Data, data.Length);
            QuantizedAnimationHeader header = MemoryMarshal.Read<QuantizedAnimationHeader>(bytes);
            encodedBones = header.SerializedTransformMaskCount;
            encodedFloats = header.SerializedFloatMaskCount;
            if (!SkeletonMappingValidator.TryValidateQuantizedData(bytes, encodedBones, encodedFloats, out failure))
            {
                failureReason = failure.Reason;
                return false;
            }
            if ((encodedFloats > 0 || animation->NumberOfFloatTracks > 0) && header.DynamicFloatCount != 0)
            {
                failureReason = "Dynamic quantized float tracks cannot be repaired";
                return false;
            }
            foreach (byte mask in bytes.Slice(QuantizedAnimationHeader.Size, encodedBones))
                activeBones += mask == 0 ? 0 : 1;
            foreach (byte mask in bytes.Slice(QuantizedAnimationHeader.Size + encodedBones, encodedFloats))
                activeFloats += mask == 0 ? 0 : 1;
        }
        else
        {
            failureReason = "Animation does not use a decompression reference pose";
            return false;
        }
        if (encodedBones is < 0 or > short.MaxValue || encodedFloats is < 0 or > short.MaxValue)
        {
            failureReason = "Encoded decompression reference counts are not supported";
            return false;
        }
        if (activeBones != animation->NumberOfTransformTracks || activeFloats != animation->NumberOfFloatTracks)
        {
            failureReason = "Packed active channel counts did not match decompression output counts";
            return false;
        }
        if (!TryValidateRepairFloatReferences(binding, references, encodedFloats, out failureReason))
            return false;
        layout = new(Math.Max(mappedBoneCount, Math.Max(encodedBones, animation->NumberOfTransformTracks)), encodedFloats);
        return true;
    }

    private static unsafe bool TryValidateRepairFloatReferences(hkaAnimationBinding* binding,
        SkeletonReferencePose references, int encodedFloats, out string failureReason)
    {
        failureReason = string.Empty;
        if (encodedFloats > 0 || binding->Animation.ptr->NumberOfFloatTracks > 0)
        {
            if (references.Floats == null || references.Floats.Length < encodedFloats)
            {
                failureReason = "Decompression reference floats were not available for every encoded slot";
                return false;
            }
            hkArray<short> map = binding->FloatTrackToFloatSlotIndices;
            if (!SkeletonMappingValidator.HasValidArrayShape(map) || map.Length != binding->Animation.ptr->NumberOfFloatTracks)
            {
                failureReason = "Binding float track count did not match animation output count";
                return false;
            }
            foreach (short index in new ReadOnlySpan<short>(map.Data, map.Length))
            {
                if (index >= 0 && index < references.Floats.Length)
                    continue;
                failureReason = "Binding float slot did not fit the prepared skeleton";
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Allocates a minimal native hkaSkeleton with reference poses for decompression
    /// of predictive/quantized animations. Uses the target skeleton's reference poses for shared
    /// bone indices and identity transforms for excess bones that will be stripped.
    /// Copies the admitted float slot prefix without filling unknown reference values.
    /// </summary>
    internal static unsafe hkaSkeleton* AllocateDummySkeleton(
        SkeletonReferencePose references,
        DecompressionLayout layout,
        PapRebuildAllocations allocations)
    {
        var skeleton = (hkaSkeleton*)allocations.Allocate(sizeof(hkaSkeleton));
        new Span<byte>(skeleton, sizeof(hkaSkeleton)).Clear();

        var poseCount = layout.TransformCount;
        var poseArray = (hkQsTransformf*)allocations.Allocate(checked(poseCount * sizeof(hkQsTransformf)));

        // Copy target reference poses for shared bones
        var sharedCount = Math.Min(references.Transforms.Length, poseCount);
        if (sharedCount > 0)
            references.Transforms.AsSpan(0, sharedCount).CopyTo(new Span<hkQsTransformf>(poseArray, sharedCount));

        // Fill identity transforms for excess bones (these tracks get stripped anyway)
        var identityTransform = new hkQsTransformf
        {
            Translation = new hkVector4f { X = 0f, Y = 0f, Z = 0f, W = 0f },
            Rotation = new hkQuaternionf { X = 0f, Y = 0f, Z = 0f, W = 1f },
            Scale = new hkVector4f { X = 1f, Y = 1f, Z = 1f, W = 0f },
        };
        for (var i = sharedCount; i < poseCount; i++)
            poseArray[i] = identityTransform;

        skeleton->ReferencePose.Data = poseArray;
        skeleton->ReferencePose.Length = poseCount;
        skeleton->ReferencePose.CapacityAndFlags = poseCount | unchecked((int)hkArray<hkQsTransformf>.hkArrayFlags.DontDeallocate);
        skeleton->ReferenceFloats = CreateArray<float>(0,
            layout.FloatCount == 0 ? [] : references.Floats.AsSpan(0, layout.FloatCount), allocations);

        return skeleton;
    }

    /// <summary>
    /// Returns a pointer to the m_skeleton field within a predictive or quantized animation,
    /// or null if the animation type doesn't have one. Used by Set/Clear helpers.
    /// </summary>
    private static unsafe hkaSkeleton** GetAnimationSkeletonField(hkaAnimation* animation)
        => animation->Type switch
        {
            hkaAnimation.AnimationType.PredictiveCompressedAnimation
                => &((HkaPredictiveCompressedAnimation*)animation)->Skeleton,
            hkaAnimation.AnimationType.QuantizedCompressedAnimation
                => &((HkaQuantizedCompressedAnimation*)animation)->Skeleton,
            _ => null,
        };

    /// <summary>
    /// Sets m_skeleton on a predictive/quantized animation.
    /// Returns false if the field was unexpectedly non-null (offset validation safety check).
    /// </summary>
    private static unsafe bool TrySetAnimationSkeletonPointer(
        hkaAnimation* animation,
        hkaSkeleton* skeleton,
        ILogger logger)
    {
        var field = GetAnimationSkeletonField(animation);
        if (field == null)
            return false;

        if (*field != null)
        {
            logger.LogWarning(
                "[PapStrip] m_skeleton for {type} was non-null (0x{value:X}); aborting skeleton injection",
                animation->Type, (nint)(*field));
            return false;
        }

        *field = skeleton;
        return true;
    }

    private static unsafe void ClearAnimationSkeletonPointer(hkaAnimation* animation)
    {
        var field = GetAnimationSkeletonField(animation);
        if (field != null)
            *field = null;
    }

    private unsafe bool TryStripUnsupportedCompressedTracksTargetOnly(
        hkaAnimationBinding* binding,
        hkaAnimation* sourceAnimation,
        SkeletonDefinition targetDefinition,
        ReadOnlySpan<int> keptTrackIndices,
        ReadOnlySpan<short> keptBoneIndices,
        RebuildScope scope,
        out string failureReason)
    {
        failureReason = string.Empty;

        // For predictive/quantized, inject a dummy skeleton with target reference poses
        // so sampleTracks can resolve reference-pose-relative compressed data.
        hkaSkeleton* dummySkeleton = null;
        SkeletonReferencePose? targetReferencePoses = null;
        DecompressionLayout layout = default;
        if (RequiresSkeletonForDecompression(sourceAnimation->Type))
        {
            if (!TryGetSkeletonReferencePoses(targetDefinition,
                    out targetReferencePoses, out failureReason))
            {
                _logger.LogDebug("[PapStrip] {reason}", failureReason);
                return false;
            }

            var prefix = CopyQuantizedTransformPrefix(binding, keptTrackIndices, targetReferencePoses, scope.Allocations);
            if (prefix != null)
            {
                if (!TryApplyStrippedTrackMapping(binding, &prefix->Animation, keptTrackIndices,
                        keptBoneIndices, scope.AnnotationRepair, out failureReason))
                    return false;
                return scope.Replacements.TryReplace(binding, &prefix->Animation, out failureReason);
            }
            if (!TryGetDecompressionReferences(binding, targetReferencePoses, out layout, out failureReason))
                return false;
        }
        if (_havokInterleavedAnimationVtbl == IntPtr.Zero)
        {
            failureReason = "Compressed PAP track stripping is unavailable because the Havok interleaved animation vtable was not resolved";
            return false;
        }
        if (targetReferencePoses != null)
        {
            dummySkeleton = AllocateDummySkeleton(targetReferencePoses, layout, scope.Allocations);

            if (!TrySetAnimationSkeletonPointer(sourceAnimation, dummySkeleton, _logger))
            {
                failureReason = $"Skeleton pointer lookup failed for '{sourceAnimation->Type}'";
                return false;
            }
        }

        HkaInterleavedUncompressedAnimation* interleavedAnimation;
        bool decompressSuccess;
        try
        {
            decompressSuccess = TryDecompressCompressedAnimationToInterleaved(
                binding,
                sourceAnimation,
                keptTrackIndices,
                scope.Allocations,
                out interleavedAnimation,
                out failureReason);
        }
        finally
        {
            if (dummySkeleton != null)
            {
                ClearAnimationSkeletonPointer(sourceAnimation);
                scope.Allocations.Release((nint)dummySkeleton->ReferenceFloats.Data);
                scope.Allocations.Release((nint)dummySkeleton->ReferencePose.Data);
                scope.Allocations.Release((nint)dummySkeleton);
            }
        }

        if (!decompressSuccess)
        {
            _logger.LogDebug("[PapStrip] decompression failed: {reason}", failureReason);
            return false;
        }

        if (!TryApplyStrippedTrackMapping(binding, &interleavedAnimation->Animation,
                keptTrackIndices, keptBoneIndices, scope.AnnotationRepair, out failureReason))
        {
            _logger.LogDebug("[PapStrip] interleaved track strip failed: {reason}", failureReason);
            return false;
        }

        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild.recompress"))
        {
            if (!TryReplaceBindingAnimationWithCompressedSalvageOutput(
                    scope.Replacements,
                    binding,
                    sourceAnimation->Type,
                    interleavedAnimation,
                    scope.Allocations,
                    out failureReason))
            {
                _logger.LogDebug("[PapStrip] recompression failed: {reason}", failureReason);
                return false;
            }
        }

        if (binding->Animation.ptr != (hkaAnimation*)interleavedAnimation)
        {
            if (interleavedAnimation->Animation.AnnotationTracks.Data != null)
                scope.AnnotationRepair.RestoreLatest((hkaAnimation*)interleavedAnimation);
            scope.Allocations.Release((nint)interleavedAnimation->Animation.AnnotationTracks.Data);
            scope.Allocations.Release((nint)interleavedAnimation->Transforms.Data);
            scope.Allocations.Release((nint)interleavedAnimation->Floats.Data);
            scope.Allocations.Release((nint)interleavedAnimation);
        }

        return true;
    }

    /// <summary> converts validated animation data after any required reference pose has been attached </summary>
    private unsafe bool TryDecompressCompressedAnimationToInterleaved(
        hkaAnimationBinding* binding,
        hkaAnimation* sourceAnimation,
        ReadOnlySpan<int> keptTrackIndices,
        PapRebuildAllocations allocations,
        out HkaInterleavedUncompressedAnimation* interleavedAnimation,
        out string failureReason)
    {
        interleavedAnimation = null;
        failureReason = string.Empty;

        if (!TryGetDecompressedAnimationBytes(sourceAnimation, out long outputBytes, out failureReason))
            return false;

        allocations.EnsureAvailable(checked(2 * outputBytes
            + 2L * sizeof(HkaInterleavedUncompressedAnimation)
            + 2L * sourceAnimation->AnnotationTracks.Length * sizeof(hkaAnnotationTrack)));

        if (_havokInterleavedConversionCtor is null || _havokInterleavedDtor is null)
        {
            failureReason = "Compressed animation decompression unavailable: conversion constructor or destructor was not resolved";
            return false;
        }

        if (_havokInterleavedAnimationVtbl == IntPtr.Zero)
        {
            failureReason = "Compressed animation decompression unavailable: interleaved vtable was not resolved";
            return false;
        }

        // Allocate a temporary struct for the native ctor to fill. The ctor will internally
        // allocate Transforms/Floats arrays through the Havok allocator. We copy them
        // below and then free them via the dtor.
        var tempSize = Marshal.SizeOf<HkaInterleavedUncompressedAnimation>();
        var tempPtr = (HkaInterleavedUncompressedAnimation*)Marshal.AllocHGlobal(tempSize);

        try
        {
            *tempPtr = default;

            using (OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild.convert"))
                _havokInterleavedConversionCtor(tempPtr, sourceAnimation);

            var transformCount = tempPtr->Transforms.Length;
            if (transformCount <= 0)
            {
                failureReason = "Conversion constructor produced no transform data";
                return false;
            }

            int oldTrackCount = tempPtr->Animation.NumberOfTransformTracks;
            if (binding->TransformTrackToBoneIndices.Length != oldTrackCount)
            {
                failureReason = $"Binding transform-track count {binding->TransformTrackToBoneIndices.Length} did not match animation track count {oldTrackCount}";
                return false;
            }

            allocations.EnsureAvailable(checked(2 * (48L * transformCount + 4L * tempPtr->Floats.Length
                + (long)sourceAnimation->AnnotationTracks.Length * sizeof(hkaAnnotationTrack) + tempSize)));
            interleavedAnimation = CopyInterleavedAnimation(tempPtr, sourceAnimation, keptTrackIndices, allocations);
            return true;
        }
        catch (Exception ex)
        {
            failureReason = ex is InvalidDataException ? ex.Message
                : $"Failed to decompress animation via conversion constructor: {ex.GetType().Name}";
            return false;
        }
        finally
        {
            // Free the Havok-allocated internal arrays. The dtor with flags=0 runs cleanup
            // (frees Transforms/Floats arrays via the Havok allocator) but does not attempt
            // to free the struct itself, which we allocated via Marshal.
            if (_havokInterleavedDtor is not null && tempPtr->Animation.VirtualTable != null)
                _havokInterleavedDtor(tempPtr, 0);

            Marshal.FreeHGlobal((IntPtr)tempPtr);
        }
    }

    internal static unsafe bool CanAllocateDecompressedAnimation(hkaAnimation* animation, out string failureReason)
        => TryGetDecompressedAnimationBytes(animation, out _, out failureReason);

    internal static unsafe bool TryGetDecompressedAnimationBytes(hkaAnimation* animation, out long outputBytes, out string failureReason)
    {
        outputBytes = 0;
        failureReason = string.Empty;
        if (animation == null || animation->NumberOfTransformTracks is <= 0 or > short.MaxValue
            || animation->NumberOfFloatTracks is < 0 or > short.MaxValue)
        {
            failureReason = "Invalid decompression track counts";
            return false;
        }
        int frames;
        switch (animation->Type)
        {
            case hkaAnimation.AnimationType.SplineCompressedAnimation:
                frames = ((HkaSplineCompressedAnimation*)animation)->NumFrames;
                break;
            case hkaAnimation.AnimationType.PredictiveCompressedAnimation:
                frames = ((HkaPredictiveCompressedAnimation*)animation)->NumFrames;
                break;
            case hkaAnimation.AnimationType.QuantizedCompressedAnimation:
                hkArray<byte> data = ((HkaQuantizedCompressedAnimation*)animation)->Data;
                if (data.Data == null || data.Length < 8 || data.Length > data.Capacity)
                {
                    failureReason = "Invalid quantized decompression header";
                    return false;
                }
                frames = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(data.Data + 6, 2));
                break;
            default:
                failureReason = "Unsupported decompression animation type";
                return false;
        }
        outputBytes = frames * (48L * animation->NumberOfTransformTracks + 4L * animation->NumberOfFloatTracks);
        if (frames < 2 || outputBytes > MaxHavokPayloadBytes)
        {
            failureReason = "Decompressed animation exceeds the supported frame or byte budget";
            return false;
        }
        return true;
    }

    private static unsafe bool TryLoadPapHavokResourceFromBytes(
        PreparedPapHavok havokBytes,
        out hkResource* resource,
        out string failureReason)
    {
        return TryLoadHavokResourceFromBytes(havokBytes.Bytes, out resource, out failureReason);
    }

    private static unsafe bool TryLoadHavokResourceFromBytes(
        ReadOnlySpan<byte> havokBytes,
        out hkResource* resource,
        out string failureReason)
    {
        resource = null;
        if (!TryValidateHavokPayload(havokBytes, out failureReason))
            return false;

        try
        {
            hkSerializeUtil.LoadOptions loadOptions = default;
            loadOptions.TypeInfoRegistry = hkBuiltinTypeRegistry.Instance()->GetTypeInfoRegistry();
            loadOptions.ClassNameRegistry = hkBuiltinTypeRegistry.Instance()->GetClassNameRegistry();
            loadOptions.Flags = new hkFlags<hkSerializeUtil.LoadOptionBits, int>
            {
                Storage = (int)hkSerializeUtil.LoadOptionBits.Default
            };

            hkSerializeUtil.ErrorDetails errorDetails = default;
            fixed (byte* data = havokBytes)
            {
                hkIstream* inputStream = stackalloc hkIstream[1];
                inputStream->Ctor3(data, havokBytes.Length);

                try
                {
                    if (inputStream->StreamReader.ptr == null)
                    {
                        failureReason = "Could not create Havok memory stream";
                        return false;
                    }

                    resource = hkSerializeUtil.Load(inputStream->StreamReader.ptr, &errorDetails, &loadOptions);
                }
                finally
                {
                    inputStream->Dtor();
                }
            }

            if (resource == null)
            {
                failureReason = FormatHavokLoadFailure(errorDetails);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            failureReason = $"Could not load Havok resource: {ex.GetType().Name}";
            return false;
        }
    }

    private static bool TryValidateHavokPayload(ReadOnlySpan<byte> havokBytes, out string failureReason)
    {
        failureReason = string.Empty;

        if (havokBytes.Length < HavokBinaryHeaderSize)
        {
            failureReason = $"HKX payload is truncated ({havokBytes.Length} bytes)";
            return false;
        }

        if (havokBytes.Length > MaxHavokPayloadBytes)
        {
            failureReason = $"HKX payload is too large ({havokBytes.Length} bytes)";
            return false;
        }

        var firstMagic = BinaryPrimitives.ReadUInt32LittleEndian(havokBytes[..4]);
        var secondMagic = BinaryPrimitives.ReadUInt32LittleEndian(havokBytes[4..8]);
        if ((firstMagic == HavokPackfileMagic0 && secondMagic == HavokPackfileMagic1)
            || (firstMagic == HavokTagfileMagic0 && secondMagic == HavokTagfileMagic1))
        {
            return true;
        }

        var start = 0;
        while (start < havokBytes.Length && char.IsWhiteSpace((char)havokBytes[start]))
            start++;

        havokBytes = havokBytes[start..];
        if (havokBytes.StartsWith("<?xml"u8) || havokBytes.StartsWith("<hkpackfile"u8))
            return true;

        failureReason = "HKX payload did not start with a recognized Havok packfile header";
        return false;
    }

    private static string FormatHavokLoadFailure(hkSerializeUtil.ErrorDetails errorDetails)
    {
        if (errorDetails.Id.Value == hkSerializeUtil.ErrorDetails.ErrorId.None)
            return "Could not load Havok resource";

        var message = errorDetails.DefaultMessage.String;
        return string.IsNullOrWhiteSpace(message)
            ? $"Could not load Havok resource: {errorDetails.Id.Value}"
            : $"Could not load Havok resource: {errorDetails.Id.Value}: {message}";
    }

    private static unsafe bool TryGetHavokAnimationContainer(
        hkResource* resource,
        out hkRootLevelContainer* rootContainer,
        out hkaAnimationContainer* animationContainer,
        out string failureReason)
    {
        rootContainer = null;
        animationContainer = null;
        failureReason = string.Empty;

        if (resource == null)
        {
            failureReason = "Havok resource pointer was null";
            return false;
        }

        var rootLevelName = @"hkRootLevelContainer"u8;
        fixed (byte* rootLevelPtr = rootLevelName)
        {
            rootContainer = (hkRootLevelContainer*)resource->GetContentsPointer(
                rootLevelPtr,
                hkBuiltinTypeRegistry.Instance()->GetTypeInfoRegistry());
            if (rootContainer == null)
            {
                failureReason = "Havok root container was missing";
                return false;
            }

            animationContainer = FindHavokAnimationContainer(rootContainer);
            if (animationContainer != null)
                return true;

            failureReason = "Havok animation container was missing";
            return false;
        }
    }

    internal static unsafe hkaAnimationContainer* FindHavokAnimationContainer(hkRootLevelContainer* rootContainer)
    {
        return (hkaAnimationContainer*)rootContainer->findObjectByType("hkaAnimationContainer", null);
    }

    private unsafe bool TryCreateSplineCompressedAnimation(
        HkaInterleavedUncompressedAnimation* interleavedAnimation,
        PapRebuildAllocations allocations,
        out HkaSplineCompressedAnimation* splineAnimation,
        out string failureReason)
    {
        splineAnimation = null;
        failureReason = string.Empty;

        if (_havokSplineCtor is null)
        {
            failureReason = "Havok spline animation constructor was not resolved";
            return false;
        }

        // Same pattern as TryDecompressCompressedAnimationToInterleaved: call the native
        // ctor on a temp struct, copy all data to Marshal memory, dtor the temp.
        var tempSize = Marshal.SizeOf<HkaSplineCompressedAnimation>();
        var tempPtr = (HkaSplineCompressedAnimation*)Marshal.AllocHGlobal(tempSize);

        try
        {
            *tempPtr = default;
            _havokSplineCtor(tempPtr, interleavedAnimation);

            long outputBytes = checked((long)tempPtr->Data.Length + tempSize
                + 4L * (tempPtr->BlockOffsets.Length + (long)tempPtr->FloatBlockOffsets.Length
                    + tempPtr->TransformOffsets.Length + tempPtr->FloatOffsets.Length)
                + (long)interleavedAnimation->Animation.AnnotationTracks.Length * sizeof(hkaAnnotationTrack));
            allocations.EnsureAvailable(checked(2 * outputBytes));

            // Same as interleaved: must set fields individually to avoid carrying over
            // hkReferencedObject runtime fields from the native ctor.
            splineAnimation = (HkaSplineCompressedAnimation*)allocations.Allocate(tempSize);
            *splineAnimation = default;

            // Base animation fields
            splineAnimation->Animation.VirtualTable = tempPtr->Animation.VirtualTable;
            splineAnimation->Animation.Type = tempPtr->Animation.Type;
            splineAnimation->Animation.Duration = tempPtr->Animation.Duration;
            splineAnimation->Animation.NumberOfTransformTracks = tempPtr->Animation.NumberOfTransformTracks;
            splineAnimation->Animation.NumberOfFloatTracks = tempPtr->Animation.NumberOfFloatTracks;
            splineAnimation->Animation.ExtractedMotion = tempPtr->Animation.ExtractedMotion;

            var flags = (uint)hkArray<byte>.hkArrayFlags.DontDeallocate;
            var annotationCount = interleavedAnimation->Animation.AnnotationTracks.Length;
            splineAnimation->Animation.AnnotationTracks = CreateArray(flags,
                annotationCount > 0
                    ? new ReadOnlySpan<hkaAnnotationTrack>(interleavedAnimation->Animation.AnnotationTracks.Data, annotationCount)
                    : [],
                allocations);

            // Spline scalar fields
            splineAnimation->NumFrames = tempPtr->NumFrames;
            splineAnimation->NumBlocks = tempPtr->NumBlocks;
            splineAnimation->MaxFramesPerBlock = tempPtr->MaxFramesPerBlock;
            splineAnimation->MaskAndQuantizationSize = tempPtr->MaskAndQuantizationSize;
            splineAnimation->BlockDuration = tempPtr->BlockDuration;
            splineAnimation->BlockInverseDuration = tempPtr->BlockInverseDuration;
            splineAnimation->FrameDuration = tempPtr->FrameDuration;
            splineAnimation->Endian = tempPtr->Endian;

            // copy native arrays before releasing the compression result and its input buffers
            splineAnimation->BlockOffsets = CreateArray(flags,
                new ReadOnlySpan<uint>(tempPtr->BlockOffsets.Data, tempPtr->BlockOffsets.Length), allocations);
            splineAnimation->FloatBlockOffsets = CreateArray(flags,
                new ReadOnlySpan<uint>(tempPtr->FloatBlockOffsets.Data, tempPtr->FloatBlockOffsets.Length), allocations);
            splineAnimation->TransformOffsets = CreateArray(flags,
                new ReadOnlySpan<uint>(tempPtr->TransformOffsets.Data, tempPtr->TransformOffsets.Length), allocations);
            splineAnimation->FloatOffsets = CreateArray(flags,
                new ReadOnlySpan<uint>(tempPtr->FloatOffsets.Data, tempPtr->FloatOffsets.Length), allocations);
            splineAnimation->Data = CreateArray(flags,
                new ReadOnlySpan<byte>(tempPtr->Data.Data, tempPtr->Data.Length), allocations);

            // The loaded resource keeps borrowed motion alive through serialization.

            return true;
        }
        catch (Exception ex)
        {
            failureReason = ex is InvalidDataException ? ex.Message
                : $"Could not recompress interleaved animation: {ex.GetType().Name}";
            return false;
        }
        finally
        {
            // Dtor frees Havok-allocated internal arrays. Reads the dtor from the
            // spline vtable (set by the ctor).
            if (tempPtr->Animation.VirtualTable != null)
            {
                var dtorAddress = Marshal.ReadIntPtr((IntPtr)tempPtr->Animation.VirtualTable);
                if (dtorAddress != IntPtr.Zero)
                {
                    var dtor = Marshal.GetDelegateForFunctionPointer<HavokInterleavedDtorDelegate>(dtorAddress);
                    dtor((HkaInterleavedUncompressedAnimation*)tempPtr, 0);
                }
            }

            Marshal.FreeHGlobal((IntPtr)tempPtr);
        }
    }
    private static void DeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static unsafe bool TryStripUnsupportedInterleavedTracksTargetOnly(
        hkaAnimationBinding* binding,
        hkaAnimation* animation,
        ReadOnlySpan<int> keptTrackIndices,
        ReadOnlySpan<short> keptBoneIndices,
        PapAnnotationRepair annotationRepair,
        out string failureReason)
    {
        failureReason = string.Empty;
        if (animation == null)
        {
            failureReason = "Binding animation pointer was null";
            return false;
        }

        if (animation->Type != hkaAnimation.AnimationType.InterleavedAnimation)
        {
            failureReason = $"Unsupported Havok animation type '{animation->Type}' for track stripping";
            return false;
        }

        var oldTrackCount = animation->NumberOfTransformTracks;
        if (oldTrackCount <= 0)
        {
            failureReason = "Interleaved animation had no transform tracks";
            return false;
        }

        if (keptTrackIndices.Length == 0)
        {
            failureReason = "Track stripping removed every transform track";
            return false;
        }

        var interleaved = (HkaInterleavedUncompressedAnimation*)animation;
        if (interleaved->Transforms.Length % oldTrackCount != 0)
        {
            failureReason = $"Interleaved transform buffer length {interleaved->Transforms.Length} was not divisible by track count {oldTrackCount}";
            return false;
        }

        var frameCount = interleaved->Transforms.Length / oldTrackCount;
        var compactedTransformCount = frameCount * keptTrackIndices.Length;

        if (!annotationRepair.TryRemap(animation, keptTrackIndices, oldTrackCount, out failureReason))
            return false;

        var transforms = interleaved->Transforms.Data;
        var compactedIdx = 0;
        for (int frame = 0; frame < frameCount; frame++)
        {
            var frameOffset = frame * oldTrackCount;
            for (int trackIndex = 0; trackIndex < keptTrackIndices.Length; trackIndex++)
                transforms[compactedIdx++] = transforms[frameOffset + keptTrackIndices[trackIndex]];
        }
        interleaved->Transforms.Length = compactedTransformCount;

        ApplyStrippedTrackMapping(binding, animation, keptBoneIndices);
        return true;
    }

    private static unsafe bool TryApplyStrippedTrackMapping(hkaAnimationBinding* binding, hkaAnimation* animation,
        ReadOnlySpan<int> keptTrackIndices, ReadOnlySpan<short> keptBoneIndices,
        PapAnnotationRepair annotationRepair, out string failureReason)
    {
        if (!annotationRepair.TryRemap(animation, keptTrackIndices,
                binding->Animation.ptr->NumberOfTransformTracks, out failureReason))
            return false;
        ApplyStrippedTrackMapping(binding, animation, keptBoneIndices);
        return true;
    }

    private static unsafe void ApplyStrippedTrackMapping(hkaAnimationBinding* binding,
        hkaAnimation* animation, ReadOnlySpan<short> keptBoneIndices)
    {
        var trackToBone = binding->TransformTrackToBoneIndices.Data;
        for (int i = 0; i < keptBoneIndices.Length; i++)
            trackToBone[i] = keptBoneIndices[i];
        binding->TransformTrackToBoneIndices.Length = keptBoneIndices.Length;

        animation->NumberOfTransformTracks = keptBoneIndices.Length;
    }

    internal static unsafe HkaQuantizedCompressedAnimation* CopyQuantizedTransformPrefix(hkaAnimationBinding* binding,
        ReadOnlySpan<int> tracks, SkeletonReferencePose references, PapRebuildAllocations allocations)
    {
        if (!CanStripBindingTracks(binding, out _)
            || binding->Animation.ptr->Type != hkaAnimation.AnimationType.QuantizedCompressedAnimation
            || binding->PartitionIndices.Length != 0 || references.BoneCount != tracks.Length
            || !IsTrackPrefix(tracks))
            return null;
        var source = (HkaQuantizedCompressedAnimation*)binding->Animation.ptr;
        if (source->Skeleton != null || !SkeletonMappingValidator.HasValidArrayShape(source->Data)
            || source->Animation.NumberOfTransformTracks is <= 0 or > short.MaxValue
            || source->Animation.NumberOfFloatTracks is < 0 or > short.MaxValue
            || !SkeletonMappingValidator.HasValidArrayShape(source->Animation.AnnotationTracks))
            return null;
        ReadOnlySpan<byte> data = new(source->Data.Data, source->Data.Length);
        if (!QuantizedPayloadValidator.CanTrimTransformPrefix(data, tracks.Length))
            return null;
        QuantizedAnimationHeader header = MemoryMarshal.Read<QuantizedAnimationHeader>(data);
        if (header.SerializedTransformMaskCount != source->Animation.NumberOfTransformTracks)
            return null;
        for (int i = 0; i < binding->TransformTrackToBoneIndices.Length; ++i)
            if (binding->TransformTrackToBoneIndices[i] != i)
                return null;
        int floats = 0;
        foreach (byte mask in data.Slice(QuantizedAnimationHeader.Size + header.SerializedTransformMaskCount, header.SerializedFloatMaskCount))
            floats += mask == 0 ? 0 : 1;
        if (floats != source->Animation.NumberOfFloatTracks
            || !TryValidateRepairFloatReferences(binding, references, header.SerializedFloatMaskCount, out _))
            return null;

        allocations.EnsureAvailable(checked(sizeof(HkaQuantizedCompressedAnimation) + (long)data.Length
            + (long)source->Animation.AnnotationTracks.Length * sizeof(hkaAnnotationTrack)));
        var output = (HkaQuantizedCompressedAnimation*)allocations.Allocate(sizeof(HkaQuantizedCompressedAnimation));
        *output = new()
        {
            Animation = new()
            {
                VirtualTable = source->Animation.VirtualTable,
                Type = source->Animation.Type,
                Duration = source->Animation.Duration,
                NumberOfTransformTracks = tracks.Length,
                NumberOfFloatTracks = floats,
                ExtractedMotion = source->Animation.ExtractedMotion,
                AnnotationTracks = CreateArray(0, new ReadOnlySpan<hkaAnnotationTrack>(source->Animation.AnnotationTracks.Data,
                    source->Animation.AnnotationTracks.Length), allocations),
            },
            Data = CreateArray(0, data, allocations),
        };
        Span<byte> bytes = new(output->Data.Data, output->Data.Length);
        data.Slice(QuantizedAnimationHeader.Size + header.SerializedTransformMaskCount, header.SerializedFloatMaskCount)
            .CopyTo(bytes[(QuantizedAnimationHeader.Size + tracks.Length)..]);
        header.SerializedTransformMaskCount = (ushort)tracks.Length;
        MemoryMarshal.Write(bytes, in header);
        return output;
    }

    internal static unsafe HkaInterleavedUncompressedAnimation* CopyInterleavedAnimation(
        HkaInterleavedUncompressedAnimation* samples, hkaAnimation* metadata,
        ReadOnlySpan<int> keptTracks, PapRebuildAllocations allocations)
    {
        int tracks = samples->Animation.NumberOfTransformTracks;
        int floats = samples->Animation.NumberOfFloatTracks;
        if (tracks <= 0 || floats < 0 || !SkeletonMappingValidator.HasValidArrayShape(samples->Transforms)
            || samples->Transforms.Length <= 0 || samples->Transforms.Length % tracks != 0
            || !SkeletonMappingValidator.HasValidArrayShape(samples->Floats)
            || (long)(samples->Transforms.Length / tracks) * floats > samples->Floats.Length
            || !SkeletonMappingValidator.HasValidArrayShape(metadata->AnnotationTracks))
            throw new InvalidDataException("Invalid interleaved animation copy source");

        allocations.EnsureAvailable(checked(sizeof(HkaInterleavedUncompressedAnimation)
            + 48L * (samples->Transforms.Length / tracks) * keptTracks.Length
            + 4L * samples->Floats.Length + (long)metadata->AnnotationTracks.Length * sizeof(hkaAnnotationTrack)));
        using var profile = OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild.copy");
        var output = (HkaInterleavedUncompressedAnimation*)allocations.Allocate(sizeof(HkaInterleavedUncompressedAnimation));
        // Copy fields individually so native reference counts do not reach the serializer.
        *output = new()
        {
            Animation = new()
            {
                VirtualTable = samples->Animation.VirtualTable,
                Type = hkaAnimation.AnimationType.InterleavedAnimation,
                Duration = samples->Animation.Duration,
                NumberOfTransformTracks = tracks,
                NumberOfFloatTracks = floats,
                ExtractedMotion = metadata->ExtractedMotion,
                AnnotationTracks = CreateArray(0, new ReadOnlySpan<hkaAnnotationTrack>(metadata->AnnotationTracks.Data,
                    metadata->AnnotationTracks.Length), allocations),
            },
            Transforms = CopyRetainedTransforms(0, new ReadOnlySpan<hkQsTransformf>(samples->Transforms.Data,
                samples->Transforms.Length), tracks, keptTracks, allocations),
            Floats = CreateArray(0, new ReadOnlySpan<float>(samples->Floats.Data, samples->Floats.Length), allocations),
        };
        return output;
    }

    internal static unsafe hkArray<hkQsTransformf> CopyRetainedTransforms(uint flags,
        ReadOnlySpan<hkQsTransformf> transforms, int oldTrackCount, ReadOnlySpan<int> keptTrackIndices,
        PapRebuildAllocations allocations)
    {
        if (oldTrackCount <= 0 || transforms.IsEmpty || transforms.Length % oldTrackCount != 0 || keptTrackIndices.Length == 0)
            throw new InvalidDataException("Invalid interleaved transform selection");
        int previous = -1;
        foreach (int track in keptTrackIndices)
        {
            if (track <= previous || track >= oldTrackCount)
                throw new InvalidDataException("Invalid interleaved transform selection");
            previous = track;
        }

        int frameCount = transforms.Length / oldTrackCount;
        int count = checked(frameCount * keptTrackIndices.Length);
        hkQsTransformf* data = (hkQsTransformf*)allocations.Allocate(checked(count * sizeof(hkQsTransformf)));
        int destination = 0;
        for (int frame = 0; frame < frameCount; ++frame)
        {
            int offset = frame * oldTrackCount;
            foreach (int track in keptTrackIndices)
                data[destination++] = transforms[offset + track];
        }
        return new()
        {
            Data = data,
            Length = count,
            CapacityAndFlags = (int)(flags | (uint)hkArray<hkQsTransformf>.hkArrayFlags.DontDeallocate | (uint)count),
        };
    }

    private unsafe bool TryReplaceBindingAnimationWithCompressedSalvageOutput(
        PapAnimationReplacement replacements,
        hkaAnimationBinding* binding,
        hkaAnimation.AnimationType sourceAnimationType,
        HkaInterleavedUncompressedAnimation* interleavedAnimation,
        PapRebuildAllocations allocations,
        out string failureReason)
    {
        var outputKind = SelectCompressedSalvageOutputKind(sourceAnimationType);
        if (outputKind == CompressedSalvageOutputKind.Spline)
        {
            if (!TryCreateSplineCompressedAnimation(interleavedAnimation, allocations, out var splineAnimation, out failureReason))
                return false;

            return replacements.TryReplace(
                binding,
                (hkaAnimation*)splineAnimation,
                out failureReason);
        }

        return replacements.TryReplace(
            binding,
            (hkaAnimation*)interleavedAnimation,
            out failureReason);
    }

    private CompressedSalvageOutputKind SelectCompressedSalvageOutputKind(hkaAnimation.AnimationType sourceAnimationType)
        => sourceAnimationType == hkaAnimation.AnimationType.SplineCompressedAnimation && _havokSplineCtor is not null
            ? CompressedSalvageOutputKind.Spline
            : CompressedSalvageOutputKind.Interleaved;

    private static unsafe hkArray<T> CreateArray<T>(
        uint flags,
        ReadOnlySpan<T> data,
        PapRebuildAllocations allocations)
        where T : unmanaged
    {
        var count = data.Length;
        IntPtr arrayPtr = IntPtr.Zero;

        if (count > 0)
        {
            var elementSize = Marshal.SizeOf<T>();
            arrayPtr = allocations.Allocate(checked(elementSize * count));

            var destination = new Span<T>((void*)arrayPtr, count);
            data.CopyTo(destination);
        }

        // *We* allocate and deallocate Data with Marshal. Tell Havok not to touch it.
        const uint dontDeallocate = (uint)hkArray<T>.hkArrayFlags.DontDeallocate;

        return new hkArray<T>
        {
            CapacityAndFlags = (int)(flags | dontDeallocate | (uint)count),
            Length = count,
            Data = (T*)arrayPtr
        };
    }

    private static unsafe bool TrySaveHavokContainerToFile(
        hkRootLevelContainer* container,
        string outputPath,
        out string failureReason)
    {
        failureReason = string.Empty;

        try
        {
            using var profile = OperationTimingProfile.MeasureCurrent("penumbra.pap_rebuild.save");
            hkResult result = new() { Result = hkResult.hkResultEnum.Failure };
            var rootLevelName = @"hkRootLevelContainer"u8;
            fixed (byte* n1 = rootLevelName)
            {
                var className = hkBuiltinTypeRegistry.Instance()->GetClassNameRegistry()->GetClassByName(n1);
                if (className == null)
                {
                    failureReason = "Could not resolve Havok root container class";
                    return false;
                }

                var oStream = stackalloc hkOstream[1];
                oStream->Ctor(outputPath);

                try
                {
                    hkSerializeUtil.SaveOptions saveOptions = default;
                    saveOptions.Flags = new hkFlags<hkSerializeUtil.SaveOptionBits, int>
                    {
                        Storage = (int)hkSerializeUtil.SaveOptionBits.Default
                    };

                    hkSerializeUtil.Save(&result, container, className, oStream->StreamWriter.ptr, saveOptions);
                }
                finally
                {
                    oStream->Dtor();
                }
            }

            if (result.Result == hkResult.hkResultEnum.Success)
                return true;
            failureReason = "Havok serialization failed";
            return false;
        }
        catch (Exception ex)
        {
            failureReason = $"Could not save rebuilt Havok payload: {ex.GetType().Name}";
            return false;
        }
    }

    internal static bool TryReadSavedHavokPayload(string outputPath, hkResult.hkResultEnum saveResult,
        out byte[]? havokBytes, out string failureReason)
    {
        havokBytes = null;
        failureReason = string.Empty;
        if (saveResult != hkResult.hkResultEnum.Success)
        {
            failureReason = "Havok serialization failed";
            return false;
        }

        try
        {
            using FileStream stream = File.Open(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length <= 8)
            {
                failureReason = "Rebuilt Havok payload was empty";
                return false;
            }
            if (length > AnimationGuardPolicy.MaximumPapBytes)
            {
                failureReason = "Rebuilt Havok payload exceeds the validation byte budget";
                return false;
            }

            byte[] bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            havokBytes = bytes;
            return true;
        }
        catch (Exception ex)
        {
            failureReason = $"Could not read rebuilt Havok payload: {ex.GetType().Name}";
            return false;
        }
    }
}
