using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Utils;
using System.Collections.Frozen;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Integrations;

internal readonly record struct CharacterFieldKey(PairChangeType Type, ObjectKind ObjectKind);

internal readonly record struct CharacterFieldValue(string? Text, ImmutableArray<NormalizedFileReplacement> Files)
{
    public bool IsFile => Text is null;
    public bool IsEmpty => IsFile ? Files.IsDefaultOrEmpty : Text!.Length == 0;
    public CharacterFieldValue Empty => IsFile ? From([]) : From(string.Empty);

    public static CharacterFieldValue From(string? text)
    {
        return new CharacterFieldValue(text ?? string.Empty, []);
    }

    public static CharacterFieldValue From(ImmutableArray<NormalizedFileReplacement> files)
    {
        return new CharacterFieldValue(null, files.IsDefault ? [] : files);
    }

    public bool SemanticallyEquals(CharacterFieldValue other)
    {
        if (IsFile != other.IsFile)
        {
            return false;
        }

        if (!IsFile)
        {
            return string.Equals(Text, other.Text, StringComparison.Ordinal);
        }

        if (Files.Equals(other.Files))
        {
            return true;
        }

        if (Files.Length != other.Files.Length)
        {
            return false;
        }

        for (var index = 0; index < Files.Length; index++)
        {
            if (!Files[index].SemanticallyEquals(other.Files[index]))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// CharacterSyncSnapshot is the full, authoritative reference for every character field. An empty or missing field
/// means that field should be cleared. For example, an empty Honorific field on the local capture side means
/// there's no Honorific title configured (or the plugin is disabled). On the inbound side, an empty Honorific field
/// means that character should have their Honorific title *cleared* (if any were set, previously).
///
/// This is in contrast to the CharacterSyncPatch, where a missing field just means "This patch doesn't change that."
/// Partial state is therefore always a patch; a snapshot is always total state.
/// </summary>
internal sealed class CharacterSyncSnapshot : IPlayerPerformanceDataView
{
    private readonly FrozenDictionary<CharacterFieldKey, CharacterFieldValue> _values;
    private IReadOnlyList<string>? _playerTextureHashes;

    private CharacterSyncSnapshot(FrozenDictionary<CharacterFieldKey, CharacterFieldValue> values)
    {
        _values = values;
    }

    public static CharacterSyncSnapshot Empty { get; } = new(FrozenDictionary<CharacterFieldKey, CharacterFieldValue>.Empty);
    internal IEnumerable<KeyValuePair<CharacterFieldKey, CharacterFieldValue>> Values => _values;

    internal static CharacterSyncSnapshot FromValues(IEnumerable<KeyValuePair<CharacterFieldKey, CharacterFieldValue>> values)
    {
        var nonEmpty = values.Where(static pair => !pair.Value.IsEmpty).ToFrozenDictionary();
        return nonEmpty.Count == 0 ? Empty : new CharacterSyncSnapshot(nonEmpty);
    }

    IReadOnlyList<string> IPlayerPerformanceDataView.PlayerTextureHashes
    {
        get
        {
            IReadOnlyList<string>? cached = Volatile.Read(ref _playerTextureHashes);
            if (cached is not null)
            {
                return cached;
            }

            ImmutableArray<string>.Builder hashes = ImmutableArray.CreateBuilder<string>();
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (NormalizedFileReplacement replacement in GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player))
            {
                if (replacement.FileSwapPath.Length == 0 && !string.IsNullOrWhiteSpace(replacement.Hash)
                    && replacement.GamePaths.Any(AssetPathClassifier.IsTexturePath)
                    && seen.Add(replacement.Hash))
                {
                    hashes.Add(replacement.Hash);
                }
            }

            IReadOnlyList<string> computed = hashes.ToImmutable();
            return Interlocked.CompareExchange(ref _playerTextureHashes, computed, null) ?? computed;
        }
    }

    public bool SemanticallyEquals(CharacterSyncSnapshot other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (_values.Count != other._values.Count)
        {
            return false;
        }

        foreach (var (key, value) in _values)
        {
            if (!other._values.TryGetValue(key, out var otherValue) || !value.SemanticallyEquals(otherValue))
            {
                return false;
            }
        }

        return true;
    }

    public string GetString(PairChangeType type, ObjectKind objectKind)
    {
        return _values.TryGetValue(new CharacterFieldKey(type, objectKind), out var value) && !value.IsFile
            ? value.Text!
            : string.Empty;
    }

    public ImmutableArray<NormalizedFileReplacement> GetFiles(PairChangeType type, ObjectKind objectKind)
    {
        return _values.TryGetValue(new CharacterFieldKey(type, objectKind), out var value) && value.IsFile
            ? value.Files
            : [];
    }
}