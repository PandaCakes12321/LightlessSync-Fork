namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Declaration of an integration with one or more character fields.
/// </summary>
internal abstract class CharacterFieldIntegration(IReadOnlyList<CharacterFieldDefinition> fields)
{
    public IReadOnlyList<CharacterFieldDefinition> Fields { get; } = fields;

    public abstract string DisplayName { get; }

    /// <summary>
    /// The capture slot for this integration. LocalCapturePipeline pulls data from these slots;
    /// CacheCreationService schedules and settles the surrounding capture attempt.
    ///
    /// This is how integrations end up sending data into the capture system, ultimately.
    /// </summary>
    public abstract LocalCaptureSlot CaptureSlot { get; }

    /// <summary>
    /// If true, then if this integration is unavailable, the entire local capture process is aborted.
    /// Only used for required plugins (Penumbra and Glamourer).
    /// </summary>
    public virtual bool IsRequiredForFullCapture => false;

    /// <summary>
    /// Requires an authoritative value for character export unless an optional plugin is missing or disabled.
    /// </summary>
    public virtual bool IsRequiredForCharacterDataCapture => IsRequiredForFullCapture;

    /// <summary>
    /// Called with a context that allows an integration to subscribe to arbitrary mediator messages.
    /// </summary>
    public abstract void Subscribe(LocalChangeSubscriptionContext context);
}

/// <summary>
/// Declaration of an integration that has a single character field.
/// </summary>
internal abstract class SingleFieldCharacterIntegration(CharacterFieldDefinition field) : CharacterFieldIntegration([field])
{
    public CharacterFieldDefinition Field { get; } = field;
}
