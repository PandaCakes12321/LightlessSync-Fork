using System.Collections.Immutable;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// The immutable definition of the field family for a PairChangeType. Currently, 1:1 with PairChangeType.
/// This controls object scope (player only? includes owned objects?), the field's semantic value
/// (is it a string or a file?), methods to convert to/from the API's CharacterData wire DTO,
/// and some basics like baseline admission policy and local capture debounce config.
/// </summary>
/// <param name="type">which PairChangeType this definition backs</param>
/// <param name="debounceMilliseconds">how long local capture should wait before pushing outbound data</param>
/// <param name="canApplyBeforeBaseline">true if this field doesn't care about having a "baseline" config (ex: Honorific)</param>
internal abstract class CharacterFieldDefinition(
    PairChangeType type,
    int debounceMilliseconds = 0,
    bool canApplyBeforeBaseline = false)
{
    private static readonly ObjectKind[] PlayerOnly = [ObjectKind.Player];

    public PairChangeType Type { get; } = type;
    public int DebounceMilliseconds { get; } = debounceMilliseconds;
    public bool CanApplyBeforeBaseline { get; } = canApplyBeforeBaseline;
    public abstract bool IsPlayerOnly { get; }
    public abstract bool IsFile { get; }

    public IReadOnlyList<ObjectKind> ObjectKinds =>
        IsPlayerOnly ? PlayerOnly : PairTrackedObjectKinds.All;

    public ReadOnlySpan<ObjectKind> PlayerRealizationKinds => IsFile ? PairTrackedObjectKinds.All : PlayerOnly;

    public abstract void ImportFull(CharacterData source, CharacterSyncBuilder target);
    public abstract void ExportFull(CharacterSyncSnapshot source, CharacterData target);

    public string GetEncoded(CharacterSyncSnapshot source, ObjectKind objectKind)
    {
        return source.GetString(Type, Resolve(objectKind));
    }

    public void SetEncoded(CharacterSyncBuilder target, ObjectKind objectKind, string? value)
    {
        target.SetString(Type, Resolve(objectKind), value);
    }

    protected ImmutableArray<NormalizedFileReplacement> GetFiles(CharacterSyncSnapshot source, ObjectKind objectKind)
    {
        return source.GetFiles(Type, Resolve(objectKind));
    }

    public void SetFiles(CharacterSyncBuilder target, ObjectKind objectKind,
        IEnumerable<FileReplacementData> replacements)
    {
        target.SetFiles(Type, Resolve(objectKind), replacements);
    }

    private void SetFiles(CharacterSyncBuilder target, ObjectKind objectKind,
        ImmutableArray<NormalizedFileReplacement> replacements)
    {
        target.SetFiles(Type, Resolve(objectKind), replacements);
    }

    public CharacterFieldValue GetValue(CharacterSyncSnapshot source, ObjectKind objectKind)
    {
        return IsFile
            ? CharacterFieldValue.From(GetFiles(source, objectKind))
            : CharacterFieldValue.From(GetEncoded(source, objectKind));
    }

    public void SetValue(CharacterSyncBuilder target, ObjectKind objectKind, CharacterFieldValue value)
    {
        if (IsFile)
        {
            SetFiles(target, objectKind, value.Files);
        }
        else
        {
            SetEncoded(target, objectKind, value.Text);
        }
    }

    private ObjectKind Resolve(ObjectKind objectKind)
    {
        return IsPlayerOnly ? ObjectKind.Player : objectKind;
    }
}

/// <summary>
/// Field definition for a player-scoped string. For example, Honorific uses this, since Honorific data is
/// just a single string for the current player.
/// </summary>
/// <param name="read">a method to take API's CharacterData and pull the string value out of it</param>
/// <param name="write">a method to take a string value and write it into CharacterData</param>
internal sealed class PlayerStringCharacterFieldDefinition(
    PairChangeType type,
    int debounceMilliseconds,
    Func<CharacterData, string> read,
    Action<CharacterData, string> write,
    bool canApplyBeforeBaseline = false) : CharacterFieldDefinition(type, debounceMilliseconds, canApplyBeforeBaseline)
{
    public override bool IsPlayerOnly => true;
    public override bool IsFile => false;

    public override void ImportFull(CharacterData source, CharacterSyncBuilder target)
    {
        SetEncoded(target, ObjectKind.Player, read(source));
    }

    public override void ExportFull(CharacterSyncSnapshot source, CharacterData target)
    {
        write(target, GetEncoded(source, ObjectKind.Player));
    }

    public CharacterSyncPatch CreatePatch(string? value)
    {
        return new CharacterSyncPatch([
            new KeyValuePair<CharacterFieldKey, CharacterFieldValue>(new CharacterFieldKey(Type, ObjectKind.Player),
                CharacterFieldValue.From(value))
        ]);
    }
}

/// <summary>
/// Field definition for an object-scoped string. For example, Glamourer, which returns a string blob
/// for both players and owned objects like pets.
/// </summary>
/// <param name="getMutableValue">a function to return a <b>mutable</b> reference into CharacterData, to support reads and writes both</param>
internal sealed class ObjectStringCharacterFieldDefinition(
    PairChangeType type,
    int debounceMilliseconds,
    Func<CharacterData, Dictionary<ObjectKind, string>> getMutableValue,
    bool canApplyBeforeBaseline = false) : CharacterFieldDefinition(type, debounceMilliseconds, canApplyBeforeBaseline)
{
    public override bool IsPlayerOnly => false;
    public override bool IsFile => false;

    public override void ImportFull(CharacterData source, CharacterSyncBuilder target)
    {
        foreach (var (objectKind, value) in getMutableValue(source))
        {
            if (ObjectKinds.Contains(objectKind))
            {
                SetEncoded(target, objectKind, value);
            }
        }
    }

    public override void ExportFull(CharacterSyncSnapshot source, CharacterData target)
    {
        var values = getMutableValue(target);
        values.Clear();
        foreach (var objectKind in ObjectKinds)
        {
            if (GetEncoded(source, objectKind) is { Length: > 0 } value)
            {
                values[objectKind] = value;
            }
        }
    }
}

/// <summary>
/// A field definition for file replacements specifically. Used only by Penumbra.
/// </summary>
internal sealed class FileReplacementCharacterFieldDefinition(
    PairChangeType type,
    int debounceMilliseconds,
    bool canApplyBeforeBaseline = false) : CharacterFieldDefinition(type, debounceMilliseconds, canApplyBeforeBaseline)
{
    public override bool IsPlayerOnly => false;
    public override bool IsFile => true;

    public override void ImportFull(CharacterData source, CharacterSyncBuilder target)
    {
        foreach (var (objectKind, replacements) in source.FileReplacements)
        {
            if (ObjectKinds.Contains(objectKind))
            {
                SetFiles(target, objectKind, replacements);
            }
        }
    }

    public override void ExportFull(CharacterSyncSnapshot source, CharacterData target)
    {
        target.FileReplacements.Clear();
        foreach (var objectKind in ObjectKinds)
        {
            var replacements = GetFiles(source, objectKind);
            if (!replacements.IsDefaultOrEmpty)
            {
                target.FileReplacements[objectKind] =
                    replacements.Select(static replacement => replacement.Export()).ToList();
            }
        }
    }
}
