namespace LightlessSync.Utils;

/// <summary> Collects case insensitive game paths without allocating a set for a single path. </summary>
internal struct DistinctGamePaths
{
    private object? _paths;

    public void Add(string path)
    {
        switch (_paths)
        {
            case null:
                _paths = path;
                break;
            case string first when !string.Equals(first, path, StringComparison.OrdinalIgnoreCase):
                _paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first, path };
                break;
            case HashSet<string> aliases:
                aliases.Add(path);
                break;
        }
    }

    public readonly bool HasTexturePath()
    {
        if (_paths is string first)
            return AssetPathClassifier.IsTexturePath(first);
        if (_paths is not HashSet<string> aliases)
            return false;
        foreach (var path in aliases)
            if (AssetPathClassifier.IsTexturePath(path))
                return true;
        return false;
    }

    public readonly string[] ToArray() => _paths switch
    {
        string first => [first],
        HashSet<string> aliases => aliases.ToArray(),
        _ => [],
    };
}
