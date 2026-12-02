using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>Fields, files, and redraws needed to apply one desired player snapshot.</summary>
    internal sealed record PlayerRealizationPlan(
        Guid ApplicationBase,
        bool ForceReplay,
        // The full snapshot of the character data -- all of it
        CharacterSyncSnapshot DesiredSnapshot,
        PairOriginalAssetOverrides OriginalAssets,
        // Which pieces of the character data need to be applied
        PairApplyChangeSet ChangeSet,
        // What kind of redraw is necessary given the ChangeSet
        PairRedrawPlan RedrawPlan)
    {
        public bool UsesCurrentOriginalAssets(PairOriginalAssetOverrides current)
            => !ChangeSet.RequiresModdedPathUpdate || ReferenceEquals(OriginalAssets, current);
    }
}
