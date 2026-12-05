using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;

namespace LightlessSync.UI.PairList;

/// <summary> Builds and reuses the ordered member views within one pair list rebuild. </summary>
internal sealed class SyncshellMemberIndex
{
    private readonly Dictionary<string, (List<PairUiEntry> All, IReadOnlyList<PairUiEntry>? Drawn)> _groups = new(StringComparer.Ordinal);
    private readonly Func<PairUiEntry, string> _sortKey;
    private readonly Predicate<PairUiEntry>? _showMember;

    public SyncshellMemberIndex(IEnumerable<PairUiEntry> entries, Func<PairUiEntry, string> sortKey, Predicate<PairUiEntry>? showMember)
    {
        _sortKey = sortKey;
        _showMember = showMember;
        foreach (var entry in entries)
        {
            foreach (var group in entry.Groups)
            {
                if (!_groups.TryGetValue(group.GID, out var members))
                {
                    members = ([], null);
                    _groups.Add(group.GID, members);
                }

                members.All.Add(entry);
            }
        }
    }

    public (IReadOnlyList<PairUiEntry> All, IReadOnlyList<PairUiEntry> Drawn) Get(GroupFullInfoDto group)
    {
        if (!_groups.TryGetValue(group.GID, out var members))
            return ([], []);

        if (members.Drawn is not null)
            return (members.All, members.Drawn);

        var ordered = members.All.OrderByDescending(static entry => entry.IsOnline)
            .ThenBy(entry => SortWeight(entry, group))
            .ThenBy(_sortKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var drawn = PairFolderProjection.FilterOrdered(ordered, _showMember);
        _groups[group.GID] = (ordered, drawn);
        return (ordered, drawn);
    }

    private static int SortWeight(PairUiEntry entry, GroupFullInfoDto group)
    {
        string uid = entry.Ident.UserId;
        if (string.Equals(uid, group.OwnerUID, StringComparison.Ordinal))
            return 0;

        if (group.GroupPairUserInfos.TryGetValue(uid, out var info))
        {
            if (info.IsModerator()) return 1;
            if (info.IsPinned()) return 2;
        }

        return entry.IsVisible ? 3 : 4;
    }
}
