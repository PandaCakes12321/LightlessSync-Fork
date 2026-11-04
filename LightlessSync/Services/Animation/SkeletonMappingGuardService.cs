using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Playback;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal sealed unsafe partial class SkeletonMappingGuardService(
    ILogger<SkeletonMappingGuardService> logger,
    IGameInteropProvider gameInteropProvider,
    ISigScanner sigScanner,
    IFramework framework) : IHostedService, IDisposable
{
    [StructLayout(LayoutKind.Explicit, Size = 0x90)]
    private struct NativeAnimationControlVTable
    {
        [FieldOffset(0x88)] public delegate* unmanaged<hkaAnimationControl*, hkaSkeletonMapper*> GetSkeletonMapper;
    }

    private const string SetSkeletonMapperSignature = "48 89 5C 24 ?? 57 48 83 EC ?? 4C 8B 81 ?? ?? ?? ?? 48 8B FA 48 8B D9";
    private const string SetupSkeletonMappingSignature = "4C 89 4C 24 ?? 4C 89 44 24 ?? 55 53 56";
    private const string ReserveArraySignature = "48 89 5C 24 ?? 48 89 74 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC ?? 8B 74 24";
    private const string HavokAllocatorSignature = "48 8D 15 ?? ?? ?? ?? 45 8B CF 48 8D 4D ?? 44 0F 4C C8 4D 8B C4";
    private static readonly TimeSpan WarningInterval = TimeSpan.FromSeconds(30);

    private delegate nint SetSkeletonMapperDelegate(hkaDefaultAnimationControl* control, hkaSkeletonMapper* mapper);
    private delegate void SetupSkeletonMappingDelegate(
        hkaSkeletonMapper* mapper,
        hkaAnimationBinding* binding,
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices);

    private readonly Lock _warningLock = new();
    private Hook<SetSkeletonMapperDelegate>? _setSkeletonMapperHook;
    private Hook<SetupSkeletonMappingDelegate>? _setupSkeletonMappingHook;
    private Hook<hkaAnimatedSkeleton.Delegates.addAnimationControl>? _addAnimationControlHook;
    private delegate* unmanaged<int*, void*, hkArray<short>*, int, int, void> _reserveArray;
    private nint _havokAllocator;
    private DateTime _nextWarningUtc;
    private int _suppressedWarnings;

    private void ResolveHooks()
    {
        var setMapperAddress = sigScanner.ScanText(SetSkeletonMapperSignature);
        var setupMappingAddress = sigScanner.ScanText(SetupSkeletonMappingSignature);
        var addAnimationControlAddress = hkaAnimatedSkeleton.Addresses.addAnimationControl.Value;
        if (addAnimationControlAddress == 0)
            throw new InvalidOperationException("Could not resolve the address of hkaAnimatedSkeleton.addAnimationControl.");
        _reserveArray = (delegate* unmanaged<int*, void*, hkArray<short>*, int, int, void>)sigScanner.ScanText(ReserveArraySignature);
        _havokAllocator = sigScanner.GetStaticAddressFromSig(HavokAllocatorSignature);

        _setSkeletonMapperHook = gameInteropProvider.HookFromAddress<SetSkeletonMapperDelegate>(setMapperAddress, SetSkeletonMapperDetour);
        _setupSkeletonMappingHook = gameInteropProvider.HookFromAddress<SetupSkeletonMappingDelegate>(setupMappingAddress, SetupSkeletonMappingDetour);
        _addAnimationControlHook = gameInteropProvider.HookFromAddress<hkaAnimatedSkeleton.Delegates.addAnimationControl>(addAnimationControlAddress, AddAnimationControlDetour);
    }

    internal static void ValidateSamplingLayouts()
    {
        Check<hkaSkeletonMapper>(nameof(hkaSkeletonMapper.Mapping), 0x10);
        Check<hkaSkeletonMapperData>(nameof(hkaSkeletonMapperData.SkeletonA), 0);
        Check<hkaSkeleton>(nameof(hkaSkeleton.ReferencePose), 0x38);
        Check<hkaAnimationControl>(nameof(hkaAnimationControl.Binding), 0x38);
        Check<hkaDefaultAnimationControl>(nameof(hkaDefaultAnimationControl.Mapper), 0xB8);
        Check<hkaAnimationBinding>(nameof(hkaAnimationBinding.TransformTrackToBoneIndices), 0x20);
        Check<hkaAnimationBinding>(nameof(hkaAnimationBinding.FloatTrackToFloatSlotIndices), 0x30);
        Check<hkaDefaultAnimationControl.hkaDefaultAnimationControlMapperData>(
            nameof(hkaDefaultAnimationControl.hkaDefaultAnimationControlMapperData.DstTrackToBoneIndices), 0x38);
        Check<hkArray<short>>(nameof(hkArray<short>.Data), 0);
        Check<hkArray<short>>(nameof(hkArray<short>.Length), 8);

        static void Check<T>(string field, int expected) where T : unmanaged
        {
            nint actual = Marshal.OffsetOf<T>(field);
            if (actual != expected)
                throw new InvalidOperationException($"Animation correction layout mismatch for {typeof(T).Name}.{field}: expected offset 0x{expected:X}, loaded layout reports 0x{actual:X}");
        }
    }

    private nint SetSkeletonMapperDetour(hkaDefaultAnimationControl* control, hkaSkeletonMapper* mapper)
    {
        if (control == null)
            return nint.Zero;

        var outputShape = default(SkeletonMappingOutputShape);
        if (mapper != null)
        {
            try
            {
                if (!SkeletonMappingValidator.TryValidateMapper(
                        control,
                        mapper,
                        out outputShape,
                        out var failure))
                {
                    LogRejection("set mapper", failure, control: (hkaAnimationControl*)control, mapper: mapper);
                    mapper = null;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not validate an animation while setting its skeleton mapper; disabling the mapper");
                mapper = null;
            }
        }

        var result = _setSkeletonMapperHook!.Original(control, mapper);
        if (mapper == null)
            return result;
        if (HasExpectedOutputShape(control->Mapper, mapper, outputShape))
            return result;

        // failed setup allocations can leave a half built mapper attached
        LogRejection(
            "set mapper",
            new SkeletonMappingValidationFailure("incomplete mapping setup"),
            control: (hkaAnimationControl*)control,
            mapper: mapper);
        return _setSkeletonMapperHook.Original(control, null);
    }

    private void SetupSkeletonMappingDetour(
        hkaSkeletonMapper* mapper,
        hkaAnimationBinding* binding,
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices)
    {
        var failure = default(SkeletonMappingValidationFailure);
        var prepared = false;
        try
        {
            prepared = TryPrepareMappingArrays(
                mapper,
                binding,
                sourceBoneToTrackIndices,
                destinationBoneToTrackIndices,
                destinationTrackToBoneIndices,
                out failure);
        }
        catch (Exception ex)
        {
            failure = new SkeletonMappingValidationFailure("mapping setup validation failed");
            logger.LogError(ex, "Could not validate an animation while setting up its skeleton mapping");
        }

        if (!prepared)
        {
            ClearMappingOutputs(sourceBoneToTrackIndices, destinationBoneToTrackIndices, destinationTrackToBoneIndices);
            LogRejection("setup mapping", failure, binding: binding, mapper: mapper);
            return;
        }

        _setupSkeletonMappingHook!.Original(
            mapper,
            binding,
            sourceBoneToTrackIndices,
            destinationBoneToTrackIndices,
            destinationTrackToBoneIndices);
    }

    private bool TryPrepareMappingArrays(
        hkaSkeletonMapper* mapper,
        hkaAnimationBinding* binding,
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (mapper == null
         || binding == null
         || sourceBoneToTrackIndices == null
         || destinationBoneToTrackIndices == null
         || destinationTrackToBoneIndices == null)
        {
            failure = new SkeletonMappingValidationFailure("missing mapping setup input");
            return false;
        }

        if (!SkeletonMappingValidator.TryValidateMapping(binding, mapper, out var outputShape, out failure))
            return false;

        return TryEnsureCapacity(
                sourceBoneToTrackIndices,
                outputShape.SourceCapacity,
                "source bone map allocation",
                out failure)
            && TryEnsureCapacity(
                destinationBoneToTrackIndices,
                outputShape.DestinationBoneCount,
                "destination bone map allocation",
                out failure)
            && TryEnsureCapacity(
                destinationTrackToBoneIndices,
                outputShape.DestinationTrackCount,
                "destination track map allocation",
                out failure);
    }

    private bool TryEnsureCapacity(
        hkArray<short>* array,
        int requiredCapacity,
        string failureReason,
        out SkeletonMappingValidationFailure failure)
    {
        failure = default;
        if (!SkeletonMappingValidator.HasValidArrayShape(*array))
        {
            failure = new SkeletonMappingValidationFailure(
                "invalid mapping output array",
                -1,
                array->Length,
                array->Capacity);
            return false;
        }

        if (requiredCapacity == 0 || array->Capacity >= requiredCapacity)
            return true;

        var reserveResult = 1;
        _reserveArray(&reserveResult, (void*)_havokAllocator, array, requiredCapacity, sizeof(short));
        if (reserveResult == 0
         && array->Capacity >= requiredCapacity
         && array->Data != null)
        {
            return true;
        }

        failure = new SkeletonMappingValidationFailure(
            failureReason,
            -1,
            requiredCapacity,
            array->Capacity);
        return false;
    }

    private void AddAnimationControlDetour(hkaAnimatedSkeleton* skeleton, hkaAnimationControl* control)
    {
        hkaSkeletonMapper* mapper = null;
        try
        {
            mapper = GetSkeletonMapper(control);
            if (SkeletonMappingValidator.TryValidateControl(skeleton, control, mapper, out var failure, _samplingCorrectionsEnabled))
            {
                _addAnimationControlHook!.Original(skeleton, control);
                return;
            }

            LogRejection("add control", failure, animatedSkeleton: skeleton, control: control, mapper: mapper);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not validate an animation while adding its control; skipping the animation control");
        }
    }

    private static hkaSkeletonMapper* GetSkeletonMapper(hkaAnimationControl* control)
    {
        if (control == null)
            return null;

        var vtable = *(NativeAnimationControlVTable**)control;
        if (vtable == null || vtable->GetSkeletonMapper == null)
            return null;

        // slot 17 returns the mapper for default controls and null for the base control
        return vtable->GetSkeletonMapper(control);
    }

    private static bool HasExpectedOutputShape(
        hkaDefaultAnimationControl.hkaDefaultAnimationControlMapperData* mapperData,
        hkaSkeletonMapper* mapper,
        SkeletonMappingOutputShape expected)
        => mapperData != null
        && mapperData->Mapper == mapper
        && HasExpectedLength(mapperData->SrcBoneToTrackIndices, expected.SourceBoneCount)
        && HasExpectedLength(mapperData->DstBoneToTrackIndices, expected.DestinationBoneCount)
        && HasExpectedLength(mapperData->DstTrackToBoneIndices, expected.DestinationTrackCount);

    private static bool HasExpectedLength(hkArray<short> array, int expectedLength)
        => array.Length == expectedLength
        && SkeletonMappingValidator.HasValidArrayShape(array);

    private static void ClearMappingOutputs(
        hkArray<short>* sourceBoneToTrackIndices,
        hkArray<short>* destinationBoneToTrackIndices,
        hkArray<short>* destinationTrackToBoneIndices)
    {
        if (sourceBoneToTrackIndices != null)
            sourceBoneToTrackIndices->Length = 0;
        if (destinationBoneToTrackIndices != null)
            destinationBoneToTrackIndices->Length = 0;
        if (destinationTrackToBoneIndices != null)
            destinationTrackToBoneIndices->Length = 0;
    }

    private void DisableHooks()
    {
        _addAnimationControlHook?.Disable();
        _setSkeletonMapperHook?.Disable();
        _setupSkeletonMappingHook?.Disable();
        DisposeSamplingCorrections();
    }

    private void DisposeHooks()
    {
        DisableHooks();
        _setSkeletonMapperHook?.Dispose();
        _setupSkeletonMappingHook?.Dispose();
        _addAnimationControlHook?.Dispose();
        _setSkeletonMapperHook = null;
        _setupSkeletonMappingHook = null;
        _addAnimationControlHook = null;
    }

    private void LogRejection(
        string stage,
        SkeletonMappingValidationFailure failure,
        hkaAnimatedSkeleton* animatedSkeleton = null,
        hkaAnimationControl* control = null,
        hkaAnimationBinding* binding = null,
        hkaSkeletonMapper* mapper = null)
    {
        if (!logger.IsEnabled(LogLevel.Warning))
            return;

        var now = DateTime.UtcNow;
        var suppressed = 0;
        lock (_warningLock)
        {
            if (now < _nextWarningUtc)
            {
                _suppressedWarnings++;
                return;
            }

            _nextWarningUtc = now + WarningInterval;
            suppressed = _suppressedWarnings;
            _suppressedWarnings = 0;
        }

        var skeleton = animatedSkeleton != null ? animatedSkeleton->Skeleton : null;
        if (control != null && binding == null)
            binding = control->Binding.ptr;

        var inspectBinding = !string.Equals(failure.Reason, "missing mapping setup input", StringComparison.Ordinal);
        var animation = inspectBinding && binding != null ? binding->Animation.ptr : null;
        var transformTracks = inspectBinding && binding != null ? binding->TransformTrackToBoneIndices.Length : -1;
        logger.LogWarning(
            "Blocked an animation that is not compatible with the loaded skeleton: {reason} "
            + "(stage={stage}, index={index}, value={value}, limit={limit}, animatedSkeleton=0x{animatedSkeleton:X}, "
            + "skeleton=0x{skeleton:X}, skeletonBones={skeletonBones}, control=0x{control:X}, binding=0x{binding:X}, "
            + "animation=0x{animation:X}, transformTracks={transformTracks}, mapper=0x{mapper:X}, suppressed={suppressed})",
            failure.Reason,
            stage,
            failure.Index,
            failure.Value,
            failure.Limit,
            (nuint)animatedSkeleton,
            (nuint)skeleton,
            skeleton != null ? skeleton->Bones.Length : -1,
            (nuint)control,
            (nuint)binding,
            (nuint)animation,
            transformTracks,
            (nuint)mapper,
            suppressed);

        if (string.Equals(failure.Reason, "predictive rotation destination", StringComparison.Ordinal))
        {
            var context = CapturePredictiveRejection(animatedSkeleton, control, mapper);
            if (context != null)
                logger.LogWarning("Predictive animation rejection context (samplingCorrectionsEnabled={samplingCorrectionsEnabled}): {context}",
                    _samplingCorrectionsEnabled, context);
        }
    }
}
