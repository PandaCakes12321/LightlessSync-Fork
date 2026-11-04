using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Common.Base.Object;
using FFXIVClientStructs.Havok.Common.Serialize.Resource;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace LightlessSync.Services.Animation;

internal sealed partial class PapHavokRuntimeService : IDisposable
{
    private const int MaximumWorkerItemsPerUpdate = 128;
    private readonly ILogger<PapHavokRuntimeService> _logger;
    private readonly IFramework _framework;
    private readonly ActorObjectService _actors;
    private readonly IDataManager _dataManager;
    private readonly AnimationRuntimeCacheManager _animationRuntimeCacheManager;
    private readonly IntPtr _havokInterleavedAnimationVtbl;
    private readonly HavokSplineCtorDelegate? _havokSplineCtor;
    private readonly HavokInterleavedConversionCtorDelegate? _havokInterleavedConversionCtor;
    private readonly HavokInterleavedDtorDelegate? _havokInterleavedDtor;
    private readonly ConcurrentQueue<IHavokWorkerItem> _havokWorkerQueue = new();
    private readonly ConcurrentDictionary<string, SkeletonDefinition> _skeletonCapabilityCache = new(StringComparer.OrdinalIgnoreCase);
    private int _havokWorkerDisposed;

#if DEBUG
    // used by debug UI
    internal static Func<string, string, int, CancellationToken, Task<string>>? DebugStripPapFunc { get; private set; }
#endif

    public PapHavokRuntimeService(
        ILogger<PapHavokRuntimeService> logger,
        IFramework framework,
        IDataManager dataManager,
        AnimationRuntimeCacheManager animationRuntimeCacheManager,
        ISigScanner sigScanner,
        ActorObjectService actors)
    {
        _logger                       = logger;
        _framework                    = framework;
        _actors                       = actors;
        _dataManager                  = dataManager;

        _animationRuntimeCacheManager = animationRuntimeCacheManager;
        _havokInterleavedAnimationVtbl = ResolveHavokInterleavedAnimationVtbl(sigScanner);
        _havokSplineCtor = ResolveHavokSplineCtor(sigScanner);
        _havokInterleavedConversionCtor = ResolveHavokInterleavedConversionCtor(sigScanner);
        _havokInterleavedDtor = ResolveHavokInterleavedDtor();

#if DEBUG
        DebugStripPapFunc = DebugStripPapToMaxBoneIndexAsync;
#endif
        _framework.Update += HavokWorkerFrameworkUpdate;
    }

    private interface IHavokWorkerItem
    {
        bool TryExecute();
        void Cancel(Exception exception);
    }

    private sealed class HavokWorkerItem<T>(
        Func<T> work,
        TaskCompletionSource<T> completion,
        CancellationToken cancellationToken,
        string operationName,
        string profileBucket,
        OperationTimingProfile? profile,
        long queuedAt,
        ILogger<PapHavokRuntimeService> logger) : IHavokWorkerItem
    {
        public bool TryExecute()
        {
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
                return false;
            }

            long startedAt = OperationTimingProfile.GetTimestamp();
            try
            {
                using var nativeProfile = LightlessProfiler.Measure(ProfileZone.HavokWorkerExecute);
                using var profileActivation = OperationTimingProfile.Activate(profile);
                profile?.RecordElapsed($"{profileBucket}.queue", queuedAt);
                using (profile?.Measure($"{profileBucket}.execute") ?? default)
                {
                    completion.TrySetResult(work());
                }
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested || ex.CancellationToken == cancellationToken)
            {
                completion.TrySetCanceled(cancellationToken.IsCancellationRequested ? cancellationToken : ex.CancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unhandled exception in Havok worker during {operation}", operationName);
                completion.TrySetException(ex);
            }
            finally
            {
                double elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                if (elapsedMs >= 50)
                {
                    logger.LogDebug(
                        "Slow Havok work on framework during {Operation}: {ExecutionMs:0.###}ms execution, {QueueMs:0.###}ms queue wait",
                        operationName, elapsedMs, Stopwatch.GetElapsedTime(queuedAt, startedAt).TotalMilliseconds);
                }
            }
            return true;
        }

        public void Cancel(Exception exception)
        {
            if (exception is OperationCanceledException canceled)
            {
                completion.TrySetCanceled(canceled.CancellationToken);
                return;
            }

            completion.TrySetException(exception);
        }
    }

