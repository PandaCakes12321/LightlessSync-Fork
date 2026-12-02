using LightlessSync.Utils;

namespace LightlessSync.UI.PairList;

/// <summary> Projects pair tag assignments onto the current display entries. </summary>
internal sealed class PairTagMembership
{
    private readonly Dictionary<string, List<PairUiEntry>> _byTag;
    private readonly HashSet<string>? _tagged;

    public PairTagMembership(IReadOnlyCollection<string> tagNames,
        IReadOnlyDictionary<string, SnapshotList<string>> assignments, IEnumerable<PairUiEntry> entries)
    {
        _byTag = new(tagNames.Count, StringComparer.Ordinal);
        foreach (var name in tagNames)
            _byTag.Add(name, []);

        if (assignments.Count == 0)
        {
            Untagged = entries.Where(IsTaggable);
            return;
        }

        List<PairUiEntry> untagged = [];
        foreach (var entry in entries)
        {
            if (!IsTaggable(entry))
                continue;

            string uid = entry.Ident.UserId;
            var tags = assignments.TryGetValue(uid, out var assigned) ? assigned.Snapshot : null;
            if (tags is null || tags.IsEmpty)
            {
                untagged.Add(entry);
                continue;
            }

            (_tagged ??= new(StringComparer.Ordinal)).Add(uid);
            foreach (var tag in tags)
                if (_byTag.TryGetValue(tag, out var members) && (members.Count == 0 || !ReferenceEquals(members[^1], entry)))
                    members.Add(entry);
        }
        Untagged = untagged;
    }

    public IEnumerable<PairUiEntry> Untagged { get; }
    public IReadOnlyList<PairUiEntry> GetMembers(string tag) => _byTag[tag];

    public bool IsTagged(string uid) => _tagged?.Contains(uid) == true;

    private static bool IsTaggable(PairUiEntry entry) => entry.IsDirectlyPaired && !entry.IsOneSided;
}
