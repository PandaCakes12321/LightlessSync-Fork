using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Utils;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>
    /// Stores pair data before it is passed to a runtime. <see cref="Authority"/>
    /// contains fields that may be applied now. <see cref="PendingBeforeBaseline"/>
    /// keeps patches received before the first full update so they can be added
    /// to that baseline.
    /// </summary>
    internal sealed record InboundDesiredState(
        CharacterSyncPatch Authority,
        CharacterSyncPatch PendingBeforeBaseline,
        bool HasBaseline)
    {
        public static InboundDesiredState Initial()
        {
            return new InboundDesiredState(CharacterSyncPatch.Empty, CharacterSyncPatch.Empty, false);
        }

        public bool HasState => !Authority.IsEmpty;
    }

    internal enum InboundDesiredMutationDisposition
    {
        NoChange,
        BufferedUntilBaseline,
        Changed
    }

    internal readonly record struct InboundDesiredTransition(
        InboundDesiredState State,
        InboundDesiredMutationDisposition Disposition);

    /// <summary>Applies full updates and patches to <see cref="InboundDesiredState"/>.</summary>
    internal sealed class InboundDesiredStateReducer(CharacterSyncAlgebra syncAlgebra)
    {
        private static readonly CharacterFieldKey PetModdedPaths =
            new(PairChangeType.ModdedPaths, ObjectKind.Pet);

        public InboundDesiredTransition Replace(InboundDesiredState state, CharacterSyncSnapshot baseline)
        {
            var authoritativePetState = state.PendingBeforeBaseline.Contains(PetModdedPaths);
            var snapshot = state.PendingBeforeBaseline.IsEmpty
                ? baseline
                : syncAlgebra.ApplyPatch(baseline, state.PendingBeforeBaseline).Snapshot;
            var authority = syncAlgebra.CreatePatch(snapshot, syncAlgebra.Fields);
            authority = MergePersistentPetFiles(state.Authority, authority, authoritativePetState);
            if (state.HasBaseline)
                authority = authority.ReuseMatchingValuesFrom(state.Authority);

            bool changed = !state.HasBaseline || !ReferenceEquals(state.Authority, authority);
            return new InboundDesiredTransition(changed || !state.PendingBeforeBaseline.IsEmpty
                    ? new InboundDesiredState(authority, CharacterSyncPatch.Empty, true)
                    : state,
                changed ? InboundDesiredMutationDisposition.Changed : InboundDesiredMutationDisposition.NoChange);
        }

        public InboundDesiredTransition Patch(InboundDesiredState state, CharacterSyncPatch patch)
        {
            if (patch.IsEmpty)
            {
                return new InboundDesiredTransition(state, InboundDesiredMutationDisposition.NoChange);
            }

            if (!state.HasBaseline)
            {
                state = state with { PendingBeforeBaseline = state.PendingBeforeBaseline.Overlay(patch) };
                if (!patch.Fields.All(field => syncAlgebra.CanApplyBeforeBaseline(field.Type)))
                {
                    return new InboundDesiredTransition(state, InboundDesiredMutationDisposition.BufferedUntilBaseline);
                }
            }

            return state.Authority.ContainsValuesOf(patch)
                ? new InboundDesiredTransition(state, InboundDesiredMutationDisposition.NoChange)
                : new InboundDesiredTransition(state with { Authority = state.Authority.Overlay(patch) },
                    InboundDesiredMutationDisposition.Changed);
        }

        public InboundDesiredState Clear()
        {
            return InboundDesiredState.Initial();
        }

        private static CharacterSyncPatch MergePersistentPetFiles(
            CharacterSyncPatch previous,
            CharacterSyncPatch current,
            bool authoritative)
        {
            previous.TryGetFiles(PairChangeType.ModdedPaths, ObjectKind.Pet, out var previousFiles);
            current.TryGetFiles(PairChangeType.ModdedPaths, ObjectKind.Pet, out var currentFiles);
            if (currentFiles.IsEmpty && (authoritative || previousFiles.IsEmpty))
            {
                return current;
            }

            Dictionary<string, string> retained = new(StringComparer.OrdinalIgnoreCase);
            if (!authoritative)
                ApplyPaths(previousFiles, persistentOnly: true);
            ApplyPaths(currentFiles, persistentOnly: false);

            var physical = retained.GroupBy(static entry => entry.Value, StringComparer.Ordinal)
                .Select(static group => new NormalizedFileReplacement(group.Key, string.Empty,
                    [.. group.Select(static entry => entry.Key)]));
            var merged = NormalizedFileReplacement.Merge(
                currentFiles.Where(static replacement => replacement.FileSwapPath.Length != 0)
                    .Concat(physical));
            return current.Overlay(new CharacterSyncPatch([
                new KeyValuePair<CharacterFieldKey, CharacterFieldValue>(PetModdedPaths,
                    CharacterFieldValue.From(merged)),
            ]));

            void ApplyPaths(ImmutableArray<NormalizedFileReplacement> files, bool persistentOnly)
            {
                foreach (var replacement in files)
                {
                    foreach (var path in replacement.GamePaths)
                    {
                        if (replacement.FileSwapPath.Length != 0)
                            retained.Remove(path);
                        else if (!persistentOnly || !AssetPathClassifier.IsSklbPath(path))
                            retained[path] = replacement.Hash;
                    }
                }
            }
        }
    }
}
