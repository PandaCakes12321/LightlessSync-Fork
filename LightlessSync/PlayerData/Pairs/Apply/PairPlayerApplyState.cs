using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> acknowledged fields and unsettled live changes used for comparison and redraw planning </summary>
internal readonly record struct PairPlayerAcknowledgedState(
    CharacterSyncPatch Patch, PairChangeType UnsettledTypes);

internal sealed class PairPlayerApplyState(CharacterSyncAlgebra algebra)
{
    internal sealed record OptimizationReplay(CharacterSyncSnapshot Desired, PairOriginalAssetOverrides OriginalAssets,
        PairRedrawDecision Redraw);

    private CharacterSyncPatch _acknowledged = CharacterSyncPatch.Empty;
    private PairChangeType _unsettledTypes;
    private readonly Dictionary<PairChangeType, CharacterSyncSnapshot> _deferredDesiredSnapshots = [];
    private OptimizationReplay? _optimizationReplay;

    public PairChangeType InvalidatedTypes { get; private set; }

    public bool HasState => !_acknowledged.IsEmpty;

    public PairPlayerAcknowledgedState CaptureAcknowledged()
        => new(_acknowledged, _unsettledTypes);

    public bool IsFieldCurrent(CharacterSyncSnapshot appliedSnapshot, PairChangeType type)
        => algebra.IsPlayerFieldCurrent(_acknowledged, appliedSnapshot, type);

    public bool QueueOptimizationReplay(CharacterSyncSnapshot desired, PairOriginalAssetOverrides originalAssets,
        CharacterSyncSnapshot applied, OptimizationReplay request)
    {
        if (!IsCurrent(request, desired, originalAssets)
            || !IsFieldCurrent(applied, PairChangeType.ModdedPaths))
            return false;

        _optimizationReplay = GetOptimizationReplay(desired, originalAssets) is { } pending && pending.Redraw > request.Redraw
            ? request with { Redraw = pending.Redraw }
            : request;
        return true;
    }

    public OptimizationReplay? GetOptimizationReplay(CharacterSyncSnapshot desired, PairOriginalAssetOverrides originalAssets)
    {
        if (_optimizationReplay is { } pending && !IsCurrent(pending, desired, originalAssets))
            _optimizationReplay = null;

        return _optimizationReplay;
    }

    private bool IsCurrent(OptimizationReplay request, CharacterSyncSnapshot desired, PairOriginalAssetOverrides originalAssets)
        => ReferenceEquals(request.OriginalAssets, originalAssets)
            && !algebra.HasPlayerRealizationDifference(request.Desired, desired, PairChangeType.ModdedPaths);

    public void CompleteOptimizationReplay(OptimizationReplay? completed)
    {
        if (ReferenceEquals(_optimizationReplay, completed))
            _optimizationReplay = null;
    }

    public void ClearApplied()
    {
        _acknowledged = CharacterSyncPatch.Empty;
        _unsettledTypes = PairChangeType.None;
        _deferredDesiredSnapshots.Clear();
        _optimizationReplay = null;
    }

    /// <summary> starts tracking external invalidations for the next realization </summary>
    public void BeginAttempt()
    {
        InvalidatedTypes = PairChangeType.None;
    }

    /// <summary> invalidates selected fields before live effects can change them </summary>
    public void BeginApply(PairChangeType types)
    {
        ForgetFields(types);
        _unsettledTypes |= types;
    }

    public PairChangeType Invalidate(PairChangeType types)
    {
        InvalidatedTypes |= types;
        ForgetFields(types);
        return types;
    }

    private void ForgetFields(PairChangeType types)
    {
        _acknowledged = _acknowledged.Remove(_acknowledged.Fields.Where(field => types.Has(field.Type)));
        ForgetDeferred(types);
    }

    public void ApplySuccessfulFields(CharacterSyncSnapshot desired, PairChangeType types)
    {
        types &= ~InvalidatedTypes;
        _acknowledged = _acknowledged.Overlay(algebra.CreatePlayerRealizationPatch(desired, types));
        _unsettledTypes &= ~types;
        ForgetDeferred(types);
    }

    public void Defer(PairChangeType type, CharacterSyncSnapshot desiredSnapshot)
    {
        if (InvalidatedTypes.Has(type))
            return;
        _deferredDesiredSnapshots[type] = desiredSnapshot;
    }

    public void ForgetDeferred(PairChangeType types)
    {
        if (types == PairChangeType.None || _deferredDesiredSnapshots.Count == 0)
            return;

        foreach (var type in types.EnumerateInOrder())
        {
            _deferredDesiredSnapshots.Remove(type);
        }
    }

    public bool ShouldAttempt(PairChangeType type, CharacterSyncSnapshot desiredSnapshot, bool forceReplay = false)
    {
        return forceReplay ||
               !_deferredDesiredSnapshots.TryGetValue(type, out var deferredDesired) ||
               algebra.HasPlayerRealizationDifference(deferredDesired, desiredSnapshot, type);
    }
}
