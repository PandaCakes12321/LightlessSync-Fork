using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Pairs;
using System.Collections.Frozen;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// CharacterSyncAlgebra implements the "algebra" of wire DTOs, CharacterSyncSnapshot, and CharacterSyncPatch.
///
/// It knows how to:
/// <li>Convert a CharacterData DTO to/from a CharacterSyncSnapshot</li>
/// <li>Convert delta DTOs to/from a CharacterSyncPatch</li>
/// <li>Apply a Patch onto a Snapshot to produce a new Snapshot</li>
/// <li>Diff two Snapshots</li>
///
/// It also is where the static list of Fields is maintained.
/// </summary>
internal sealed class CharacterSyncAlgebra
{
    private readonly ImmutableArray<CharacterFieldDefinition> _fields;
    private readonly FrozenDictionary<PairChangeType, CharacterFieldDefinition> _fieldsByType;
    private readonly CharacterFieldDefinition? _fileField;

    internal CharacterSyncAlgebra(IEnumerable<CharacterFieldDefinition> fields)
    {
        _fields = fields.OrderBy(static field => WireOrder(field.Type)).ToImmutableArray();
        _fieldsByType = _fields.ToFrozenDictionary(static field => field.Type);
        _fileField = _fields.SingleOrDefault(static field => field.IsFile);
        Bindings = _fields;
        Fields = _fields
            .SelectMany(field => field.ObjectKinds.Select(objectKind => new CharacterFieldKey(field.Type, objectKind)))
            .ToImmutableArray();
        OwnedObjectBindings =
            [.. _fields.Where(static field => field is { IsPlayerOnly: false, IsFile: false })];
        OwnedObjectTypeMask = OwnedObjectBindings.Aggregate(PairChangeType.None,
            static (mask, field) => mask | field.Type);
        PlayerFieldTypes = _fields.Where(static field => field.ObjectKinds.Contains(ObjectKind.Player))
            .Aggregate(PairChangeType.None, static (types, field) => types | field.Type);
    }

    public static CharacterSyncSnapshot Empty => CharacterSyncSnapshot.Empty;
    public ImmutableArray<CharacterFieldDefinition> Bindings { get; }
    public ImmutableArray<CharacterFieldKey> Fields { get; }
    public ImmutableArray<CharacterFieldDefinition> OwnedObjectBindings { get; }
    public PairChangeType OwnedObjectTypeMask { get; }
    public PairChangeType PlayerFieldTypes { get; }

    public bool CanApplyBeforeBaseline(PairChangeType type)
    {
        return _fieldsByType.TryGetValue(type, out var field) && field.CanApplyBeforeBaseline;
    }

    public IEnumerable<CharacterFieldDefinition> EnumerateBindings(PairChangeType types)
    {
        return _fields.Where(field => (types & field.Type) != PairChangeType.None);
    }

    public CharacterSyncSnapshot ImportFull(CharacterData source)
    {
        var builder = new CharacterSyncBuilder();
        foreach (var field in _fields)
        {
            field.ImportFull(source, builder);
        }

        return builder.Build();
    }

    public CharacterData ExportFull(CharacterSyncSnapshot source)
    {
        var result = new CharacterData();
        foreach (var field in _fields)
        {
            field.ExportFull(source, result);
        }

        return result;
    }

    public CharacterSyncPatch ImportPatch(PairVisualDeltaDto visual, PairModDeltaDto mod)
    {
        var values = new Dictionary<CharacterFieldKey, CharacterFieldValue>();
        foreach (var entry in visual.Entries)
        {
            if (TryResolve(entry.Type, entry.TargetObject, out var field, out var objectKind) && !field.IsFile)
            {
                values[new CharacterFieldKey(entry.Type, objectKind)] = CharacterFieldValue.From(entry.Data);
            }
        }

        if (_fileField is not null)
        {
            foreach (var (requestedKind, replacements) in mod.FileReplacements)
            {
                if (TryResolve(_fileField.Type, requestedKind, out _, out var objectKind))
                {
                    values[new CharacterFieldKey(_fileField.Type, objectKind)] =
                        CharacterFieldValue.From(NormalizedFileReplacement.Normalize(replacements));
                }
            }
        }

        return Patch(values);
    }

