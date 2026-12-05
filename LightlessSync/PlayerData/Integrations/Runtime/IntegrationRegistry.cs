using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Lists the character integrations and groups them by where they participate
/// in capture, apply, cleanup, and optional-plugin warnings.
/// </summary>
internal sealed class IntegrationRegistry
{
    public static ImmutableArray<CharacterFieldDefinition> SchemaFields { get; } =
    [
        GlamourerIntegration.FieldDefinition,
        CustomizePlusIntegration.FieldDefinition,
        SimpleHeelsIntegration.FieldDefinition,
        HonorificIntegration.FieldDefinition,
        MoodlesIntegration.FieldDefinition,
        PetNamesIntegration.FieldDefinition,
        PenumbraIntegration.ManipulationDefinition,
        PenumbraIntegration.ModdedPathsDefinition,
        PulsarIntegration.FieldDefinition
    ];

    public IntegrationRegistry(GlamourerIntegration glamourer, CustomizePlusIntegration customizePlus,
        SimpleHeelsIntegration simpleHeels, HonorificIntegration honorific, MoodlesIntegration moodles,
        PetNamesIntegration petNames, PenumbraIntegration penumbra, PulsarIntegration pulsar)
    {
        CaptureIntegrations =
        [
            glamourer,
            customizePlus,
            simpleHeels,
            honorific,
            moodles,
            petNames,
            penumbra,
            pulsar
        ];
        BeforePenumbraManipulation = [glamourer];
        AfterPenumbraManipulation =
        [
            customizePlus,
            simpleHeels,
            honorific,
            moodles,
            petNames
        ];
        PluginStateCleanups =
        [
            glamourer,
            customizePlus,
            simpleHeels,
            honorific,
            moodles,
            petNames,
            pulsar
        ];
        OptionalPluginWarnings =
        [
            simpleHeels,
            customizePlus,
            honorific,
            moodles,
            petNames//,
            // pulsar // TODO: re-enable once Pulsar is actually released
        ];
        Penumbra = penumbra;
        Pulsar = pulsar;

        var composedFields = CaptureIntegrations.SelectMany(static integration => integration.Fields)
            .OrderBy(static field => field.Type)
            .ToImmutableArray();
        if (!composedFields.SequenceEqual(SchemaFields))
        {
            throw new InvalidOperationException("Character-sync schema and concrete integration composition differ.");
        }
    }

    public ImmutableArray<CharacterFieldIntegration> CaptureIntegrations { get; }

    public ImmutableArray<IFrameworkCharacterApplyStep> BeforePenumbraManipulation { get; }

    public ImmutableArray<IFrameworkCharacterApplyStep> AfterPenumbraManipulation { get; }

    public ImmutableArray<IPluginStateCleanup> PluginStateCleanups { get; }

    public ImmutableArray<IOptionalPluginWarningIntegration> OptionalPluginWarnings { get; }

    public PenumbraIntegration Penumbra { get; }

    public PulsarIntegration Pulsar { get; }
}
