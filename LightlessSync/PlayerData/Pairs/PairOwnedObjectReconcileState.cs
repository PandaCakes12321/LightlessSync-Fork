using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Pairs;

internal readonly record struct PairOwnedObjectReconcileWork(
    CharacterSyncSnapshot Desired,
    PairChangeType SelectedTypes,
    long SelectionVersion,
    long HardRedrawVersion)
{
    public bool HardRedrawRequested => HardRedrawVersion > 0;

    public bool HasWork => SelectedTypes != PairChangeType.None || HardRedrawRequested;
}

/// <summary>
/// Stores desired fields and pending applies for one owned object. A completed
/// apply clears a field only if its captured value is still desired and no
/// later selection replaced the captured work.
/// </summary>
internal sealed class PairOwnedObjectReconcileState(ObjectKind objectKind,
    ImmutableArray<CharacterFieldDefinition> bindings, PairChangeType typeMask)
{
    private readonly Lock _gate = new();
    private CharacterSyncSnapshot _desired = CharacterSyncSnapshot.Empty;
    private PairChangeType _knownTypes;
    private PairChangeType _pendingTypes;

    // SelectKnown increments this even when the value did not change, so an
    // earlier apply cannot consume an explicit replay request.
    private long _selectionVersion;
    private long _nextHardRedrawVersion;
    private long _pendingHardRedrawVersion;

    public PairChangeType ApplyDesiredPatch(CharacterSyncPatch patch)
    {
        if (patch.IsEmpty)
        {
            return PairChangeType.None;
        }

        lock (_gate)
        {
            CharacterSyncBuilder? builder = null;
            var changed = PairChangeType.None;
            foreach (var field in bindings)
            {
                var type = field.Type;
                if (!patch.TryGetString(type, objectKind, out var value))
                {
                    continue;
                }

                var current = _desired.GetString(type, objectKind);
                if (!string.Equals(current, value, StringComparison.Ordinal))
                {
                    builder ??= new CharacterSyncBuilder(_desired);
                    builder.SetString(type, objectKind, value);
                }
                else if (_knownTypes.Has(type))
                {
                    continue;
                }

                changed |= type;
            }

            if (builder is not null)
                _desired = builder.Build();

            _knownTypes |= changed;
            _pendingTypes |= changed;
            return changed;
        }
    }

    public void SelectKnown()
    {
        _ = SelectKnown(typeMask);
    }

    /// <summary>
    /// Marks the known fields in <paramref name="types"/> for another apply.
    /// Returns true for a supported field even when no value has arrived yet,
    /// allowing a plugin-ready event to retry cleanup that uses that plugin.
    /// </summary>
    public bool SelectKnown(PairChangeType types)
    {
        lock (_gate)
        {
            var supported = types & typeMask;
            if (supported == PairChangeType.None)
            {
                return false;
            }

            var known = supported & _knownTypes;
            if (known == PairChangeType.None)
            {
                return true;
            }

            _pendingTypes |= known;
            _selectionVersion++;
            return true;
        }
    }

    public void RequestHardRedraw()
    {
        lock (_gate)
        {
            _pendingHardRedrawVersion = ++_nextHardRedrawVersion;
        }
    }

    public void ClearDesired()
    {
        lock (_gate)
        {
            _desired = CharacterSyncSnapshot.Empty;
            _knownTypes = PairChangeType.None;
            _pendingTypes = PairChangeType.None;
            _selectionVersion++;
            _pendingHardRedrawVersion = 0;
        }
    }

    public void ClearHardRedraw()
    {
        lock (_gate)
        {
            _pendingHardRedrawVersion = 0;
        }
    }

    public bool HasPendingWork
    {
        get
        {
            lock (_gate)
                return _pendingTypes != PairChangeType.None || _pendingHardRedrawVersion > 0;
        }
    }

    public PairOwnedObjectReconcileWork Capture()
    {
        lock (_gate)
        {
            return new PairOwnedObjectReconcileWork(_desired, _pendingTypes, _selectionVersion,
                _pendingHardRedrawVersion);
        }
    }

    public void Complete(PairOwnedObjectReconcileWork work, PairChangeType successfulTypes, bool hardRedrawSucceeded)
    {
        lock (_gate)
        {
            if (hardRedrawSucceeded && work.HardRedrawVersion == _pendingHardRedrawVersion)
            {
                _pendingHardRedrawVersion = 0;
            }

            successfulTypes &= work.SelectedTypes;
            if (successfulTypes == PairChangeType.None || work.SelectionVersion != _selectionVersion)
            {
                return;
            }

            foreach (var field in bindings)
            {
                var type = field.Type;
                if ((successfulTypes & type) == PairChangeType.None)
                {
                    continue;
                }

                if (string.Equals(_desired.GetString(type, objectKind), work.Desired.GetString(type, objectKind),
                        StringComparison.Ordinal))
                {
                    _pendingTypes &= ~type;
                }
            }
        }
    }
}