    public CharacterSyncPatch ImportVisualPatch(PairVisualDeltaDto delta)
    {
        return ImportPatch(delta, new PairModDeltaDto());
    }

    public CharacterSyncPatch CreatePatch(CharacterSyncSnapshot source, IEnumerable<CharacterFieldKey> selectedFields)
    {
        var values = new Dictionary<CharacterFieldKey, CharacterFieldValue>();
        foreach (var selected in selectedFields)
        {
            if (TryResolve(selected.Type, selected.ObjectKind, out var field, out var objectKind))
            {
                values[new CharacterFieldKey(selected.Type, objectKind)] = field.GetValue(source, objectKind);
            }
        }

        return Patch(values);
    }

    public CharacterSyncPatch CreatePlayerRealizationPatch(CharacterSyncSnapshot source, PairChangeType types)
    {
        if (types == PairChangeType.None)
            return CharacterSyncPatch.Empty;

        var values = new Dictionary<CharacterFieldKey, CharacterFieldValue>();
        foreach (var field in _fields)
        {
            if (!types.Has(field.Type))
                continue;

            foreach (var kind in field.PlayerRealizationKinds)
                values.Add(new CharacterFieldKey(field.Type, kind), field.GetValue(source, kind));
        }

        return Patch(values);
    }

    public ImmutableArray<CharacterFieldKey> GetChangedFields(CharacterSyncSnapshot baseline,
        CharacterSyncSnapshot target)
    {
        if (ReferenceEquals(baseline, target))
        {
            return [];
        }

        ImmutableArray<CharacterFieldKey>.Builder? changed = null;
        foreach (CharacterFieldKey key in Fields)
        {
            CharacterFieldDefinition field = _fieldsByType[key.Type];
            if (!field.GetValue(baseline, key.ObjectKind).SemanticallyEquals(field.GetValue(target, key.ObjectKind)))
            {
                changed ??= ImmutableArray.CreateBuilder<CharacterFieldKey>();
                changed.Add(key);
            }
        }

        return changed?.ToImmutable() ?? [];
    }

    public PairVisualDeltaDto CreateSparseVisualDelta(CharacterSyncSnapshot source,
        IEnumerable<CharacterFieldKey> fields)
    {
        return ExportVisualDelta(CreatePatch(source, fields));
    }

    public PairModDeltaDto CreateSparseModDelta(CharacterSyncSnapshot source, IEnumerable<CharacterFieldKey> fields)
    {
        return ExportModDelta(CreatePatch(source, fields));
    }

    public PairModDeltaDto CreateSparseModDelta(CharacterSyncPatch source, IEnumerable<CharacterFieldKey> fields)
    {
        return ExportModDelta(source.SelectFields(fields));
    }

    public bool IsComplete(CharacterSyncPatch patch)
    {
        return patch.Count == Fields.Length && Fields.All(patch.Contains);
    }

    /// <summary>
    /// Converts a patch to a snapshot only when every registered field is present.
    /// Missing patch fields must not become empty snapshot fields.
    /// </summary>
    public CharacterSyncSnapshot MaterializeComplete(CharacterSyncPatch patch)
    {
        if (!IsComplete(patch))
        {
            throw new ArgumentException("The patch does not contain every registered character field.", nameof(patch));
        }

        return ApplyPatch(Empty, patch).Snapshot;
    }

    public (CharacterSyncSnapshot Snapshot, PairChangeType ChangedTypes) ApplyDelta(CharacterSyncSnapshot baseline,
        PairVisualDeltaDto visual, PairModDeltaDto mod)
    {
        return ApplyPatch(baseline, ImportPatch(visual, mod));
    }

