using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Result of applying one integration. A missing or disabled optional plugin
/// is skipped; other failures cause the realization to retry.
/// </summary>
internal enum IntegrationApplyDisposition
{
    Applied,
    DeferredOptional,
    RetryRealization
}

internal enum IntegrationRedrawIntent
{
    None = 0,
    SoftReapply = 1,
    HardRedraw = 2
}

internal readonly record struct IntegrationApplyResult(
    IntegrationApplyDisposition Disposition,
    IntegrationRedrawIntent RedrawIntent,
    string? Reason,
    IpcConnectionState? UnavailableState = null,
    bool RecheckIpcState = false)
{
    public bool RequiresRetry => Disposition == IntegrationApplyDisposition.RetryRealization;
    public bool AllowsCharacterCommit => !RequiresRetry;

    public PairChangeType InvalidatedTypes { get; init; }

    public static IntegrationApplyResult Applied(IntegrationRedrawIntent redrawIntent = IntegrationRedrawIntent.None)
    {
        return new IntegrationApplyResult(IntegrationApplyDisposition.Applied, redrawIntent, null);
    }

    public static IntegrationApplyResult DeferredOptional(string reason)
    {
        return new IntegrationApplyResult(IntegrationApplyDisposition.DeferredOptional, IntegrationRedrawIntent.None,
            reason);
    }

    public static IntegrationApplyResult Retry(string reason,
        IntegrationRedrawIntent redrawIntent = IntegrationRedrawIntent.None)
    {
        return new IntegrationApplyResult(IntegrationApplyDisposition.RetryRealization, redrawIntent, reason);
    }

    public static IntegrationApplyResult IpcCallFailed(string reason,
        IntegrationRedrawIntent redrawIntent = IntegrationRedrawIntent.None)
    {
        return new IntegrationApplyResult(IntegrationApplyDisposition.RetryRealization, redrawIntent, reason,
            RecheckIpcState: true);
    }

    public static IntegrationApplyResult Unavailable(IpcConnectionState state, string reason)
    {
        return new IntegrationApplyResult(IntegrationApplyDisposition.RetryRealization, IntegrationRedrawIntent.None,
            reason, state);
    }
}

internal readonly record struct PairTarget(
    ObjectKind ObjectKind,
    nint Address,
    int ObjectIndex,
    string Identity,
    PairTargetIncarnationLease Lease)
{
    public bool IsValid =>
        Address != nint.Zero &&
        ObjectIndex is >= ushort.MinValue and <= ushort.MaxValue &&
        !string.IsNullOrWhiteSpace(Identity) &&
        Lease.IsValid &&
        Lease.TargetKind == ObjectKind;
}

/// <summary>
/// Reports whether the callback ran and whether it returned true.
/// </summary>
internal readonly record struct PairTargetEffectExecution(bool TargetAdmitted, bool ActionSucceeded)
{
    public bool Completed => TargetAdmitted && ActionSucceeded;
}

