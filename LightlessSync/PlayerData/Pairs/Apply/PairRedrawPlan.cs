using System.Collections.Immutable;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Utils;

namespace LightlessSync.PlayerData.Pairs
{
    internal readonly record struct PairPlannedRedraw(
        ObjectKind ObjectKind,
        PairChangeType Causes,
        PairRedrawDecision Decision);

    /// <summary>Redraws required by one player apply plan.</summary>
    internal sealed record PairRedrawPlan(ImmutableArray<PairPlannedRedraw> Entries)
    {
        public static PairRedrawPlan Empty { get; } = new([]);

        public PairChangeType GetChangesRequiringRedraw(ObjectKind objectKind)
        {
            var changes = PairChangeType.None;
            foreach (var entry in Entries)
            {
                if (entry.ObjectKind == objectKind && entry.Decision != PairRedrawDecision.None)
                {
                    changes |= entry.Causes;
                }
            }

            return changes;
        }

        public static PairRedrawPlan Create(CharacterSyncPatch acknowledged, CharacterSyncSnapshot desired,
            PairApplyChangeSet changeSet, PairChangeType unsettledTypes,
            PairRedrawDecision optimizationRedraw = PairRedrawDecision.None)
        {
            if (!changeSet.RequiresModdedPathUpdate && !changeSet.Player.Has(PairChangeType.Manipulation))
                return Empty;

            List<PairPlannedRedraw> entries = [];
            foreach (var objectKind in PairTrackedObjectKinds.All)
            {
                var changes = changeSet.Get(objectKind);
                if (changes.Has(PairChangeType.ModdedPaths))
                {
                    var decision = unsettledTypes.Has(PairChangeType.ModdedPaths)
                        ? PairRedrawDecision.HardRedraw
                        : ResolveModRedrawDecision(acknowledged, desired, objectKind);
                    if (objectKind == ObjectKind.Player && optimizationRedraw > decision)
                        decision = optimizationRedraw;
                    if (decision != PairRedrawDecision.None)
                    {
                        entries.Add(new PairPlannedRedraw(objectKind, PairChangeType.ModdedPaths, decision));
                    }
                }

                if (objectKind == ObjectKind.Player && changes.Has(PairChangeType.Manipulation))
                {
                    entries.Add(new PairPlannedRedraw(objectKind, PairChangeType.Manipulation,
                        PairRedrawDecision.HardRedraw));
                }
            }

            return new PairRedrawPlan([.. entries]);
        }

        private static PairRedrawDecision ResolveModRedrawDecision(CharacterSyncPatch acknowledged,
            CharacterSyncSnapshot desired, ObjectKind objectKind)
        {
            acknowledged.TryGetFiles(PairChangeType.ModdedPaths, objectKind, out var previousReplacements);
            var desiredReplacements = desired.GetFiles(PairChangeType.ModdedPaths, objectKind);
            if (previousReplacements.Equals(desiredReplacements))
                return PairRedrawDecision.SoftReapply;

            var decision = objectKind == ObjectKind.Player ? PairRedrawDecision.None : PairRedrawDecision.SoftReapply;
            int previous = 0;
            int desiredIndex = 0;

            while (previous < previousReplacements.Length || desiredIndex < desiredReplacements.Length)
            {
                int order = desiredIndex == desiredReplacements.Length ? -1
                    : previous == previousReplacements.Length ? 1
                    : previousReplacements[previous].CompareSourceTo(desiredReplacements[desiredIndex]);
                var before = order <= 0 ? previousReplacements[previous++].GamePaths : [];
                var after = order >= 0 ? desiredReplacements[desiredIndex++].GamePaths : [];
                if (before.Equals(after))
                    continue;

                decision = ClassifyChangedPaths(before.AsSpan(), after.AsSpan(), decision);
                if (decision == PairRedrawDecision.HardRedraw)
                    return decision;
            }

            return decision == PairRedrawDecision.None ? PairRedrawDecision.SoftReapply : decision;
        }

        private static PairRedrawDecision ClassifyChangedPaths(ReadOnlySpan<string> before, ReadOnlySpan<string> after,
            PairRedrawDecision decision)
        {
            int previous = 0;
            int desired = 0;
            while (previous < before.Length || desired < after.Length)
            {
                int order = desired == after.Length ? -1
                    : previous == before.Length ? 1
                    : string.CompareOrdinal(before[previous], after[desired]);
                if (order == 0)
                {
                    previous++;
                    desired++;
                    continue;
                }

                string path = order < 0 ? before[previous++] : after[desired++];
                if (PairRedrawPathRules.IsFullRedrawPath(path))
                    return PairRedrawDecision.HardRedraw;

                if (decision != PairRedrawDecision.SoftReapply)
                {
                    decision = PairRedrawPathRules.IsTextureOrMaterialPath(path)
                        ? PairRedrawDecision.DeferredSoftReapply : PairRedrawDecision.SoftReapply;
                }
            }

            return decision;
        }
    }
}