    public (CharacterSyncSnapshot Snapshot, PairChangeType ChangedTypes) ApplyPatch(CharacterSyncSnapshot baseline,
        CharacterSyncPatch patch)
    {
        if (patch.IsEmpty)
        {
            return (baseline, PairChangeType.None);
        }

        CharacterSyncBuilder? builder = null;
        var changed = PairChangeType.None;
        foreach (var (key, value) in patch.Values)
        {
            if (!TryResolve(key.Type, key.ObjectKind, out var field, out var objectKind) ||
                value.IsFile != field.IsFile ||
                value.SemanticallyEquals(field.GetValue(baseline, objectKind)))
            {
                continue;
            }

            builder ??= new CharacterSyncBuilder(baseline);
            field.SetValue(builder, objectKind, value);
            changed |= field.Type;
        }

        return builder is null ? (baseline, PairChangeType.None) : (builder.Build(), changed);
    }

    /// <summary>
    /// Used to check if anything relevant to a specific player realization attempt has changed between two snapshots.
    /// For example, imagine we're currently realizing a baseline snapshot with all fields, incl Honorific.
    /// If a new delta update arrives bearing new Honorific data, a new snapshot will be produced with that change.
    /// This method will be called with the PairChangeTypes derived from the snapshot plan being realized, as well as
    /// that snapshot, and the new snapshot. If Honorific data has indeed changed, this method will return true,
    /// indicating that the prior attempt is "materially different" for player realization and is therefore superseded.
    /// </summary>
    public bool HasPlayerRealizationDifference(CharacterSyncSnapshot current, CharacterSyncSnapshot baseline,
        PairChangeType types)
    {
        if (ReferenceEquals(current, baseline))
        {
            return false;
        }

        foreach (CharacterFieldDefinition field in _fields)
        {
            if ((types & field.Type) == PairChangeType.None)
            {
                continue;
            }

            foreach (var objectKind in field.PlayerRealizationKinds)
            {
                if (!field.GetValue(current, objectKind).SemanticallyEquals(field.GetValue(baseline, objectKind)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool IsPlayerFieldCurrent(CharacterSyncPatch acknowledged, CharacterSyncSnapshot expected, PairChangeType type)
    {
        if (!_fieldsByType.TryGetValue(type, out var field))
            return false;

        bool found = false;
        foreach (var kind in field.PlayerRealizationKinds)
        {
            var value = field.GetValue(expected, kind);
            if (acknowledged.TryGetValue(new CharacterFieldKey(type, kind), out var applied))
            {
                if (!applied.SemanticallyEquals(value))
                    return false;

                found = true;
            }
            else if (!value.IsEmpty)
            {
                return false;
            }
        }

        return found;
    }

    private static CharacterSyncPatch Patch(Dictionary<CharacterFieldKey, CharacterFieldValue> values)
    {
        return values.Count == 0 ? CharacterSyncPatch.Empty : new CharacterSyncPatch(values);
    }

    private static PairVisualDeltaDto ExportVisualDelta(CharacterSyncPatch patch)
    {
        return new PairVisualDeltaDto([
            .. patch.Values.Where(static entry => !entry.Value.IsFile)
                .OrderBy(static entry => WireOrder(entry.Key.Type))
                .ThenBy(static entry => (int)entry.Key.ObjectKind)
                .Select(static entry =>
                    new PairVisualDeltaEntryDto(entry.Key.ObjectKind, entry.Key.Type, entry.Value.Text!))
        ]);
    }

    private static PairModDeltaDto ExportModDelta(CharacterSyncPatch patch)
    {
        return new PairModDeltaDto
        {
            FileReplacements = patch.Values.Where(static entry => entry.Value.IsFile)
                .ToDictionary(static entry => entry.Key.ObjectKind,
                    static entry => entry.Value.Files.Select(file => file.Export()).ToList())
        };
    }

    private bool TryResolve(PairChangeType type, ObjectKind requestedKind, out CharacterFieldDefinition field,
        out ObjectKind objectKind)
    {
        if (!_fieldsByType.TryGetValue(type, out field!))
        {
            objectKind = default;
            return false;
        }

        objectKind = requestedKind;
        return field.ObjectKinds.Contains(objectKind);
    }

    private static uint WireOrder(PairChangeType type)
    {
        return unchecked((uint)(int)type);
    }
}
