using System.Collections.Immutable;
using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// CharacterSyncPatch is the "sparse" version of a CharacterSyncSnapshot. A snapshot is interpreted as the
/// final desired state of a character, where every field is authoritative (even if stored implicitly as empty).
/// In contrast, a patch's missing fields don't mean anything other than
/// "This patch doesn't change that field". (Caveat: an *empty* field means "clear that value.")
///
/// Integrations produce a CharacterSyncPatch with just their respective fields populated during the local
/// CharacterData building (in PlayerDataFactory and the Capture system), as an example.
/// </summary>
internal sealed class CharacterSyncPatch(IEnumerable<KeyValuePair<CharacterFieldKey, CharacterFieldValue>> entries)
{
    private readonly ImmutableDictionary<CharacterFieldKey, CharacterFieldValue> _values =
        entries.ToImmutableDictionary();

    public static CharacterSyncPatch Empty { get; } = new([]);

    public bool IsEmpty => _values.Count == 0;

    public int Count => _values.Count;

    internal ImmutableDictionary<CharacterFieldKey, CharacterFieldValue> Values => _values;
    internal IEnumerable<CharacterFieldKey> Fields => _values.Keys;

    internal bool Contains(CharacterFieldKey field)
    {
        return _values.ContainsKey(field);
    }

    internal bool TryGetValue(CharacterFieldKey field, out CharacterFieldValue value)
    {
        return _values.TryGetValue(field, out value);
    }

    internal CharacterSyncPatch SetField(CharacterFieldKey field, CharacterFieldValue value)
        => new(_values.SetItem(field, value));

    internal CharacterSyncPatch Transform<TState>(TState state,
        Func<TState, CharacterFieldKey, CharacterFieldValue, CharacterFieldValue> transform)
    {
        ImmutableDictionary<CharacterFieldKey, CharacterFieldValue>.Builder? values = null;
        foreach (var (key, current) in _values)
        {
            var transformed = transform(state, key, current);
            if (transformed == current)
            {
                continue;
            }

            values ??= _values.ToBuilder();
            values[key] = transformed;
        }

        return values is null ? this : new CharacterSyncPatch(values.ToImmutable());
    }

    public bool ReferencesFile(string hash, string extension)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        foreach (var (_, value) in _values)
        {
            if (!value.IsFile)
            {
                continue;
            }

            foreach (NormalizedFileReplacement replacement in value.Files)
            {
                if (!string.Equals(replacement.Hash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string path in replacement.GamePaths)
                {
                    if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public bool TryGetString(PairChangeType type, ObjectKind objectKind, out string value)
    {
        var found = _values.TryGetValue(new CharacterFieldKey(type, objectKind), out var field) && !field.IsFile;
        value = found ? field.Text! : string.Empty;
        return found;
    }

    public bool TryGetFiles(PairChangeType type, ObjectKind objectKind,
        out ImmutableArray<NormalizedFileReplacement> value)
    {
        var found = _values.TryGetValue(new CharacterFieldKey(type, objectKind), out var field) && field.IsFile;
        value = found ? field.Files : [];
        return found;
    }

    public CharacterSyncPatch Overlay(CharacterSyncPatch newer)
    {
        if (IsEmpty)
        {
            return newer;
        }

        return newer.IsEmpty ? this : new CharacterSyncPatch(_values.SetItems(newer._values));
    }

    public CharacterSyncPatch Remove(IEnumerable<CharacterFieldKey> fields)
    {
        if (IsEmpty)
        {
            return this;
        }

        var remaining = _values.RemoveRange(fields);
        return remaining.Count == _values.Count ? this :
            remaining.Count == 0 ? Empty : new CharacterSyncPatch(remaining);
    }

    public CharacterSyncPatch SelectFields(IEnumerable<CharacterFieldKey> fields)
    {
        if (IsEmpty)
        {
            return this;
        }

        var selected = new Dictionary<CharacterFieldKey, CharacterFieldValue>();
        foreach (var field in fields)
        {
            if (_values.TryGetValue(field, out var value))
            {
                selected[field] = value;
            }
        }

        return selected.Count == _values.Count ? this :
            selected.Count == 0 ? Empty : new CharacterSyncPatch(selected);
    }

    /// <summary>
    /// Compares which fields are present as well as their values.
    /// A missing field differs from a present field whose value is empty.
    /// </summary>
    public bool SemanticallyEquals(CharacterSyncPatch other)
        => _values.Count == other._values.Count && ContainsValuesOf(other);

    /// <summary>Shares unchanged values and file replacements while keeping exactly the fields in this patch.</summary>
    internal CharacterSyncPatch ReuseMatchingValuesFrom(CharacterSyncPatch previous)
    {
        var values = previous._values;
        foreach (var (key, value) in _values)
        {
            var next = value;
            if (values.TryGetValue(key, out var existing))
            {
                if (value.IsFile && existing.IsFile)
                    next = CharacterFieldValue.From(NormalizedFileReplacement.ReuseUnchanged(value.Files, existing.Files));
                else if (existing.SemanticallyEquals(value))
                    continue;
            }
            values = values.SetItem(key, next);
        }

        if (values.Count != _values.Count)
        {
            foreach (var key in previous.Fields)
                if (!_values.ContainsKey(key))
                    values = values.Remove(key);
        }

        return ReferenceEquals(values, previous._values) ? previous : new CharacterSyncPatch(values);
    }

    internal bool ContainsValuesOf(CharacterSyncPatch other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        foreach (var (key, value) in other._values)
        {
            if (!_values.TryGetValue(key, out var current) || !current.SemanticallyEquals(value))
            {
                return false;
            }
        }

        return true;
    }

    public IEnumerable<CharacterFieldKey> EnumerateFields()
    {
        return _values.Keys.OrderBy(static field => unchecked((uint)(int)field.Type))
            .ThenBy(static field => (int)field.ObjectKind);
    }
}
