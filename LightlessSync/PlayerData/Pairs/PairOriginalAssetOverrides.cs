
using System.Collections.Frozen;

namespace LightlessSync.PlayerData.Pairs;

public sealed class PairOriginalAssetOverrides
{
    private PairOriginalAssetOverrides(FrozenSet<string> textures, FrozenSet<string> models, long version)
    {
        Textures = textures;
        Models = models;
        Version = version;
    }

    public static PairOriginalAssetOverrides Empty { get; } = new(FrozenSet<string>.Empty, FrozenSet<string>.Empty, 0);
    public FrozenSet<string> Textures { get; }
    public FrozenSet<string> Models { get; }
    public long Version { get; }

    internal PairOriginalAssetOverrides Update(IEnumerable<string> textures, IEnumerable<string> models, bool useOriginal)
    {
        var nextTextures = UpdateHashes(Textures, textures, useOriginal);
        var nextModels = UpdateHashes(Models, models, useOriginal);
        return ReferenceEquals(Textures, nextTextures) && ReferenceEquals(Models, nextModels)
            ? this : new(nextTextures, nextModels, Version + 1);
    }

    private static FrozenSet<string> UpdateHashes(FrozenSet<string> current, IEnumerable<string> hashes, bool useOriginal)
    {
        HashSet<string>? changed = null;
        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
                continue;

            if (changed is null)
            {
                if (current.Contains(hash) == useOriginal)
                    continue;

                changed = new HashSet<string>(current, StringComparer.OrdinalIgnoreCase);
            }

            if (useOriginal)
                changed.Add(hash);
            else
                changed.Remove(hash);
        }

        return changed is null ? current : changed.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }
}
