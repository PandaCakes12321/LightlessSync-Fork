using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Finds fields that differ from those already applied.</summary>
internal sealed class PairApplyChangeSetResolver(CharacterSyncAlgebra characterSyncAlgebra)
{
    public PairApplyChangeSet Resolve(CharacterSyncPatch acknowledged, CharacterSyncSnapshot desired,
        PairChangeType selectedTypes, bool forceReplay)
    {
        PairApplyChangeSet changes = default;
        foreach (var field in characterSyncAlgebra.Bindings)
        {
            if (!selectedTypes.Has(field.Type))
                continue;

            foreach (var objectKind in field.PlayerRealizationKinds)
            {
                var key = new CharacterFieldKey(field.Type, objectKind);
                if (forceReplay || !acknowledged.TryGetValue(key, out var acknowledgedValue) ||
                    !acknowledgedValue.SemanticallyEquals(field.GetValue(desired, objectKind)))
                {
                    changes = changes.Add(objectKind, field.Type);
                }
            }
        }

        // Penumbra realizes every object kind through one player-owned collection.
        return changes.RequiresModdedPathUpdate ? changes.Add(ObjectKind.Player, PairChangeType.ModdedPaths) : changes;
    }
}
