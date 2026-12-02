using Dalamud.Utility;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.LightFinder;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Models;
using LightlessSync.UI.PairList;

namespace LightlessSync.UI;

internal partial class CompactUi
{
    #region Folder Building

    private CompactPairList BuildPairList(PairCollectionView pairSnapshot)
    {
        var rows = new List<CompactPairListRow>();
        var filter = _tabMenu.Filter;
        var hasTextFilter = !string.IsNullOrEmpty(filter);
        var config = _configService.Current;
        var showVisibleUsersSeparately = config.ShowVisibleUsersSeparately;
        var showOfflineUsersSeparately = config.ShowOfflineUsersSeparately;
        var showSyncshellOfflineUsersSeparately = config.ShowSyncshellOfflineUsersSeparately;
        var showSyncshellUsersInVisible = config.ShowSyncshellUsersInVisible;
        var showGroupedSyncshellsInAll = config.ShowGroupedSyncshellsInAll;
        var groupUpSyncshells = config.GroupUpSyncshells;
        var showOfflineInCustomFolders = config.ShowOfflineInCustomFolders;
        var sortKey = CreateAlphabeticalSortKey();
        var options = new PairUiEntryBuildOptions(
            config.ShowRecentSoundActivityInPairList);

        var allEntries = _pairUiEntryFactory.BuildCachedEntries(pairSnapshot, options, _pairUiEntries);

        if ((config.ShowLightfinderPlayersInPairList || config.ShowLightfinderSyncshellsInPairList)
            && _broadcastService.IsBroadcasting)
        {
            IReadOnlyList<LightFinderPlayer> nearbyPlayers = config.ShowLightfinderPlayersInPairList
                ? _lightFinderPlayerService.GetNearbyPlayers()
                : [];
            IReadOnlyList<LightFinderNearbySyncshell> nearbySyncshells = config.ShowLightfinderSyncshellsInPairList
                ? _lightFinderSyncshellService.GetNearbySyncshells()
                : [];
            if (nearbyPlayers.Count > 0)
            {
                IReadOnlyList<LightFinderPlayer> filteredNearbyPlayers = hasTextFilter
                    ? nearbyPlayers.Where(player => PassesLightfinderFilter(player, filter)).ToList()
                    : nearbyPlayers;
                AddLightfinderPlayerFolder(rows, filteredNearbyPlayers, nearbyPlayers.Count);
            }

            if (nearbySyncshells.Count > 0)
            {
                IReadOnlyList<LightFinderNearbySyncshell> filteredNearbySyncshells = hasTextFilter
                    ? nearbySyncshells.Where(syncshell => PassesLightfinderFilter(syncshell, filter)).ToList()
                    : nearbySyncshells;
                AddLightfinderSyncshellFolder(rows, filteredNearbySyncshells, nearbySyncshells.Count);
            }
        }

        var groupInfos = pairSnapshot.Groups
            .OrderBy(g => g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pairTags = _tagHandler.GetAllPairTagsSorted();
        Predicate<PairUiEntry>? matchesSearch = hasTextFilter ? entry => PassesFilter(entry, filter) : null;
        if (hasTextFilter && (pairTags.Count != 0 || groupInfos.Count != 0))
        {
            var matchingEntries = new HashSet<PairUiEntry>(allEntries.Where(entry => PassesFilter(entry, filter)),
                ReferenceEqualityComparer.Instance);
            matchesSearch = matchingEntries.Count == allEntries.Count ? null : matchingEntries.Contains;
        }

        SyncshellMemberIndex? syncshellMembers = null;
        var pairTagMembers = new PairTagMembership(pairTags, _serverManager.GetUidServerPairedUserTags(), allEntries);
        var taggedSyncshellIds = BuildTaggedSyncshellIdSet(groupInfos);

        if (showVisibleUsersSeparately)
        {
            var allVisiblePairs = SortVisibleEntries(allEntries.Where(e => FilterVisibleUsers(e, showSyncshellUsersInVisible)), sortKey);
            if (allVisiblePairs.Count > 0)
            {
                var filteredVisiblePairs = PairFolderProjection.FilterOrdered(allVisiblePairs, matchesSearch);
                AddTagFolder(rows, TagHandler.CustomVisibleTag, filteredVisiblePairs, allVisiblePairs, 0);
            }
        }

        var allTemporaryPairs = SortOnlineEntries(allEntries.Where(static entry => entry.IsTemporaryOnly), sortKey);
        if (allTemporaryPairs.Count > 0)
        {
            var filteredTemporaryPairs = PairFolderProjection.FilterOrdered(allTemporaryPairs, matchesSearch);
            AddTagFolder(rows, TagHandler.CustomTemporaryTag, filteredTemporaryPairs, allTemporaryPairs, 0);
        }

        // filter not foldered syncshells
        var syncshellGroups = new List<CompactSyncshellGroup>();
        foreach (var group in groupInfos)
        {
            if (!FilterNotTaggedSyncshells(group, taggedSyncshellIds, showGroupedSyncshellsInAll))
            {
                continue;
            }

            // Always create the folder so empty syncshells remain visible in the UI.
            syncshellGroups.Add(CreateSyncshellGroup(group.Group.GID, group));
        }

        // filter grouped syncshells
        if (groupUpSyncshells)
        {
            AddSyncshellBundle(rows, "__folder_syncshells", string.Empty, syncshellGroups, 0);
        }
        else
        {
            foreach (var group in syncshellGroups)
            {
                AddSyncshellGroup(rows, group, 0);
            }
        }

        // filter tagged pairs
        Predicate<PairUiEntry>? showTaggedMember = !showOfflineInCustomFolders && showOfflineUsersSeparately
            ? entry => MatchesSearch(entry) && (entry.IsOnline || entry.IsPaused)
            : matchesSearch;
        foreach (var tag in pairTags)
        {
            var allTagPairs = SortEntries(pairTagMembers.GetMembers(tag), sortKey);
            var filteredTagPairs = PairFolderProjection.FilterOrdered(allTagPairs, showTaggedMember);
            AddTagFolder(rows, tag, filteredTagPairs, allTagPairs, 0);
        }

        // filter tagged syncshells
        foreach (var tag in _tagHandler.GetAllSyncshellTagsSorted())
        {
            var taggedGroupIds = _tagHandler.GetOtherSyncshellsForTag(tag);
            var taggedSyncshellGroups = new List<CompactSyncshellGroup>();
            foreach (var group in groupInfos)
            {
                if (!taggedGroupIds.Contains(group.Group.GID))
                {
                    continue;
                }

                // Keep tagged syncshells rendered regardless of whether membership info has loaded.
                taggedSyncshellGroups.Add(CreateSyncshellGroup($"tag_{group.Group.GID}", group));
            }

            AddSyncshellBundle(rows, $"__folder_{tag}", tag, taggedSyncshellGroups, 0);
        }

        // filter untagged pairs
        var allUntagged = SortEntries(pairTagMembers.Untagged, sortKey);
        if (allUntagged.Count > 0)
        {
            var drawnUntagged = showOfflineUsersSeparately
                ? SortOnlineEntries(pairTagMembers.Untagged.Where(entry => MatchesSearch(entry) && (entry.IsOnline || entry.IsPaused)), sortKey)
                : PairFolderProjection.FilterOrdered(allUntagged, matchesSearch);
            AddTagFolder(rows, showOfflineUsersSeparately ? TagHandler.CustomOnlineTag : TagHandler.CustomAllTag,
                drawnUntagged, allUntagged, 0);
        }

        if (showOfflineUsersSeparately)
        {
            // Tagged pairs shown offline inside their custom folder must not be duplicated in the global Offline bucket.
            bool NotInCustomFolder(PairUiEntry e) => !showOfflineInCustomFolders || !pairTagMembers.IsTagged(e.Ident.UserId);
            AddOfflineFolder(TagHandler.CustomOfflineTag,
                allEntries.Where(e => FilterOfflineUsers(e, showSyncshellOfflineUsersSeparately) && NotInCustomFolder(e)));

            if (showSyncshellOfflineUsersSeparately)
                AddOfflineFolder(TagHandler.CustomOfflineSyncshellTag, allEntries.Where(FilterOfflineSyncshellUsers));
        }

        var unpairedAllEntries = SortEntries(allEntries.Where(e => e.IsOneSided), sortKey);
        if (unpairedAllEntries.Count > 0)
        {
            var unpairedFiltered = PairFolderProjection.FilterOrdered(unpairedAllEntries, matchesSearch);
            AddTagFolder(rows, TagHandler.CustomUnpairedTag, unpairedFiltered, unpairedAllEntries, 0);
        }

        return ApplyFolderOrder(rows);

        void AddOfflineFolder(string tag, IEnumerable<PairUiEntry> entries)
        {
            var ordered = SortOfflineEntries(entries, sortKey);
            if (ordered.Count != 0)
                AddTagFolder(rows, tag, PairFolderProjection.FilterOrdered(ordered, matchesSearch), ordered, 0);
        }

        bool MatchesSearch(PairUiEntry entry) => matchesSearch is null || matchesSearch(entry);

        bool ShowSyncshellMember(PairUiEntry entry)
            => MatchesSearch(entry)
                && (!showOfflineUsersSeparately || !FilterOfflineUsers(entry, showSyncshellOfflineUsersSeparately))
                && (!showSyncshellOfflineUsersSeparately || !FilterOfflineSyncshellUsers(entry));

        CompactSyncshellGroup CreateSyncshellGroup(string id, GroupFullInfoDto group)
        {
            syncshellMembers ??= new SyncshellMemberIndex(allEntries, sortKey,
                matchesSearch is null && !showOfflineUsersSeparately && !showSyncshellOfflineUsersSeparately
                    ? null : ShowSyncshellMember);
            var (all, drawn) = syncshellMembers.Get(group);
            return new CompactSyncshellGroup(id, group, drawn, all);
        }
    }

    private HashSet<string> BuildTaggedSyncshellIdSet(IEnumerable<GroupFullInfoDto> groups)
    {
        var taggedGroupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (_tagHandler.HasAnySyncshellTag(group.GID))
            {
                taggedGroupIds.Add(group.GID);
            }
        }

        return taggedGroupIds;
    }

