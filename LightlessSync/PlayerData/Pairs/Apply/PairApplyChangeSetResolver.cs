using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Finds fields that differ from those already applied.</summary>
internal sealed class PairApplyChangeSetResolver(CharacterSyncAlgebra characterSyncAlgebra)
{
    public PairApplyChangeSet Resolve(CharacterSyncPatch acknowledged, CharacterSyncSnapshot desired,
        PairChangeType selectedTypes, bool forceReplay)
    {
        Dictionary<ObjectKind, PairChangeType> changes = [];
        foreach (var field in characterSyncAlgebra.EnumerateBindings(selectedTypes))
        {
            foreach (var objectKind in field.ObjectKinds)
            {
                if (!field.IsFile && objectKind != ObjectKind.Player)
                {
                    continue;
                }

                var key = new CharacterFieldKey(field.Type, objectKind);
                if (forceReplay || !acknowledged.TryGetValue(key, out var acknowledgedValue) ||
                    !acknowledgedValue.SemanticallyEquals(field.GetValue(desired, objectKind)))
                {
                    changes[objectKind] = changes.GetValueOrDefault(objectKind) | field.Type;
                }
            }
        }

        // Penumbra realizes every object kind through one player-owned collection.
        if (changes.Values.Any(static types => types.Has(PairChangeType.ModdedPaths)))
        {
            changes[ObjectKind.Player] = changes.GetValueOrDefault(ObjectKind.Player) | PairChangeType.ModdedPaths;
        }

        return new PairApplyChangeSet(changes);
    }
}
