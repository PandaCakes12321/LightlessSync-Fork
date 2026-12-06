using Dalamud.Plugin;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using Penumbra.String.Classes;
using System.Text;

namespace LightlessSync.Interop.Ipc.Penumbra;

public enum PenumbraCollectionAssignment
{
    /// <summary> leaves assignment untouched during structural cleanup </summary>
    None,
    /// <summary> checks the effective collection and restores assignment only when needed </summary>
    Verify,
    /// <summary> assigns a collection to a newly admitted target </summary>
    Assign,
}

public readonly record struct PenumbraTemporaryCollectionState(
    Guid CollectionId,
    int ObjectIndex,
    PenumbraCollectionAssignment Assignment,
    Dictionary<string, string>? ModPaths,
    string ManipulationData)
{
    public bool UpdateState => ModPaths is not null;
}

internal sealed class PenumbraTemporaryCollectionHandle(Guid collectionId, PenumbraRuntimeSession runtimeSession)
{
    public Guid CollectionId { get; } = collectionId;

    public bool IsCurrent(PenumbraRuntimeLifetime lifetime)
    {
        return lifetime.IsCurrent(runtimeSession);
    }

    public bool BelongsTo(PenumbraRuntimeSession session)
    {
        return ReferenceEquals(runtimeSession, session);
    }

    public bool TryRun(Action operation)
    {
        return runtimeSession.TryRun(operation);
    }

    public PenumbraRuntimeResult<T> Execute<T>(PenumbraRuntimeLifetime lifetime, Func<T> operation)
    {
        return lifetime.Execute(runtimeSession, _ => operation());
    }
}

public readonly record struct PenumbraTemporaryCollectionApplyResult(
    PenumbraApiEc? StateResult, PenumbraApiEc? AssignmentResult)
{
    public bool StateAcknowledged => StateResult == PenumbraApiEc.Success;
    public bool AssignmentAcknowledged => AssignmentResult == PenumbraApiEc.Success;
    public bool CollectionMissing => StateResult == PenumbraApiEc.CollectionMissing ||
                                     AssignmentResult == PenumbraApiEc.CollectionMissing;
    public bool Succeeded => StateAcknowledged && AssignmentAcknowledged;
}

