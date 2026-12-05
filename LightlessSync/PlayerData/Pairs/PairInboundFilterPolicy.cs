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

/// <summary>Removes incoming fields and files blocked by pair permissions or local filters.</summary>
internal sealed class PairInboundFilterPolicy(
    LightlessConfigService configService,
    ActorObjectService actorObjectService)
{
    [Flags]
    private enum FileFilter
    {
        None = 0,
        Vfx = 1 << 0,
        Sound = 1 << 1,
        Animations = 1 << 2,
    }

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
            var filters = configService.Current.GlobalModFilter;
            return filters.HasFlag(GlobalModFilter.Mounts) != filters.HasFlag(GlobalModFilter.Minions);
        }
    }

    public CharacterSyncPatch Project(CharacterSyncPatch patch, UserPermissions pairPermissions, uint ownerEntityId)
    {
        var globalFilters = configService.Current.GlobalModFilter;
        var projected = IsSoundSyncEnabled(pairPermissions, globalFilters)
            ? patch
            : CharacterSyncAlgebra.ClearPatchFields(patch, [PairChangeType.Pulsar]);
        projected = CharacterSyncAlgebra.RemovePatchObjectKinds(projected,
            GetFilteredObjectKinds(globalFilters, ownerEntityId));

        var fileFilters = GetFileFilters(pairPermissions, globalFilters);
        return fileFilters == FileFilter.None
            ? projected
            : CharacterSyncAlgebra.FilterPatchFilePaths(projected, fileFilters,
                static (filters, _, path) => !ShouldFilterPath(path, filters));
    }

    internal bool IsSoundSyncEnabled(UserPermissions permissions)
    {
        return IsSoundSyncEnabled(permissions, configService.Current.GlobalModFilter);
    }

    private static bool IsSoundSyncEnabled(UserPermissions permissions, GlobalModFilter globalFilters)
    {
        return !permissions.IsDisableSounds() && !globalFilters.HasFlag(GlobalModFilter.Sound);
    }

    private IEnumerable<LightlessObjectKind> GetFilteredObjectKinds(GlobalModFilter filters, uint ownerEntityId)
    {
        if (filters.HasFlag(GlobalModFilter.Pets))
        {
            yield return LightlessObjectKind.Pet;
            yield return LightlessObjectKind.Companion;
        }

        if (filters.HasFlag(GlobalModFilter.FashionAccessories))
        {
            yield return LightlessObjectKind.FashionAccessory;
        }

        if (ShouldFilterMinionOrMount(filters, ownerEntityId))
        {
            yield return LightlessObjectKind.MinionOrMount;
        }
    }

    private bool ShouldFilterMinionOrMount(GlobalModFilter filters, uint ownerEntityId)
    {
        bool filterMounts = filters.HasFlag(GlobalModFilter.Mounts);
        bool filterMinions = filters.HasFlag(GlobalModFilter.Minions);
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
        if (!actorObjectService.TryGetOwnedObject(ownerEntityId, LightlessObjectKind.MinionOrMount, out var address,
                out _) ||
            !actorObjectService.TryGetTrackedDescriptor(address, out var descriptor))
        {
            return MinionOrMountKind.Unknown;
        }

        return descriptor.ObjectKind switch
        {
            DalamudObjectKind.Mount => MinionOrMountKind.Mount,
            DalamudObjectKind.Companion => MinionOrMountKind.Minion,
            _ => MinionOrMountKind.Unknown,
        };
    }

    private static FileFilter GetFileFilters(UserPermissions permissions, GlobalModFilter globalFilters)
    {
        var filters = FileFilter.None;
        if (permissions.IsDisableVFX() || globalFilters.HasFlag(GlobalModFilter.Vfx))
            filters |= FileFilter.Vfx;
        if (permissions.IsDisableSounds() || globalFilters.HasFlag(GlobalModFilter.Sound))
            filters |= FileFilter.Sound;
        if (permissions.IsDisableAnimations() || globalFilters.HasFlag(GlobalModFilter.Animations))
            filters |= FileFilter.Animations;
        return filters;
    }

    private static bool ShouldFilterPath(string path, FileFilter filters)
    {
        return (filters.HasFlag(FileFilter.Sound) && AssetPathClassifier.IsSoundPath(path)) ||
               (filters.HasFlag(FileFilter.Animations) &&
                (path.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase) ||
                 path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))) ||
               (filters.HasFlag(FileFilter.Vfx) && AssetPathClassifier.IsVfxPath(path));
    }
}
