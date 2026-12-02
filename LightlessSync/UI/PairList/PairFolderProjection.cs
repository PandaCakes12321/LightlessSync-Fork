namespace LightlessSync.UI.PairList;

internal static class PairFolderProjection
{
    /// <summary> Selects the drawn members while retaining the complete list's order. </summary>
    public static List<PairUiEntry> FilterOrdered(List<PairUiEntry> members, Predicate<PairUiEntry>? showMember)
    {
        if (showMember is null)
            return members;

        int firstHidden = 0;
        while (firstHidden < members.Count && showMember(members[firstHidden]))
            ++firstHidden;
        if (firstHidden == members.Count)
            return members;

        var drawn = members.GetRange(0, firstHidden);
        for (int i = firstHidden + 1; i < members.Count; ++i)
            if (showMember(members[i]))
                drawn.Add(members[i]);
        return drawn;
    }
}
