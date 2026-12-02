using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Runs non-Penumbra integration steps on the framework thread. The caller
/// invokes each group before or after Penumbra manipulation; Pulsar runs last
/// for the player.
/// </summary>
internal sealed class PairIntegrationApplyRunner
{
    private readonly IFrameworkCharacterApplyStep[] _beforePenumbraManipulation;
    private readonly IFrameworkCharacterApplyStep[] _afterPenumbraManipulation;
    private readonly IFrameworkCharacterApplyStep[] _all;
    private readonly PulsarIntegration _pulsar;
    private readonly PairChangeType _beforePenumbraManipulationTypes;
    private readonly PairChangeType _afterPenumbraManipulationTypes;

    public PairIntegrationApplyRunner(IntegrationRegistry registry) : this(
        registry.BeforePenumbraManipulation, registry.AfterPenumbraManipulation, registry.Pulsar)
    {
    }

    internal PairIntegrationApplyRunner(IEnumerable<IFrameworkCharacterApplyStep> beforePenumbraManipulation,
        IEnumerable<IFrameworkCharacterApplyStep> afterPenumbraManipulation, PulsarIntegration pulsar)
    {
        _beforePenumbraManipulation = [.. beforePenumbraManipulation];
        _afterPenumbraManipulation = [.. afterPenumbraManipulation];
        _all = [.. _beforePenumbraManipulation, .. _afterPenumbraManipulation];
        _pulsar = pulsar;
        _beforePenumbraManipulationTypes = GetTypes(_beforePenumbraManipulation);
        _afterPenumbraManipulationTypes = GetTypes(_afterPenumbraManipulation);
    }

    public bool HasBeforePenumbraManipulationWork(PairChangeType selectedTypes)
    {
        return (selectedTypes & _beforePenumbraManipulationTypes) != PairChangeType.None;
    }

    private bool HasAfterPenumbraManipulationWork(PairChangeType selectedTypes)
    {
        return (selectedTypes & _afterPenumbraManipulationTypes) != PairChangeType.None;
    }

    public bool HasPlayerAfterPenumbraManipulationWork(PairChangeType selectedTypes)
    {
        return HasAfterPenumbraManipulationWork(selectedTypes) ||
               (selectedTypes & PairChangeType.Pulsar) != PairChangeType.None;
    }

    public PairIntegrationApplyReport ExecuteBeforePenumbraManipulationOnFrameworkThread(PairApplyTargetContext context)
    {
        return Execute(context, _beforePenumbraManipulation);
    }

    public PairIntegrationApplyReport ExecuteAllOnFrameworkThread(PairApplyTargetContext context)
    {
        return Execute(context, _all);
    }

    public PairIntegrationApplyReport ExecutePlayerAfterPenumbraManipulationOnFrameworkThread(
        PairApplyTargetContext context, PulsarPreparationResult pulsarPreparation)
    {
        return ExecutePlayer(context, _afterPenumbraManipulation, pulsarPreparation);
    }

    public PairIntegrationApplyReport ExecutePlayerAllOnFrameworkThread(PairApplyTargetContext context,
        PulsarPreparationResult pulsarPreparation)
    {
        return ExecutePlayer(context, _all, pulsarPreparation);
    }

    private static PairIntegrationApplyReport Execute(PairApplyTargetContext context,
        IFrameworkCharacterApplyStep[] executors)
    {
        var reports = ExecuteSteps(context, executors);
        context.CancellationToken.ThrowIfCancellationRequested();
        return new PairIntegrationApplyReport(reports);
    }

    private PairIntegrationApplyReport ExecutePlayer(PairApplyTargetContext context,
        IFrameworkCharacterApplyStep[] executors, PulsarPreparationResult pulsarPreparation)
    {
        var reports = ExecuteSteps(context, executors);
        if ((context.SelectedTypes & PairChangeType.Pulsar) != PairChangeType.None)
        {
            reports.Add(new PairIntegrationApplyStepReport(PairChangeType.Pulsar,
                ExecuteEntry(context, _pulsar.Field, _pulsar,
                    admitted => _pulsar.ApplyPreparedOnFrameworkThread(admitted, pulsarPreparation))));
        }

        context.CancellationToken.ThrowIfCancellationRequested();
        return new PairIntegrationApplyReport(reports);
    }

    private static List<PairIntegrationApplyStepReport> ExecuteSteps(PairApplyTargetContext context,
        IFrameworkCharacterApplyStep[] executors)
    {
        List<PairIntegrationApplyStepReport> reports = [];
        foreach (var executor in executors)
        {
            var field = executor.Field;
            if ((context.SelectedTypes & field.Type) != PairChangeType.None)
            {
                reports.Add(new PairIntegrationApplyStepReport(field.Type,
                    ExecuteEntry(context, field, executor, executor.ApplyOnFrameworkThread)));
            }
        }

        return reports;
    }

    private static PairChangeType GetTypes(IEnumerable<IFrameworkCharacterApplyStep> executors)
    {
        return executors.Aggregate(PairChangeType.None, static (types, executor) => types | executor.Field.Type);
    }

    private static IntegrationApplyResult ExecuteEntry(PairApplyTargetContext context, CharacterFieldDefinition field,
        IFrameworkCharacterApplyEndpoint executor, Func<AdmittedPairApplyContext, IntegrationApplyResult> operation)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var result = default(IntegrationApplyResult);
        var execution = context.ExecuteOnValidatedTarget(target =>
        {
            if (ClassifyAvailability(executor, executor.IpcState) is { } unavailable)
            {
                result = unavailable;
            }
            else
            {
                var admitted = new AdmittedPairApplyContext(context.ApplicationId,
                    field.GetEncoded(context.DesiredSnapshot, target.ObjectKind), target, context.TargetDisplayName,
                    context.EffectReceipts);
                result = operation(admitted);
            }
            if (result.UnavailableState.HasValue || result.RecheckIpcState)
            {
                result = ClassifyAvailability(executor, result.UnavailableState ?? executor.IpcState) ?? result;
            }

            return true;
        });
        return execution.Completed
            ? result
            : IntegrationApplyResult.Retry($"{executor.DisplayName} target incarnation changed during apply");
    }

    private static IntegrationApplyResult? ClassifyAvailability(IFrameworkCharacterApplyEndpoint executor,
        IpcConnectionState state)
    {
        if (state == IpcConnectionState.Available)
        {
            return null;
        }

        if (!executor.IsRequired && state is IpcConnectionState.MissingPlugin or IpcConnectionState.PluginDisabled)
        {
            return IntegrationApplyResult.DeferredOptional($"{executor.DisplayName} is unavailable ({state})");
        }

        return IntegrationApplyResult.Retry($"{executor.DisplayName} is not ready ({state})");
    }
}