    private void HavokWorkerFrameworkUpdate(IFramework framework)
    {
        if (Volatile.Read(ref _havokWorkerDisposed) != 0)
            return;

        for (int i = 0; i < MaximumWorkerItemsPerUpdate && Volatile.Read(ref _havokWorkerDisposed) == 0; ++i)
        {
            if (!_havokWorkerQueue.TryDequeue(out var item) || item.TryExecute())
                break;
        }
    }

    internal async Task<string?> ResolveFaceTargetSkeletonGamePathAsync(string? glamourerState, string familyCode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _havokWorkerDisposed) != 0, this);
        if (string.IsNullOrWhiteSpace(glamourerState) || !familyCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
            return null;

        int? ReadFace() => AnimationTargetUtility.TryGetFaceCustomizeValue(glamourerState, out int value) ? value : null;
        int? face = _framework.IsInFrameworkUpdateThread
            ? await Task.Run(ReadFace, cancellationToken).ConfigureAwait(false)
            : ReadFace();
        cancellationToken.ThrowIfCancellationRequested();
        if (face is not { } faceValue)
            return null;

        string? Resolve()
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _havokWorkerDisposed) != 0, this);
            return AnimationTargetUtility.TryGetPrimaryFaceTargetSkeletonGamePath(familyCode, faceValue, out var path)
                ? path : null;
        }
        return await FrameworkThreadUtility.RunAsync(_framework, Resolve, cancellationToken).ConfigureAwait(false);
    }

    internal Task<T> RunOnHavokWorkerAsync<T>(
        Func<T> work,
        CancellationToken cancellationToken,
        string operationName,
        string profileBucket)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);

        if (Volatile.Read(ref _havokWorkerDisposed) != 0)
            return Task.FromException<T>(new ObjectDisposedException(nameof(PapHavokRuntimeService)));

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _havokWorkerQueue.Enqueue(new HavokWorkerItem<T>(
                work,
                completion,
                cancellationToken,
                operationName,
                profileBucket,
                OperationTimingProfile.Current,
                OperationTimingProfile.GetTimestamp(),
                _logger));

            if (Volatile.Read(ref _havokWorkerDisposed) != 0)
                CancelPendingHavokWork();
        }
        catch (OperationCanceledException ex)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }

        return completion.Task;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _havokWorkerDisposed, 1) != 0)
            return;

        _framework.Update -= HavokWorkerFrameworkUpdate;

#if DEBUG
        if (DebugStripPapFunc?.Target == this)
            DebugStripPapFunc = null;
