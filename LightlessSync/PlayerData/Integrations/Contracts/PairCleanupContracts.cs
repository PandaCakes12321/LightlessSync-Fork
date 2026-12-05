using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services.ActorTracking;

namespace LightlessSync.PlayerData.Integrations;

internal enum PairCleanupMode
{
    RevertAndRetainStructuralSources = 0,
    RevertAndReleaseStructuralSources = 1
}

internal enum PairCleanupScope
{
    Target = 0,
    Handler = 1
}

internal readonly record struct PairCleanupStepResult(
    bool IsSuccessful,
    bool EffectCompleted,
    bool RequiresRedrawBarrier,
    string? Reason)
{
    public static PairCleanupStepResult Completed(bool requiresRedrawBarrier = false)
    {
        return new PairCleanupStepResult(true, true, requiresRedrawBarrier, null);
    }

    public static PairCleanupStepResult NoOp(bool requiresRedrawBarrier = false)
    {
        return new PairCleanupStepResult(true, false, requiresRedrawBarrier, null);
    }

    public static PairCleanupStepResult Retry(string reason, bool requiresRedrawBarrier = false)
    {
        return new PairCleanupStepResult(false, false, requiresRedrawBarrier, reason);
    }
}

internal readonly record struct PairStructuralQuiesceResult(PairCleanupStepResult Step, bool ReleaseRequired)
{
    public static PairStructuralQuiesceResult Completed(bool requiresRedrawBarrier = false)
    {
        return new PairStructuralQuiesceResult(PairCleanupStepResult.Completed(requiresRedrawBarrier), true);
    }

    public static PairStructuralQuiesceResult NoOp(bool releaseRequired = false, bool requiresRedrawBarrier = false)
    {
        return new PairStructuralQuiesceResult(PairCleanupStepResult.NoOp(requiresRedrawBarrier), releaseRequired);
    }

    public static PairStructuralQuiesceResult Retry(string reason)
    {
        return new PairStructuralQuiesceResult(PairCleanupStepResult.Retry(reason), false);
    }
}

internal interface IStructuralSourceCleanup
{
    ValueTask<PairStructuralQuiesceResult> QuiesceAsync(PairCleanupContext context, CancellationToken cancellationToken);

    ValueTask<PairCleanupStepResult> FinalizeReleaseAsync(PairCleanupContext context,
        CancellationToken cancellationToken);
}

internal interface IPluginStateCleanup
{
    string DisplayName { get; }

    ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context, CancellationToken cancellationToken);
}

internal enum UnavailableCurrentTargetCleanupPolicy
{
    RetainReceipt = 0,
    DropAuthoritativeAbsence = 1,
    DropAnyUnavailableState = 2
}

