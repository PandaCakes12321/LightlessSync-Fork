using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary> player fields acknowledged, deferred, or awaiting retry after apply </summary>
    internal readonly record struct PairPlayerApplySettlement(
        PairChangeType AppliedTypes,
        PairChangeType DeferredTypes,
        PairChangeType RetryTypes)
    {
        /// <summary> returns successful effects for redraw without acknowledging blocked fields </summary>
        public static PairChangeType GetAppliedRedrawTypes(PlayerRealizationPlan plan,
            IReadOnlyList<PairIntegrationApplyStepReport> steps)
            => Prepare(plan, steps).AppliedRedrawTypes;

        /// <summary> classifies player fields using the actual redraw outcome </summary>
        public static PairPlayerApplySettlement Classify(PlayerRealizationPlan plan,
            IReadOnlyList<PairIntegrationApplyStepReport> steps, bool redrawSucceeded)
            => Prepare(plan, steps).Complete(redrawSucceeded);

        /// <summary>Collects the integration outcomes once for redraw and final acknowledgement.</summary>
        public static Pending Prepare(PlayerRealizationPlan plan, IReadOnlyList<PairIntegrationApplyStepReport> steps)
        {
            var selectedPlayerTypes = plan.ChangeSet.Player;
            var plannedRedrawTypes = plan.RedrawPlan.GetChangesRequiringRedraw(ObjectKind.Player);
            var appliedTypes = PairChangeType.None;
            var deferredTypes = PairChangeType.None;
            var retryTypes = PairChangeType.None;
            var invalidatedTypes = PairChangeType.None;
            var redrawDependentTypes = PairChangeType.None;

            foreach (var step in steps)
            {
                invalidatedTypes |= step.Result.InvalidatedTypes;
                var playerTypes = step.Types & selectedPlayerTypes;
                switch (step.Result.Disposition)
                {
                    case IntegrationApplyDisposition.Applied:
                        appliedTypes |= step.Types;
                        if (playerTypes != PairChangeType.None && step.RequiresSuccessfulRedraw(plannedRedrawTypes))
                            redrawDependentTypes |= playerTypes;
                        break;
                    case IntegrationApplyDisposition.DeferredOptional:
                        deferredTypes |= playerTypes;
                        break;
                    default:
                        retryTypes |= playerTypes;
                        break;
                }
            }

            // A mod state apply publishes player manipulation together with all object paths.
            var redrawTypes = appliedTypes.Has(PairChangeType.ModdedPaths)
                ? appliedTypes | PairChangeType.Manipulation
                : appliedTypes;
            return new(appliedTypes & selectedPlayerTypes, deferredTypes, retryTypes | invalidatedTypes,
                redrawDependentTypes, redrawTypes & selectedPlayerTypes & ~invalidatedTypes);
        }

        internal readonly record struct Pending(PairChangeType AppliedTypes, PairChangeType DeferredTypes,
            PairChangeType RetryTypes, PairChangeType RedrawDependentTypes, PairChangeType AppliedRedrawTypes)
        {
            public PairPlayerApplySettlement Complete(bool redrawSucceeded)
            {
                var retry = redrawSucceeded ? RetryTypes : RetryTypes | RedrawDependentTypes;
                return new(AppliedTypes & ~(retry | DeferredTypes), DeferredTypes & ~retry, retry);
            }
        }
    }
}