#endif
        CancelPendingHavokWork();
    }

    private void CancelPendingHavokWork()
    {
        var disposedException = new ObjectDisposedException(nameof(PapHavokRuntimeService));
        while (_havokWorkerQueue.TryDequeue(out var item))
            item.Cancel(disposedException);
    }

    private unsafe PapHavokParseResult ParseHavokBytesOnFrameworkThread(
        PreparedPapHavok havokData,
        string hash,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        List<PapBindingMetadata> bindingMetadata = [];
        var rejectedTrackIndices = 0;
        var nullBindings = 0;
        var missingSkeletonKeys = 0;
        var emptyTransformTracks = 0;
        var unusableTransformTracks = 0;
        var usableBindings = 0;
        var maxTransformBoneIndex = -1;
        var hasCompressedBindings = false;
        var hasAnnotationTracks = false;
        var hasPartitionIndices = false;

        hkResource* resource = null;
        try
        {
            if (!TryLoadPapHavokResourceFromBytes(havokData, out resource, out var loadReason))
                return new PapHavokParseResult(false, null, loadReason);

            if (!TryGetHavokAnimationContainer(resource, out _, out var animContainer, out var containerReason))
                return new PapHavokParseResult(false, null, containerReason);

            if (animContainer->Bindings.Length <= 0)
            {
                return new PapHavokParseResult(
                    true,
                    new PapMetadata([], -1, false, false, false),
                    string.Empty);
            }

            for (var i = 0; i < animContainer->Bindings.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var binding = animContainer->Bindings[i].ptr;
                if (binding == null)
                {
                    nullBindings++;
                    continue;
                }

                var rawSkeletonName = binding->OriginalSkeletonName.String;
                var skeletonKey = PapValidationUtility.CanonicalizeSkeletonKey(rawSkeletonName);
                if (string.IsNullOrEmpty(skeletonKey))
                    missingSkeletonKeys++;

                var boneTransform = binding->TransformTrackToBoneIndices;
                if (boneTransform.Length <= 0)
                {
                    emptyTransformTracks++;
                    continue;
                }

                PapBindingMetadata metadata = BuildBindingMetadata(binding, rawSkeletonName ?? string.Empty,
                    out int rejectedForBinding);
                if (metadata.MaxTransformBoneIndex >= 0)
                    usableBindings++;
                else
                    unusableTransformTracks++;

                maxTransformBoneIndex = Math.Max(maxTransformBoneIndex, metadata.MaxTransformBoneIndex);
                hasCompressedBindings |= metadata.IsCompressed;
                hasAnnotationTracks |= metadata.HasAnnotationTracks;
                hasPartitionIndices |= metadata.HasPartitionIndices;
                bindingMetadata.Add(metadata);

                if (rejectedForBinding <= 0)
                    continue;

                rejectedTrackIndices += rejectedForBinding;
                _logger.LogDebug(
                    "Rejected {count} malformed PAP track indices for hash {hash}, skeleton {skeleton}",
                    rejectedForBinding,
                    hash,
                    skeletonKey);
            }
        }
        finally
        {
            if (resource != null)
                ((hkReferencedObject*)resource)->RemoveReference();
        }

        if (usableBindings <= 0 && bindingMetadata.Count == 0)
        {
            var failureReason = BuildPapParseFailureReason(
                nullBindings,
                missingSkeletonKeys,
                emptyTransformTracks,
                unusableTransformTracks,
                rejectedTrackIndices);
            return new PapHavokParseResult(false, null, failureReason);
        }

        if (rejectedTrackIndices > 0)
        {
            _logger.LogDebug(
                "Rejected {count} malformed PAP track indices while parsing hash {hash}",
                rejectedTrackIndices,
                hash);
        }

        return new PapHavokParseResult(
            true,
            new PapMetadata(bindingMetadata, maxTransformBoneIndex, hasCompressedBindings, hasAnnotationTracks, hasPartitionIndices),
            string.Empty);
    }

    public async Task<PapHavokParseResult> ParseHavokBytesAsync(
        byte[] havokData,
        string hash,
        CancellationToken cancellationToken,
        int maximumBindingIndex = -1)
    {
        (PreparedPapHavok? payload, AnimationRejection? rejection) = await PreparedPapHavok.CreateAsync(havokData, cancellationToken, maximumBindingIndex).ConfigureAwait(false);
        using var prepared = payload;
        if (payload == null)
            return new(false, null, rejection!.Reason);
        return await ParsePreparedHavokAsync(payload, hash, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<PapHavokParseResult> ParsePreparedHavokAsync(
        PreparedPapHavok payload, string hash, CancellationToken cancellationToken)
    {
        PapHavokParseResult result = await RunOnHavokWorkerAsync(
            () => ParseHavokBytesOnFrameworkThread(payload, hash, cancellationToken),
            cancellationToken,
            $"parse PAP HKX {hash}",
            "penumbra.havok.pap_parse").ConfigureAwait(false);
        return result.Metadata == null ? result
            : result with { Metadata = result.Metadata with { RequiresPayloadRepair = payload.RequiresRepair } };
    }

    public async Task<PapValidationResult> ValidatePapAgainstTargetSkeletonsAsync(
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        AnimationValidationMode mode,
        CancellationToken cancellationToken)
    {
        var results = await ValidatePapsAgainstTargetSkeletonsAsync([papMetadata], incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths, targetSkeletonSignature, mode, cancellationToken).ConfigureAwait(false);
        return results[0];
    }

    public Task<IReadOnlyList<PapValidationResult>> ValidatePapsAgainstTargetSkeletonsAsync(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        AnimationValidationMode mode,
        CancellationToken cancellationToken)
    {
        return _framework.IsInFrameworkUpdateThread
            ? Task.Run(ValidateAsync, cancellationToken)
            : ValidateAsync();

        async Task<IReadOnlyList<PapValidationResult>> ValidateAsync()
        {
            var snapshot = await GetTargetSkeletonDefinitionsAsync(papMetadataEntries.Count, incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths, targetSkeletonSignature, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (papMetadataEntries.Count == 0)
                return Array.Empty<PapValidationResult>();
            if (snapshot.Definitions == null)
                return CreateRepeatedResult(new PapValidationResult(false, snapshot.FailureReason), papMetadataEntries.Count);

            using (OperationTimingProfile.MeasureCurrent("penumbra.pap_validate.match"))
                return ValidatePapsAgainstTargetSkeletons(papMetadataEntries, snapshot.Definitions, mode, cancellationToken);
        }
    }

    public Task<IReadOnlyList<PapTargetFitResult>> CheckPapsFitTargetSkeletonsAsync(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        CancellationToken cancellationToken)
    {
        return _framework.IsInFrameworkUpdateThread
            ? Task.Run(ValidateAsync, cancellationToken)
            : ValidateAsync();

        async Task<IReadOnlyList<PapTargetFitResult>> ValidateAsync()
        {
            var snapshot = await GetTargetSkeletonDefinitionsAsync(papMetadataEntries.Count, incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths, targetSkeletonSignature, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (papMetadataEntries.Count == 0)
                return Array.Empty<PapTargetFitResult>();
            if (snapshot.Definitions == null)
                return CreateRepeatedResult(new PapTargetFitResult(false, snapshot.FailureReason), papMetadataEntries.Count);

            using (OperationTimingProfile.MeasureCurrent("penumbra.pap_fit.match"))
                return CheckPapsFitTargetSkeletons(papMetadataEntries, snapshot.Definitions, cancellationToken);
        }
    }

    private static string BuildPapParseFailureReason(
        int nullBindings,
        int missingSkeletonKeys,
        int emptyTransformTracks,
        int unusableTransformTracks,
        int rejectedTrackIndices)
    {
        if (nullBindings > 0
            && missingSkeletonKeys == 0
            && emptyTransformTracks == 0
            && unusableTransformTracks == 0)
        {
            return "PAP animation container only contained null bindings";
        }

        if (missingSkeletonKeys > 0
            && emptyTransformTracks == 0
            && unusableTransformTracks == 0)
        {
            return "PAP bindings had no recognized skeleton keys";
        }

        if (emptyTransformTracks > 0
            && missingSkeletonKeys == 0
            && unusableTransformTracks == 0)
        {
            return "PAP bindings had no transform track indices";
        }

        if (unusableTransformTracks > 0
            && missingSkeletonKeys == 0
            && emptyTransformTracks == 0
            && rejectedTrackIndices > 0)
        {
            return $"PAP bindings only contained malformed transform track indices ({rejectedTrackIndices} rejected)";
        }

        return $"PAP bindings produced no usable bone indices (nullBindings={nullBindings}, missingSkeletonKeys={missingSkeletonKeys}, emptyTransformTracks={emptyTransformTracks}, unusableTransformTracks={unusableTransformTracks}, rejectedTrackIndices={rejectedTrackIndices})";
    }
}
