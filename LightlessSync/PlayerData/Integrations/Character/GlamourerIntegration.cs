using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services.Mediator;

namespace LightlessSync.PlayerData.Integrations;

internal sealed class GlamourerIntegration(IGlamourerCharacterIpc ipc)
    : SingleFieldCharacterIntegration(FieldDefinition),
        IFrameworkCharacterApplyStep,
        IPluginStateCleanup
{
    private readonly ObjectStringCaptureSlot _captureSlot =
        new(FieldDefinition, ipc.CaptureCustomizationAsync, true);

    internal static readonly ObjectStringCharacterFieldDefinition FieldDefinition = new(PairChangeType.Glamourer, 750,
        static data => data.GlamourerData);

    public override string DisplayName => "Glamourer";

    public override LocalCaptureSlot CaptureSlot => _captureSlot;

    public override bool IsRequiredForFullCapture => true;

    public IpcConnectionState IpcState => ipc.State;

    bool IFrameworkCharacterApplyEndpoint.IsRequired => true;

    public override void Subscribe(LocalChangeSubscriptionContext context)
    {
        context.On<GlamourerChangedMessage>(message => _captureSlot.InvalidateAddress(message.Address));
    }

    public IntegrationApplyResult ApplyOnFrameworkThread(AdmittedPairApplyContext context)
    {
        var desired = context.DesiredValue;
        var receipts = context.EffectReceipts;
        receipts.TryGet<GlamourerEffectReceipt>(context.Target.Lease, out var previous);
        switch (ipc.ReconcileOnFrameworkThread(context.Target.ObjectIndex, desired, context.ApplicationId))
        {
            case GlamourerReconcileResult.LockedByOtherPlugin:
                // Another sync plugin already owns this character's look. Retrying only redraws the
                // character every few seconds without ever succeeding, so settle the field and leave it.
                return IntegrationApplyResult.DeferredOptional("Glamourer state is locked by another plugin");
            case GlamourerReconcileResult.Failed:
                return IntegrationApplyResult.IpcCallFailed("Glamourer rejected the customization apply IPC");
        }

        if (string.IsNullOrEmpty(desired))
        {
            if (previous is null)
            {
                return IntegrationApplyResult.Applied();
            }

            return receipts.Remove(context.Target.Lease, previous)
                ? IntegrationApplyResult.Applied(IntegrationRedrawIntent.SoftReapply)
                : IntegrationApplyResult.Retry("Glamourer receipt changed during explicit clear");
        }

        receipts.Set(context.Target.Lease,
            new GlamourerEffectReceipt(context.Target.ObjectIndex, context.TargetDisplayName));
        return IntegrationApplyResult.Applied(IntegrationRedrawIntent.SoftReapply);
    }

    public async ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        var journal = context.EffectReceipts;
        var preparation = context.PrepareHandleCleanup<GlamourerEffectReceipt>(DisplayName, ipc.State, out var selected);
        if (preparation is { } completed)
        {
            return completed;
        }

        var completedAny = false;
        var retryRequired = false;
        var restoredLivePlayerEffect = false;
        foreach (var (lease, applied) in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.MatchesTargetLease(lease))
            {
                var revertedByIndex = false;
                var indexReceiptRemoved = false;
                var executed = await context.ExecuteOnValidatedTargetAsync(_ =>
                    {
                        revertedByIndex = ipc.TryRevertByObjectIndexOnFrameworkThread(
                            applied.ObjectIndex, context.ApplicationId);
                        if (revertedByIndex)
                        {
                            indexReceiptRemoved = journal.Remove(lease, applied);
                        }
                    }, cancellationToken)
                    .ConfigureAwait(false);
                if (executed)
                {
                    if (!revertedByIndex)
                    {
                        retryRequired = true;
                        continue;
                    }

                    completedAny = true;
                    restoredLivePlayerEffect |= lease.TargetKind == ObjectKind.Player;
                    retryRequired |= !indexReceiptRemoved;
                    continue;
                }
            }

            // A name does not identify a specific owned object. If that object has been
            // replaced, cleanup cannot safely call Glamourer, so discard the receipt.
            if (lease.TargetKind != ObjectKind.Player)
            {
                retryRequired |= !journal.Remove(lease, applied);
                continue;
            }

            if (string.IsNullOrWhiteSpace(applied.TargetDisplayName))
            {
                if (!context.ReleasesStructuralSources)
                {
                    retryRequired = true;
                }
                else
                {
                    retryRequired |= !journal.Remove(lease, applied);
                }

                continue;
            }

            var (effectCompleted, receiptRemoved) = await journal.RetireAfterAsync(lease, applied,
                    receipt => ipc.TryRevertByNameAsync(receipt.TargetDisplayName!, context.ApplicationId),
                    cancellationToken)
                .ConfigureAwait(false);
            completedAny |= effectCompleted;
            retryRequired |= !effectCompleted || !receiptRemoved;
        }

        if (retryRequired)
        {
            return PairCleanupStepResult.Retry("Glamourer could not restore every selected target",
                restoredLivePlayerEffect);
        }

        return completedAny ? PairCleanupStepResult.Completed(restoredLivePlayerEffect) : PairCleanupStepResult.NoOp();
    }
}