public sealed class PenumbraCollections(
    IpcServiceBase owner,
    IDalamudPluginInterface pluginInterface,
    DalamudUtilService dalamudUtil) : PenumbraBase(owner, dalamudUtil)
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private const int MaxLocalPathCharacters = Utf8GamePath.MaxGamePathLength - 5;
    internal PenumbraCollectionChanges Changes { get; } = new();

    private static readonly TimeSpan TemporaryModApplyWarningThreshold = TimeSpan.FromMilliseconds(16);

    private readonly CreateTemporaryCollection _createNamedTemporaryCollection = new(pluginInterface);
    private readonly AssignTemporaryCollection _assignTemporaryCollection = new(pluginInterface);
    private readonly DeleteTemporaryCollection _removeTemporaryCollection = new(pluginInterface);
    private readonly AddTemporaryMod _addTemporaryMod = new(pluginInterface);
    private readonly GetCollectionForObject _getCollectionForObject = new(pluginInterface);

    public Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid)
    {
        return DalamudUtil.RunOnFrameworkThread(() => CreateTemporaryCollectionOnFrameworkThread(logger, uid));
    }

    internal Guid CreateTemporaryCollectionOnFrameworkThread(ILogger logger, string uid)
    {
        if (!IsAvailable)
        {
            return Guid.Empty;
        }

        var name = $"Lightless_{uid}";
        var createResult = _createNamedTemporaryCollection.Invoke(name, name, out var collectionId);
        logger.LogTrace("Creating Temp Collection {CollectionName}, GUID: {CollectionId}, Result: {Result}", name,
            collectionId, createResult);
        return collectionId;
    }

    internal static bool IsRemovalAcknowledged(PenumbraApiEc? result)
        => result is PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing;

    public async Task<PenumbraApiEc?> RemoveTemporaryCollectionAsync(
        ILogger logger,
        Guid applicationId, Guid collectionId, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return null;
        }

        return await DalamudUtil
            .RunOnFrameworkThread(() => RemoveTemporaryCollectionOnFrameworkThread(logger, applicationId, collectionId),
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal PenumbraApiEc? RemoveTemporaryCollectionOnFrameworkThread(ILogger logger, Guid applicationId, Guid collectionId)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return null;
        }

        logger.LogTrace("[{ApplicationId}] Removing temp collection for {CollectionId}", applicationId, collectionId);
        using var expectedChange = Changes.ExpectOwnChange(collectionId, removal: true);
        var result = _removeTemporaryCollection.Invoke(collectionId);
        logger.LogTrace("[{ApplicationId}] RemoveTemporaryCollection: {Result}", applicationId, result);
        return result;
    }

    internal PenumbraTemporaryCollectionApplyResult ReconcileTemporaryCollectionStateOnFrameworkThread(ILogger logger,
        Guid applicationId, PenumbraTemporaryCollectionState state)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairPenumbraStateApply);
        if (!IsAvailable || state.CollectionId == Guid.Empty)
        {
            return default;
        }

        var stateResult = PenumbraApiEc.Success;
        if (state.ModPaths is { } modPaths)
        {
            using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_state_inner"))
            using (LightlessProfiler.Measure(ProfileZone.PairPenumbraStateUpdate))
            {
                stateResult = ApplyTemporaryState(logger, applicationId, state.CollectionId, modPaths,
                    state.ManipulationData);
            }
        }

        if (stateResult != PenumbraApiEc.Success)
        {
            return new PenumbraTemporaryCollectionApplyResult(stateResult, null);
        }

        if (state.Assignment == PenumbraCollectionAssignment.None)
            return new PenumbraTemporaryCollectionApplyResult(stateResult, PenumbraApiEc.Success);

        if (state.Assignment == PenumbraCollectionAssignment.Verify)
        {
            var current = _getCollectionForObject.Invoke(state.ObjectIndex);
            if (!current.ObjectValid)
                return new PenumbraTemporaryCollectionApplyResult(stateResult, PenumbraApiEc.InvalidArgument);
            if (current.EffectiveCollection.Id == state.CollectionId)
                return new PenumbraTemporaryCollectionApplyResult(stateResult, PenumbraApiEc.Success);
        }

        PenumbraApiEc assignResult;
        using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_assign"))
        using (LightlessProfiler.Measure(ProfileZone.PairPenumbraCollectionAssign))
        {
            using var expectedChange = Changes.ExpectOwnChange(state.CollectionId);
            assignResult = _assignTemporaryCollection.Invoke(state.CollectionId, state.ObjectIndex, true);
        }

        logger.Log(assignResult == PenumbraApiEc.Success ? LogLevel.Trace : LogLevel.Warning,
            "[{ApplicationId}] Assign collection {CollectionId} to {ObjectIndex}: {Result}", applicationId,
            state.CollectionId, state.ObjectIndex, assignResult);
        return new PenumbraTemporaryCollectionApplyResult(stateResult, assignResult);
    }

    public async Task<( bool ObjectValid, bool IndividualSet, Guid CollectionId, string CollectionName )?>
        GetCollectionForObjectAsync(int objectIndex)
    {
        if (!IsAvailable)
        {
            return null;
        }

        return await DalamudUtil.RunOnFrameworkThread(() =>
            {
                var result = _getCollectionForObject.Invoke(objectIndex);
                return (result.ObjectValid, result.IndividualSet, result.EffectiveCollection.Id,
                    result.EffectiveCollection.Name);
            })
            .ConfigureAwait(false);
    }

    internal bool? IsAssignedOnFrameworkThread(Guid collection, int objectIndex)
    {
        if (!IsAvailable)
            return null;
        var current = _getCollectionForObject.Invoke(objectIndex);
        return current.ObjectValid ? current.EffectiveCollection.Id == collection : null;
    }

    internal bool TemporaryModAffectsLocalCaptureOnFrameworkThread(Guid collectionId, Func<int, Guid?> getObjectCollection)
    {
        DalamudUtil.EnsureIsOnFramework();
        return TemporaryModAffectsLocalCaptureOnFrameworkThread(collectionId, GetLocalObjectOnFrameworkThread, getObjectCollection);
    }

    internal bool TemporaryModAffectsLocalCaptureOnFrameworkThread(Guid collectionId,
        Func<ObjectKind, (bool Known, int? ObjectIndex)> getLocalObject, Func<int, Guid?>? getObjectCollection = null)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
            return true;

        foreach (var objectKind in PairTrackedObjectKinds.All)
        {
            var (known, objectIndex) = getLocalObject(objectKind);
            if (!known || objectKind == ObjectKind.Player && objectIndex is null)
                return true;
            if (objectIndex is not { } index)
                continue;

            var current = _getCollectionForObject.Invoke(index);
            if (!current.ObjectValid)
                return true;

            var effectiveCollection = current.IndividualSet
                ? getObjectCollection?.Invoke(index)
                : current.EffectiveCollection.Id;
            if (effectiveCollection is null || effectiveCollection == collectionId)
                return true;
        }

        return false;
    }

    private (bool Known, int? ObjectIndex) GetLocalObjectOnFrameworkThread(ObjectKind objectKind)
    {
        var player = DalamudUtil.GetPlayerPtr();
        if (player == nint.Zero)
            return (false, null);

        var address = objectKind switch
        {
            ObjectKind.Player => player,
            ObjectKind.MinionOrMount => DalamudUtil.GetMinionOrMountPtr(player),
            ObjectKind.Pet => DalamudUtil.GetPetPtr(player),
            ObjectKind.Companion => DalamudUtil.GetCompanionPtr(player),
            ObjectKind.FashionAccessory => DalamudUtil.GetFashionAccessoryPtr(player),
            _ => nint.Zero,
        };
        if (address == nint.Zero)
            return (true, null);

        var actor = DalamudUtil.CreateGameObject(address);
        return actor is not null ? (true, actor.ObjectIndex) : (false, null);
    }

    private PenumbraApiEc ApplyTemporaryState(
        ILogger logger,
        Guid applicationId,
        Guid collectionId, Dictionary<string, string> modPaths, string manipulationData)
    {
        foreach (KeyValuePair<string, string> mapping in modPaths)
        {
            ReadOnlySpan<char> path = mapping.Value.AsSpan().Trim();
            if (!Path.IsPathRooted(path) || IsSupportedLocalResourcePath(path))
                continue;

            logger.LogWarning("[{ApplicationId}] Rejected unsupported local resource path ({PathLength} characters).",
                applicationId, path.Length);
            return PenumbraApiEc.InvalidGamePath;
        }

        var stopwatch = OperationTimingProfile.StartStopwatch();
        var result = _addTemporaryMod.Invoke("LightlessChara", collectionId, modPaths, manipulationData, 0);

        var logLevel = result != PenumbraApiEc.Success || stopwatch.Elapsed >= TemporaryModApplyWarningThreshold
            ? LogLevel.Warning
            : LogLevel.Trace;
        logger.Log(
            logLevel,
            "[{ApplicationId}] Setting temp state for {CollectionId} took {ElapsedMs:0.###}ms for {PathCount} paths, Result: {Result}",
            applicationId,
            collectionId,
            stopwatch.Elapsed.TotalMilliseconds, modPaths.Count, result);
        return result;
    }

    internal static bool IsSupportedLocalResourcePath(ReadOnlySpan<char> path)
    {
        if (path.IsEmpty || path.Length > MaxLocalPathCharacters || path.Contains('\0'))
            return false;

        try
        {
            return StrictUtf8.GetByteCount(path) <= Utf8GamePath.MaxGamePathLength;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

}