/// <summary>
/// Inputs shared by the framework integration and Penumbra stages of one
/// apply. Integration callbacks receive <see cref="AdmittedPairApplyContext"/>
/// instead.
/// </summary>
internal sealed class PairApplyTargetContext(
    Guid applicationId,
    CharacterSyncSnapshot desiredSnapshot,
    PairChangeType selectedTypes,
    PairTarget target,
    CancellationToken cancellationToken,
    IPairTargetEffectAdmission effectAdmission,
    PairIntegrationEffectReceipts effectReceipts,
    string? targetDisplayName = null,
    PairPenumbraSession? penumbraSession = null)
{
    private readonly IPairTargetEffectAdmission _effectAdmission = effectAdmission;

    public Guid ApplicationId { get; } = applicationId;
    public CharacterSyncSnapshot DesiredSnapshot { get; } = desiredSnapshot;
    public PairChangeType SelectedTypes { get; } = selectedTypes;
    public PairTarget Target { get; } = target;

    /// <summary>
    /// Name captured when the apply began. Used only by integrations whose
    /// cleanup API accepts a name instead of an object address; it does not
    /// identify the target.
    /// </summary>
    public string? TargetDisplayName { get; } = string.IsNullOrWhiteSpace(targetDisplayName) ? null : targetDisplayName;

    public PairIntegrationEffectReceipts EffectReceipts { get; } = effectReceipts;
    public PairPenumbraSession? PenumbraSession { get; } = penumbraSession;
    public CancellationToken CancellationToken { get; } = cancellationToken;

    /// <summary> Validates captured local file preferences immediately before Penumbra changes the mod paths. </summary>
    public Func<bool>? CanWriteModPaths { get; init; }

    public bool IsHandlerLifetimeCurrent()
    {
        return _effectAdmission.IsHandlerLifetimeCurrent(new PairHandlerRealizationLease(Target.Lease.SessionId));
    }

    public bool ExecuteOnValidatedTarget(Func<PairTarget, bool> action, out bool actionSucceeded)
    {
        return ExecuteOnValidatedTarget(action, CancellationToken, out actionSucceeded);
    }

    /// <summary>
    /// Runs the action only if the target can still be modified, then reports
    /// whether it ran and whether it returned true.
    /// </summary>
    public PairTargetEffectExecution ExecuteOnValidatedTarget(Func<PairTarget, bool> action)
    {
        var executed = ExecuteOnValidatedTarget(action, out var actionSucceeded);
        return new PairTargetEffectExecution(executed, actionSucceeded);
    }

    /// <summary>
    /// Same operation with a caller-supplied cancellation token. Used by work
    /// that can continue after the main apply method returns.
    /// </summary>
    internal bool ExecuteOnValidatedTarget(Func<PairTarget, bool> action, CancellationToken cancellationToken,
        out bool actionSucceeded)
    {
        actionSucceeded = false;
        if (!IsHandlerLifetimeCurrent())
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var executed = _effectAdmission.ExecuteApplyTargetOnFrameworkThread(
            Target, action, cancellationToken, out actionSucceeded);
        return executed && IsHandlerLifetimeCurrent();
    }
}

/// <summary>
/// Inputs for one synchronous integration call. The runner checks IPC
/// availability and prevents the target from being replaced while the call
/// runs. Integrations must finish their IPC call and update any effect receipt
/// before returning.
/// </summary>
internal sealed record AdmittedPairApplyContext(
    Guid ApplicationId,
    string DesiredValue,
    PairTarget Target,
    string? TargetDisplayName,
    PairIntegrationEffectReceipts EffectReceipts);

/// <summary>
/// Information used to select an integration field, check its IPC state, and
/// decide whether the integration is required.
/// </summary>
internal interface IFrameworkCharacterApplyEndpoint
{
    CharacterFieldDefinition Field { get; }

    string DisplayName { get; }

    IpcConnectionState IpcState { get; }

    bool IsRequired => false;
}

/// <summary>
/// An integration applied directly on the framework thread.
/// <see cref="PairIntegrationApplyRunner"/> selects it, checks cancellation
/// and IPC availability, reads the desired value, and validates the target.
/// </summary>
internal interface IFrameworkCharacterApplyStep : IFrameworkCharacterApplyEndpoint
{
    IntegrationApplyResult ApplyOnFrameworkThread(AdmittedPairApplyContext context);
}

internal sealed record PairIntegrationApplyStepReport(PairChangeType Types, IntegrationApplyResult Result)
{
    public bool RequiresSuccessfulRedraw(PairChangeType plannedRedrawTypes)
    {
        return Result.RedrawIntent != IntegrationRedrawIntent.None ||
               (Types & plannedRedrawTypes) != PairChangeType.None;
    }
}

internal sealed record PairIntegrationApplyReport(IReadOnlyList<PairIntegrationApplyStepReport> Steps)
{
    public static PairIntegrationApplyReport Empty { get; } = new([]);

    public bool AllowsCharacterCommit => Steps.All(static step => step.Result.AllowsCharacterCommit);

    public PairChangeType GetSettledTypes(bool softReapplySucceeded, bool hardRedrawSucceeded)
    {
        return Steps.Where(step => step.Result.Disposition == IntegrationApplyDisposition.DeferredOptional ||
                                   (step.Result.Disposition == IntegrationApplyDisposition.Applied &&
                                    (step.Result.RedrawIntent != IntegrationRedrawIntent.SoftReapply ||
                                     softReapplySucceeded) &&
                                    (step.Result.RedrawIntent != IntegrationRedrawIntent.HardRedraw ||
                                     hardRedrawSucceeded)))
            .Aggregate(PairChangeType.None, static (types, step) => types | step.Types);
    }
}