    #endregion

    #region Filtering & Sorting

    private static bool PassesFilter(PairUiEntry entry, string filter)
    {
        if (string.IsNullOrEmpty(filter)) return true;

        return entry.AliasOrUid.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrEmpty(entry.Note) && entry.Note.Contains(filter, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(entry.DisplayName) && entry.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    private static bool PassesLightfinderFilter(LightFinderPlayer entry, string filter)
        => entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(entry.World) && entry.World.Contains(filter, StringComparison.OrdinalIgnoreCase));

    private static bool PassesLightfinderFilter(LightFinderNearbySyncshell entry, string filter)
        => entry.Shell.Group.AliasOrGID.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || entry.BroadcasterName.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private Func<PairUiEntry, string> CreateAlphabeticalSortKey()
    {
        var config = _configService.Current;
        var showCharacterName = config.ShowCharacterNameInsteadOfNotesForVisible;
        var preferNotes = config.PreferNotesOverNamesForVisible;
        return entry => AlphabeticalSortKey(entry, showCharacterName, preferNotes);
    }

    private static string AlphabeticalSortKey(
        PairUiEntry entry,
        bool showCharacterName,
        bool preferNotes)
    {
        if (showCharacterName && !string.IsNullOrEmpty(entry.DisplayName))
        {
            return preferNotes && !string.IsNullOrEmpty(entry.Note)
                ? entry.Note
                : entry.DisplayName;
        }

        return !string.IsNullOrEmpty(entry.Note) ? entry.Note : (entry.AliasOrUid ?? string.Empty);
    }

    private static bool FilterVisibleUsers(PairUiEntry entry, bool showSyncshellUsersInVisible)
        => entry.IsVisible && entry.IsOnline && (entry.IsTemporaryOnly || showSyncshellUsersInVisible || entry.IsDirectlyPaired);

    private static bool FilterNotTaggedSyncshells(
        GroupFullInfoDto group,
        IReadOnlySet<string> taggedGroupIds,
        bool showGroupedSyncshellsInAll)
        => !taggedGroupIds.Contains(group.GID) || showGroupedSyncshellsInAll;

    private static bool FilterOfflineUsers(PairUiEntry entry, bool showSyncshellOfflineUsersSeparately)
    {
        var groups = entry.DisplayEntry.Groups;
        var includeDirect = showSyncshellOfflineUsersSeparately ? entry.IsDirectlyPaired : true;
        var includeGroup = !entry.IsOneSided || groups.Count != 0;
        return includeDirect && includeGroup && !entry.IsOnline && !entry.IsPaused;
    }

    private static bool FilterOfflineSyncshellUsers(PairUiEntry entry) => !entry.IsDirectlyPaired && !entry.IsOnline && !entry.IsPaused;

    private static List<PairUiEntry> SortEntries(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(e => e.IsVisible)
            .ThenByDescending(e => e.IsOnline)
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<PairUiEntry> SortVisibleEntries(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        var sortMode = _configService.Current.VisiblePairSortMode;
        if (!_configService.Current.ShowRecentSoundActivityInPairList
            && sortMode == VisiblePairSortMode.RecentSoundActivity)
        {
            sortMode = VisiblePairSortMode.Alphabetical;
        }

        return sortMode switch
        {
            VisiblePairSortMode.VramUsage =>
                SortByMetric(entries, x => _pairUiEntryFactory.GetPerformance(x).State.Vram.ApproximateVramBytes, sortKey),

            VisiblePairSortMode.EffectiveVramUsage =>
                SortByMetric(entries, x => _pairUiEntryFactory.GetPerformance(x).State.Vram.GetVramUsage(preferEffective: true).Bytes, sortKey),

            VisiblePairSortMode.TriangleCount =>
                SortByMetric(entries, x => _pairUiEntryFactory.GetPerformance(x).State.Triangles?.Active ?? -1, sortKey),

            VisiblePairSortMode.Alphabetical => SortAlphabetically(entries, descending: false, sortKey),
            VisiblePairSortMode.AlphhabeticalDecending => SortAlphabetically(entries, descending: true, sortKey),

            VisiblePairSortMode.PreferredDirectPairs =>
                SortByPreferred(entries, sortKey).ToList(),

            VisiblePairSortMode.RecentSoundActivity =>
                SortByRecentSoundActivity(entries, sortKey),

            _ =>
                SortEntries(entries, sortKey),
        };
    }

    private List<PairUiEntry> SortOnlineEntries(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        var sortMode = _configService.Current.OnlinePairSortMode;
        if (!_configService.Current.ShowRecentSoundActivityInPairList
            && sortMode == OnlinePairSortMode.RecentSoundActivity)
        {
            sortMode = OnlinePairSortMode.Alphabetical;
        }

        return sortMode switch
        {
            OnlinePairSortMode.Alphabetical => SortAlphabetically(entries, descending: false, sortKey),
            OnlinePairSortMode.AlphhabeticalDecending => SortAlphabetically(entries, descending: true, sortKey),
            OnlinePairSortMode.PreferredDirectPairs => SortByPreferred(entries, sortKey).ToList(),
            OnlinePairSortMode.PreferredNotes => SortByNotes(entries, sortKey).ToList(),
            OnlinePairSortMode.RecentSoundActivity => SortByRecentSoundActivity(entries, sortKey),
            _ => SortEntries(entries, sortKey),
        };
    }

    private List<PairUiEntry> SortOfflineEntries(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return _configService.Current.OfflinePairSortMode switch
        {
            OfflinePairSortMode.Alphabetical => SortAlphabetically(entries, descending: false, sortKey),
            OfflinePairSortMode.AlphabeticalDescending => SortAlphabetically(entries, descending: true, sortKey),
            OfflinePairSortMode.PreferredDirectPairs => SortByPreferred(entries, sortKey).ToList(),
            OfflinePairSortMode.PerferredNotes => SortByNotes(entries, sortKey).ToList(),
            _ => SortEntries(entries, sortKey),
        };
    }

    private static List<PairUiEntry> SortAlphabetically(
        IEnumerable<PairUiEntry> entries,
        bool descending,
        Func<PairUiEntry, string> sortKey)
    {
        return descending
            ? entries.OrderByDescending(sortKey, StringComparer.OrdinalIgnoreCase).ToList()
            : entries.OrderBy(sortKey, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<PairUiEntry> SortByMetric(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, long> selector,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(selector)
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<PairUiEntry> SortByPreferred(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(entry => entry.IsDirectlyPaired && entry.SelfPermissions.IsSticky())
            .ThenByDescending(entry => entry.IsDirectlyPaired)
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<PairUiEntry> SortByNotes(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(entry => !entry.Note.IsNullOrEmpty())
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase);
    }

    private static List<PairUiEntry> SortByRecentSoundActivity(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, string> sortKey)
    {
        return entries
            .OrderByDescending(entry => entry.LastSoundActivityAt.HasValue)
            .ThenByDescending(entry => entry.IsOnline)
            .ThenBy(sortKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    #endregion
}
