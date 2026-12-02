using System.Collections.Immutable;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Builder class for CharacterSyncSnapshot.
/// </summary>
/// <param name="snapshot">optional, baseline snapshot to begin from</param>
internal sealed class CharacterSyncBuilder(CharacterSyncSnapshot? snapshot = null)
{
    private readonly Dictionary<CharacterFieldKey, CharacterFieldValue> _values = snapshot?.Values.ToDictionary() ?? [];

    public void SetString(PairChangeType type, ObjectKind objectKind, string? value)
    {
        Set(new CharacterFieldKey(type, objectKind), CharacterFieldValue.From(value));
    }

    public void SetFiles(PairChangeType type, ObjectKind objectKind, IEnumerable<FileReplacementData> replacements)
    {
        SetFiles(type, objectKind, NormalizedFileReplacement.Normalize(replacements));
    }

    public void SetFiles(PairChangeType type, ObjectKind objectKind,
        ImmutableArray<NormalizedFileReplacement> replacements)
    {
        Set(new CharacterFieldKey(type, objectKind), CharacterFieldValue.From(replacements));
    }

    public CharacterSyncSnapshot Build()
    {
        return _values.Count == 0 ? CharacterSyncSnapshot.Empty : CharacterSyncSnapshot.FromValues(_values);
    }

    private void Set(CharacterFieldKey key, CharacterFieldValue value)
    {
        if (value.IsEmpty)
        {
            _values.Remove(key);
        }
        else
        {
            _values[key] = value;
        }
    }
}