using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>The player snapshot and its authority after permissions and local filters are applied.</summary>
internal sealed record PairEffectiveDesiredState(
    CharacterSyncSnapshot Snapshot,
    PairChangeType PlayerTypes)
{
    public static PairEffectiveDesiredState FromAuthority(CharacterSyncPatch patch)
    {
        PairChangeType playerTypes = PairChangeType.None;
        foreach (var (field, _) in patch.Values)
        {
            if (field.ObjectKind == ObjectKind.Player || field.Type == PairChangeType.ModdedPaths)
                playerTypes |= field.Type;
        }

        return new PairEffectiveDesiredState(CharacterSyncSnapshot.FromValues(patch.Values), playerTypes);
    }
}
