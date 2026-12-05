using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Utils;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using LightlessObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Projects received fields through pair permissions and local filters.</summary>
internal sealed class PairInboundFilterPolicy(
    LightlessConfigService configService,
    ActorObjectService actorObjectService)
{
    private const GlobalModFilter FileFilters = GlobalModFilter.Vfx | GlobalModFilter.Sound | GlobalModFilter.Animations;
    private const GlobalModFilter MinionOrMountFilters = GlobalModFilter.Mounts | GlobalModFilter.Minions;

    private enum MinionOrMountKind
    {
        Unknown,
        Minion,
        Mount,
    }

    public bool RequiresMinionOrMountReevaluation
    {
        get
        {
            var filters = configService.Current.GlobalModFilter & MinionOrMountFilters;
            return filters is GlobalModFilter.Mounts or GlobalModFilter.Minions;
        }
    }

    public CharacterSyncPatch Project(CharacterSyncPatch patch, UserPermissions pairPermissions, uint ownerEntityId)
    {
        var filters = configService.Current.GlobalModFilter;

        if (configService.Current.GlobalVanillaMode)
        {
            return patch.Transform(IsSoundSyncEnabled(pairPermissions, filters), static (keepPulsar, key, value) =>
                value.IsEmpty || (keepPulsar && key.Type == PairChangeType.Pulsar) ? value : value.Empty);
        }

        if (!IsSoundSyncEnabled(pairPermissions, filters))
            filters |= GlobalModFilter.Sound;
        if (pairPermissions.IsDisableVFX())
            filters |= GlobalModFilter.Vfx;
        if (pairPermissions.IsDisableAnimations())
            filters |= GlobalModFilter.Animations;
        if ((filters & MinionOrMountFilters) != 0 && !ShouldFilterMinionOrMount(filters, ownerEntityId))
            filters &= ~MinionOrMountFilters;

        if (filters == GlobalModFilter.None)
            return patch;

        return patch.Transform(filters, static (active, key, value) =>
        {
            if (value.IsEmpty)
                return value;
            if (ShouldClearField(key, active))
                return value.Empty;

            return value.IsFile && (active & FileFilters) != 0
                ? CharacterFieldValue.From(NormalizedFileReplacement.FilterGamePaths(value.Files, active,
                    static (enabled, _, path) => !ShouldFilterPath(path, enabled)))
                : value;
        });
    }

    internal bool IsSoundSyncEnabled(UserPermissions permissions)
    {
        return IsSoundSyncEnabled(permissions, configService.Current.GlobalModFilter);
    }

    private static bool IsSoundSyncEnabled(UserPermissions permissions, GlobalModFilter globalFilters)
    {
        return !permissions.IsDisableSounds() && (globalFilters & GlobalModFilter.Sound) == 0;
    }

    private static bool ShouldClearField(CharacterFieldKey key, GlobalModFilter filters)
    {
        if (key.Type == PairChangeType.Pulsar && (filters & GlobalModFilter.Sound) != 0)
            return true;

        return key.ObjectKind switch
        {
            LightlessObjectKind.Pet or LightlessObjectKind.Companion => (filters & GlobalModFilter.Pets) != 0,
            LightlessObjectKind.FashionAccessory => (filters & GlobalModFilter.FashionAccessories) != 0,
            LightlessObjectKind.MinionOrMount => (filters & MinionOrMountFilters) != 0,
            _ => false,
        };
    }

    private bool ShouldFilterMinionOrMount(GlobalModFilter filters, uint ownerEntityId)
    {
        bool filterMounts = (filters & GlobalModFilter.Mounts) != 0;
        bool filterMinions = (filters & GlobalModFilter.Minions) != 0;
        if (filterMounts == filterMinions)
            return filterMounts;

        var kind = ResolveMinionOrMountKind(ownerEntityId);
        return kind switch
        {
            MinionOrMountKind.Mount => filterMounts,
            MinionOrMountKind.Minion => filterMinions,
            _ => true,
        };
    }

    private MinionOrMountKind ResolveMinionOrMountKind(uint ownerEntityId)
    {
        return actorObjectService.GetOwnedSlotObjectKind(ownerEntityId, LightlessObjectKind.MinionOrMount) switch
        {
            DalamudObjectKind.Mount => MinionOrMountKind.Mount,
            DalamudObjectKind.Companion => MinionOrMountKind.Minion,
            _ => MinionOrMountKind.Unknown,
        };
    }

    private static bool ShouldFilterPath(string path, GlobalModFilter filters)
    {
        return ((filters & GlobalModFilter.Sound) != 0 && AssetPathClassifier.IsSoundPath(path)) ||
               ((filters & GlobalModFilter.Animations) != 0 &&
                (path.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase) ||
                 path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))) ||
               ((filters & GlobalModFilter.Vfx) != 0 && AssetPathClassifier.IsVfxPath(path));
    }
}