/// <summary>
/// Inputs shared by one cleanup run. Integrations that use an object address can
/// call <see cref="RevalidateTargetAsync"/> immediately before IPC to confirm that
/// the target has not been replaced.
/// </summary>
internal sealed class PairCleanupContext(
    Guid applicationId,
    string reason,
    PairCleanupMode mode,
    PairTarget? target,
    IPairTargetEffectAdmission effectAdmission,
    PairIntegrationEffectReceipts effectReceipts,
    PairCleanupScope scope = PairCleanupScope.Target,
    PairPenumbraSession? penumbraSession = null)
{
    public Guid ApplicationId { get; } = applicationId;
    public string Reason { get; } = reason;
    public PairCleanupMode Mode { get; } = mode;

    /// <summary>
    /// Target cleanup restores effects for one game object. Handler cleanup
    /// restores every receipt held by the pair handler.
    /// </summary>
    public PairCleanupScope Scope { get; } = scope;

    public PairIntegrationEffectReceipts EffectReceipts { get; } = effectReceipts;
    public PairPenumbraSession? PenumbraSession { get; } = penumbraSession;
    public PairTarget? Target { get; } = target;
    internal PairCleanupRedrawWork? RedrawWork { get; init; }
    internal bool HasPendingOwnedRedraws => RedrawWork is { PendingOwned.Count: > 0 };

    public bool ReleasesStructuralSources =>
        Mode == PairCleanupMode.RevertAndReleaseStructuralSources;

    public bool CoversHandlerLifetime => Scope == PairCleanupScope.Handler;

    public bool MatchesTargetLease(PairTargetIncarnationLease lease)
    {
        return Target is { } cleanupTarget && cleanupTarget.Lease == lease;
    }

    public ValueTask<bool> RevalidateTargetAsync(CancellationToken cancellationToken)
    {
        return ExecuteOnValidatedTargetAsync(static _ => { }, cancellationToken);
    }

    /// <summary>
    /// Validates the target and runs synchronous IPC in the same framework
    /// callback, so the object cannot be replaced between those operations.
    /// </summary>
    public async ValueTask<bool> ExecuteOnValidatedTargetAsync(Action<PairTarget> action,
        CancellationToken cancellationToken)
    {
        if (Target is not { IsValid: true } cleanupTarget)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await effectAdmission.ExecuteCleanupTargetAsync(cleanupTarget, action, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Restores one plugin effect identified by object address or index. It finds
    /// the receipt, checks the plugin and target, runs IPC on the framework thread,
    /// and removes that receipt after a successful restore.
    /// </summary>
    public async ValueTask<PairCleanupStepResult> RestoreCurrentTargetEffectAsync<TReceipt>(string integrationName,
        Func<IpcConnectionState> getConnectionState,
        Func<PairTarget, TReceipt, PairCleanupStepResult> restoreOnFrameworkThread, CancellationToken cancellationToken,
        Func<TReceipt, bool>? receiptRequiresPluginCleanup = null,
        UnavailableCurrentTargetCleanupPolicy unavailablePolicy =
            UnavailableCurrentTargetCleanupPolicy.DropAuthoritativeAbsence) where TReceipt : class
    {
        if (Target is not { } cleanupTarget || !EffectReceipts.TryGet<TReceipt>(cleanupTarget.Lease, out var receipt))
        {
            return PairCleanupStepResult.NoOp();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (receiptRequiresPluginCleanup is not null && !receiptRequiresPluginCleanup(receipt))
        {
            return EffectReceipts.Remove(cleanupTarget.Lease, receipt)
                ? PairCleanupStepResult.NoOp()
                : PairCleanupStepResult.Retry($"{integrationName} receipt changed during local cleanup");
        }

        var connectionState = getConnectionState();
        if (connectionState != IpcConnectionState.Available)
        {
            return ResolveUnavailableCurrentTargetCleanup(integrationName, connectionState, cleanupTarget.Lease, receipt,
                unavailablePolicy);
        }

        var mutation = default(PairCleanupStepResult);
        var receiptRemoved = false;
        var admittedConnectionState = connectionState;
        var executed = await ExecuteOnValidatedTargetAsync(admittedTarget =>
            {
                admittedConnectionState = getConnectionState();
                if (admittedConnectionState != IpcConnectionState.Available)
                {
                    return;
                }

                mutation = restoreOnFrameworkThread(admittedTarget, receipt);
                if (mutation.IsSuccessful)
                {
                    receiptRemoved = EffectReceipts.Remove(admittedTarget.Lease, receipt);
                }
            }, cancellationToken)
            .ConfigureAwait(false);
        if (!executed)
        {
            return PairCleanupStepResult.Retry($"{integrationName} cleanup target is no longer current");
        }

        if (admittedConnectionState != IpcConnectionState.Available)
        {
            return ResolveUnavailableCurrentTargetCleanup(integrationName, admittedConnectionState, cleanupTarget.Lease,
                receipt, unavailablePolicy);
        }

        if (!mutation.IsSuccessful)
        {
            return mutation;
        }

        if (!receiptRemoved)
        {
            return PairCleanupStepResult.Retry($"{integrationName} receipt changed during cleanup");
        }

        return mutation;
    }

    /// <summary>
    /// Selects receipts that use a plugin handle and handles an empty set or an
    /// unavailable plugin. A null result tells the caller to process
    /// <paramref name="selected"/>.
    /// </summary>
    public PairCleanupStepResult? PrepareHandleCleanup<TReceipt>(string integrationName,
        IpcConnectionState connectionState,
        out IReadOnlyList<(PairTargetIncarnationLease Lease, TReceipt Receipt)> selected) where TReceipt : class
    {
        selected = CoversHandlerLifetime
            ? EffectReceipts.Snapshot<TReceipt>()
            :
            Target is { } cleanupTarget && EffectReceipts.TryGet<TReceipt>(cleanupTarget.Lease, out var receipt)
                ?
                [(cleanupTarget.Lease, receipt)]
                : [];
        if (selected.Count == 0)
        {
            return PairCleanupStepResult.NoOp();
        }

        if (connectionState == IpcConnectionState.Available)
        {
            return null;
        }

        if (connectionState is not (IpcConnectionState.MissingPlugin or IpcConnectionState.PluginDisabled))
        {
            return PairCleanupStepResult.Retry($"{integrationName} is not ready for cleanup ({connectionState})");
        }

        var allRemoved = true;
        foreach (var (lease, selectedReceipt) in selected)
        {
            allRemoved &= EffectReceipts.Remove(lease, selectedReceipt);
        }

        return allRemoved
            ? PairCleanupStepResult.NoOp()
            : PairCleanupStepResult.Retry($"{integrationName} receipts changed while dropping unavailable plugin state");
    }

    private PairCleanupStepResult ResolveUnavailableCurrentTargetCleanup<TReceipt>(string integrationName,
        IpcConnectionState connectionState, PairTargetIncarnationLease lease, TReceipt receipt,
        UnavailableCurrentTargetCleanupPolicy unavailablePolicy) where TReceipt : class
    {
        var canDropReceipt = unavailablePolicy switch
        {
            UnavailableCurrentTargetCleanupPolicy.DropAnyUnavailableState => true,
            UnavailableCurrentTargetCleanupPolicy.DropAuthoritativeAbsence => connectionState is IpcConnectionState
                    .MissingPlugin
                or IpcConnectionState.PluginDisabled,
            _ => false
        };
        if (!canDropReceipt)
        {
            return PairCleanupStepResult.Retry($"{integrationName} is not ready for cleanup ({connectionState})");
        }

        return EffectReceipts.Remove(lease, receipt)
            ? PairCleanupStepResult.NoOp()
            : PairCleanupStepResult.Retry($"{integrationName} receipt changed while dropping unavailable plugin state");
    }

    internal async ValueTask<PairCleanupStepResult> RunRedrawBarrierAsync(CancellationToken cancellationToken)
    {
        if (!HasPendingOwnedRedraws
            && !await RevalidateTargetAsync(cancellationToken).ConfigureAwait(false))
        {
            // If this object has been replaced, there is nothing left to redraw.
            // Keeping its disabled Penumbra source would only leak it.
            return PairCleanupStepResult.NoOp();
        }

        return await effectAdmission.RunCleanupRedrawBarrierAsync(this, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class PairCleanupRedrawWork(Func<PairTarget, IEnumerable<ActorObjectService.ActorDescriptor>> capture)
{
    internal List<ActorObjectService.ActorDescriptor> PendingOwned { get; } = [];
    internal bool PlayerSettled { get; set; }

    internal void CaptureOwned(PairTarget target)
    {
        foreach (var actor in capture(target))
        {
            if (actor.Lifetime is { } lifetime && !PendingOwned.Exists(candidate => ReferenceEquals(candidate.Lifetime, lifetime)))
                PendingOwned.Add(actor);
        }
    }
}

internal sealed record PairCleanupReport(
    IReadOnlyList<(string Step, string Reason)> IncompleteSteps,
    bool AnyEffectCompleted)
{
    public bool RequiresRetry => IncompleteSteps.Count != 0;
}
