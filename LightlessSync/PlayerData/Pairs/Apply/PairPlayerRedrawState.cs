using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Tracks pending and completed player redraws across apply attempts.</summary>
internal sealed class PairPlayerRedrawState
{
    private enum ScopePhase { Idle, Collecting, Prepared }

    private readonly List<PlannedRedraw> _plannedRedraws = [];

    private ScopePhase _phase;
    private long _nextApplyVersion;
    private long? _consumedNextApplyVersion;
    private PairRedrawDecision _nextApply;
    private PairRedrawDecision _nextGlamourer;
    private PairRedrawDecision _queued;
    private PairRedrawDecision _queuedPendingGlamourer;
    private PairRedrawDecision _queuedNextGlamourer;
    private PairRedrawDecision _nextGlamourerAfterCommit;

    public void BeginScope()
    {
        if (_phase != ScopePhase.Idle)
        {
            throw new InvalidOperationException("A redraw scope is already active.");
        }

        ClearScope();
        _phase = ScopePhase.Collecting;
    }

    public void Reset()
    {
        _nextApply = PairRedrawDecision.None;
        _nextGlamourer = PairRedrawDecision.None;
        _nextApplyVersion = 0;
        ClearScope();
    }

    public void QueueNextApply(PairRedrawDecision decision)
    {
        if (decision == PairRedrawDecision.None)
        {
            return;
        }

        _nextApply = Max(_nextApply, decision);
        _nextApplyVersion++;
    }

    public PairRedrawDecision QueuePending(PairChangeType changes)
    {
        if (changes == PairChangeType.None)
        {
            return PairRedrawDecision.None;
        }

        if (_nextApply != PairRedrawDecision.None)
            _consumedNextApplyVersion = _nextApplyVersion;

        _queued = Max(_queued, _nextApply);
        if (!changes.Has(PairChangeType.Glamourer))
            return _nextApply;

        _queuedPendingGlamourer = _nextGlamourer;
        return Max(_nextApply, _queuedPendingGlamourer);
    }

    public void QueuePlannedRedraw(PairRedrawDecision decision, PairChangeType causes)
    {
        if (decision == PairRedrawDecision.None || causes == PairChangeType.None)
        {
            return;
        }

        _plannedRedraws.Add(new PlannedRedraw(decision, causes));
    }

    public void QueueModChange(PairRedrawDecision decision, PairChangeType changes)
    {
        _queued = Max(_queued, decision);
        if (decision == PairRedrawDecision.None || changes.Has(PairChangeType.Glamourer) || !HasPenumbraChanges(changes))
        {
            return;
        }

        _queuedNextGlamourer = Max(_queuedNextGlamourer, decision);
    }

    public bool TryPrepareCompletion(bool succeeded, PairChangeType appliedTypes, out PairRedrawDecision decision)
    {
        decision = PairRedrawDecision.None;
        if (_phase != ScopePhase.Collecting)
        {
            return false;
        }

        if (!succeeded)
        {
            ClearScope();
            return true;
        }

        _phase = ScopePhase.Prepared;
        var appliedGlamourer = appliedTypes.Has(PairChangeType.Glamourer);
        decision = appliedGlamourer ? Max(_queued, _queuedPendingGlamourer) : _queued;
        var nextGlamourer = _nextGlamourer;
        if (!appliedGlamourer)
            nextGlamourer = Max(nextGlamourer, _queuedNextGlamourer);
        else if (_queuedPendingGlamourer != PairRedrawDecision.None)
            nextGlamourer = PairRedrawDecision.None;

        foreach (var redraw in _plannedRedraws)
        {
            if ((redraw.Causes & appliedTypes) == PairChangeType.None)
                continue;

            decision = Max(decision, redraw.Decision);
            if (!appliedGlamourer && HasPenumbraChanges(redraw.Causes))
                nextGlamourer = Max(nextGlamourer, redraw.Decision);
        }

        _nextGlamourerAfterCommit = nextGlamourer;
        return true;
    }

    public void CommitCompletion()
    {
        if (_phase != ScopePhase.Prepared)
        {
            return;
        }

        if (_consumedNextApplyVersion == _nextApplyVersion)
            _nextApply = PairRedrawDecision.None;

        _nextGlamourer = _nextGlamourerAfterCommit;
        ClearScope();
    }

    public void AbortCompletion()
    {
        ClearScope();
    }

    private void ClearScope()
    {
        _plannedRedraws.Clear();
        _phase = ScopePhase.Idle;
        _queued = PairRedrawDecision.None;
        _queuedPendingGlamourer = PairRedrawDecision.None;
        _queuedNextGlamourer = PairRedrawDecision.None;
        _nextGlamourerAfterCommit = PairRedrawDecision.None;
        _consumedNextApplyVersion = null;
    }

    private static bool HasPenumbraChanges(PairChangeType changes)
        => changes.Has(PairChangeType.ModdedPaths | PairChangeType.Manipulation);

    private static PairRedrawDecision Max(PairRedrawDecision left, PairRedrawDecision right)
    {
        return left >= right ? left : right;
    }

    private readonly record struct PlannedRedraw(PairRedrawDecision Decision, PairChangeType Causes);
}
