using LightlessSync.API.Data.Enum;
using System.Numerics;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> Stores the changed fields for each tracked actor in a player apply. </summary>
internal readonly record struct PairApplyChangeSet(PairChangeType Player)
{
    private PairChangeType MinionOrMount { get; init; }
    private PairChangeType Pet { get; init; }
    private PairChangeType Companion { get; init; }
    private PairChangeType FashionAccessory { get; init; }

    private PairChangeType AllChanges => Player | MinionOrMount | Pet | Companion | FashionAccessory;

    public bool HasChanges => AllChanges != PairChangeType.None;
    public bool RequiresModdedPathUpdate => AllChanges.Has(PairChangeType.ModdedPaths);

    public PairChangeType Get(ObjectKind objectKind) => objectKind switch
    {
        ObjectKind.Player => Player,
        ObjectKind.MinionOrMount => MinionOrMount,
        ObjectKind.Pet => Pet,
        ObjectKind.Companion => Companion,
        ObjectKind.FashionAccessory => FashionAccessory,
        _ => PairChangeType.None,
    };

    public PairApplyChangeSet Add(ObjectKind objectKind, PairChangeType changes) => objectKind switch
    {
        ObjectKind.Player => this with { Player = Player | changes },
        ObjectKind.MinionOrMount => this with { MinionOrMount = MinionOrMount | changes },
        ObjectKind.Pet => this with { Pet = Pet | changes },
        ObjectKind.Companion => this with { Companion = Companion | changes },
        ObjectKind.FashionAccessory => this with { FashionAccessory = FashionAccessory | changes },
        _ => this,
    };
}

internal static class PairApplyChangeTypeExtensions
{
    private static readonly ulong KnownChangeBits = Enum.GetValues<PairChangeType>()
        .Select(static type => (ulong)type)
        .Where(BitOperations.IsPow2)
        .Aggregate(0UL, static (bits, type) => bits | type);

    public static bool Has(this PairChangeType changes, PairChangeType change)
    {
        return change != PairChangeType.None && (changes & change) != PairChangeType.None;
    }

    public static ChangeEnumerator EnumerateInOrder(this PairChangeType changes)
        => new((ulong)changes & KnownChangeBits);

    internal struct ChangeEnumerator(ulong remaining)
    {
        private ulong _remaining = remaining;

        public readonly ChangeEnumerator GetEnumerator() => this;
        public PairChangeType Current { get; private set; }

        public bool MoveNext()
        {
            if (_remaining == 0)
                return false;

            Current = (PairChangeType)(1UL << BitOperations.TrailingZeroCount(_remaining));
            _remaining &= _remaining - 1;
            return true;
        }
    }
}
