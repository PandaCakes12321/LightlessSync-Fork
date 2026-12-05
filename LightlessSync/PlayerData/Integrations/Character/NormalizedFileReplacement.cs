using LightlessSync.API.Data;
using LightlessSync.PlayerData.Data;
using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// NormalizedFileReplacement makes sure the hash is uppercased, game paths are
/// lowercased, and entries with the same (Hash, FileSwapPath) are merged.
/// </summary>
internal sealed class NormalizedFileReplacement(string hash, string fileSwapPath, ImmutableArray<string> gamePaths)
{
    private static readonly Comparer<NormalizedFileReplacement> _sourceOrder =
        Comparer<NormalizedFileReplacement>.Create(static (left, right) => left.CompareSourceTo(right));
    private static readonly SearchValues<char> NonCanonicalPathCharacters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ\\");

    public string Hash { get; } = hash;
    public string FileSwapPath { get; } = fileSwapPath;
    public ImmutableArray<string> GamePaths { get; } = gamePaths;

    public static ImmutableArray<NormalizedFileReplacement> Normalize(IEnumerable<FileReplacementData> replacements)
    {
        if (replacements is IReadOnlyList<FileReplacementData> materialized &&
            TryUseNormalizedList(materialized, out var canonical))
        {
            return canonical;
        }

        return Merge(replacements.Select(static replacement =>
            Create(replacement.Hash, replacement.FileSwapPath, replacement.GamePaths)));
    }

    public static ImmutableArray<NormalizedFileReplacement> Merge(IEnumerable<NormalizedFileReplacement> replacements)
    {
        Dictionary<(string Hash, string Swap), (NormalizedFileReplacement First, HashSet<string>? Aliases)> groups = [];
        foreach (var replacement in replacements)
        {
            ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(groups,
                (replacement.Hash, replacement.FileSwapPath), out bool exists);
            if (!exists)
            {
                group.First = replacement;
                continue;
            }

            var aliases = group.Aliases ??= new HashSet<string>(group.First.GamePaths, StringComparer.Ordinal);
            foreach (var path in replacement.GamePaths)
                aliases.Add(path);
        }

        if (groups.Count == 0)
            return [];

        var result = new NormalizedFileReplacement[groups.Count];
        int index = 0;
        foreach (var (first, aliases) in groups.Values)
        {
            if (aliases is not null)
            {
                var uniquePaths = aliases.ToArray();
                Array.Sort(uniquePaths, StringComparer.Ordinal);
                result[index++] = new(first.Hash, first.FileSwapPath, ImmutableCollectionsMarshal.AsImmutableArray(uniquePaths));
            }
            else if (HasOrderedUniquePaths(first.GamePaths))
                result[index++] = first;
            else
            {
                var paths = first.GamePaths.ToArray();
                result[index++] = new(first.Hash, first.FileSwapPath, SortUniquePaths(paths, paths.Length));
            }
        }

        Array.Sort(result, _sourceOrder);
        return ImmutableCollectionsMarshal.AsImmutableArray(result);
    }

    public FileReplacementData Export()
    {
        return new FileReplacementData { Hash = Hash, FileSwapPath = FileSwapPath, GamePaths = [.. GamePaths] };
    }

    public static ImmutableArray<NormalizedFileReplacement> FilterGamePaths<TState>(
        ImmutableArray<NormalizedFileReplacement> replacements,
        TState state, Func<TState, NormalizedFileReplacement, string, bool> keepPath)
    {
        ImmutableArray<NormalizedFileReplacement>.Builder? filtered = null;
        ImmutableArray<string>.Builder? paths = null;
        for (int index = 0; index < replacements.Length; index++)
        {
            NormalizedFileReplacement replacement = replacements[index];
            int firstRemoved = 0;
            while (firstRemoved < replacement.GamePaths.Length
                && keepPath(state, replacement, replacement.GamePaths[firstRemoved]))
            {
                firstRemoved++;
            }

            if (replacement.GamePaths.Length > 0 && firstRemoved == replacement.GamePaths.Length)
            {
                filtered?.Add(replacement);
                continue;
            }

            if (filtered is null)
            {
                filtered = ImmutableArray.CreateBuilder<NormalizedFileReplacement>(replacements.Length);
                filtered.AddRange(replacements.AsSpan(0, index));
            }

            if (firstRemoved > 0)
                (paths ??= ImmutableArray.CreateBuilder<string>(replacement.GamePaths.Length))
                    .AddRange(replacement.GamePaths.AsSpan(0, firstRemoved));

            for (int pathIndex = firstRemoved + 1; pathIndex < replacement.GamePaths.Length; pathIndex++)
            {
                string path = replacement.GamePaths[pathIndex];
                if (keepPath(state, replacement, path))
                {
                    paths ??= ImmutableArray.CreateBuilder<string>(replacement.GamePaths.Length);
                    paths.Add(path);
                }
            }

            if (paths is { Count: > 0 })
            {
                filtered.Add(new NormalizedFileReplacement(replacement.Hash, replacement.FileSwapPath,
                    paths.ToImmutable()));
                paths.Clear();
            }
        }

        return filtered?.DrainToImmutable() ?? replacements;
    }

    public bool SemanticallyEquals(NormalizedFileReplacement other)
    {
        return string.Equals(Hash, other.Hash, StringComparison.Ordinal) &&
               string.Equals(FileSwapPath, other.FileSwapPath, StringComparison.Ordinal) &&
               GamePaths.AsSpan().SequenceEqual(other.GamePaths.AsSpan());
    }

    public int CompareSourceTo(NormalizedFileReplacement other)
        => CompareSources((Hash, FileSwapPath), (other.Hash, other.FileSwapPath));

    internal static NormalizedFileReplacement Create(string? hash, string? fileSwapPath, string[]? gamePaths)
    {
        var swap = FileReplacement.NormalizeGamePath(fileSwapPath ?? string.Empty);
        return new NormalizedFileReplacement(
            swap.Length == 0 ? (hash ?? string.Empty).ToUpperInvariant() : string.Empty, swap, CopyOrNormalizeGamePaths(gamePaths));
    }

    private static bool TryUseNormalizedList(IReadOnlyList<FileReplacementData> replacements,
        out ImmutableArray<NormalizedFileReplacement> canonical)
    {
        FileReplacementData? previous = null;
        foreach (var replacement in replacements)
        {
            if (!HasCanonicalIdentity(replacement) ||
                (previous is not null && CompareSources((previous.Hash, previous.FileSwapPath),
                    (replacement.Hash, replacement.FileSwapPath)) >= 0))
            {
                canonical = default;
                return false;
            }

            previous = replacement;
        }

        var builder = ImmutableArray.CreateBuilder<NormalizedFileReplacement>(replacements.Count);
        foreach (var replacement in replacements)
        {
            builder.Add(new NormalizedFileReplacement(replacement.Hash, replacement.FileSwapPath,
                CopyOrNormalizeGamePaths(replacement.GamePaths)));
        }

        canonical = builder.MoveToImmutable();
        return true;
    }

    private static bool HasCanonicalIdentity(FileReplacementData replacement)
    {
        return replacement is { FileSwapPath: { } swap, Hash: { } hash }
            && IsNormalizedLowerPath(swap)
            && (swap.Length == 0 ? IsNormalizedUpper(hash) : hash.Length == 0);
    }

    private static ImmutableArray<string> CopyOrNormalizeGamePaths(string[]? gamePaths)
    {
        if (gamePaths is null)
        {
            return [];
        }

        string? previous = null;
        foreach (var path in gamePaths)
        {
            if (string.IsNullOrEmpty(path) ||
                !IsNormalizedLowerPath(path) ||
                (previous is not null && string.CompareOrdinal(previous, path) >= 0))
            {
                return NormalizeGamePaths(gamePaths);
            }

            previous = path;
        }

        return [.. gamePaths];
    }

    private static int CompareSources((string Hash, string FileSwapPath) left, (string Hash, string FileSwapPath) right)
    {
        var category = (left.FileSwapPath.Length == 0 ? 0 : 1).CompareTo(right.FileSwapPath.Length == 0 ? 0 : 1);
        if (category != 0)
        {
            return category;
        }

        var hash = string.CompareOrdinal(left.Hash, right.Hash);
        return hash != 0 ? hash : string.CompareOrdinal(left.FileSwapPath, right.FileSwapPath);
    }

    private static bool IsNormalizedUpper(string value)
        => !value.AsSpan().ContainsAnyInRange('a', 'z')
            && (Ascii.IsValid(value) || string.Equals(value, value.ToUpperInvariant(), StringComparison.Ordinal));

    private static bool IsNormalizedLowerPath(string value)
        => !value.AsSpan().ContainsAny(NonCanonicalPathCharacters)
            && (Ascii.IsValid(value) || string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal));

    private static bool HasOrderedUniquePaths(ImmutableArray<string> paths)
    {
        for (int i = 1; i < paths.Length; ++i)
            if (string.CompareOrdinal(paths[i - 1], paths[i]) >= 0)
                return false;
        return true;
    }

    private static ImmutableArray<string> NormalizeGamePaths(string[] gamePaths)
    {
        var paths = new string[gamePaths.Length];
        int count = 0;
        foreach (var path in gamePaths)
            if (!string.IsNullOrEmpty(path))
                paths[count++] = FileReplacement.NormalizeGamePath(path);
        return SortUniquePaths(paths, count);
    }

    private static ImmutableArray<string> SortUniquePaths(string[] paths, int count)
    {
        if (count == 0)
            return [];

        Array.Sort(paths, 0, count, StringComparer.Ordinal);
        int uniqueCount = 1;
        for (int i = 1; i < count; ++i)
            if (!string.Equals(paths[i], paths[uniqueCount - 1], StringComparison.Ordinal))
                paths[uniqueCount++] = paths[i];

        if (uniqueCount != paths.Length)
            Array.Resize(ref paths, uniqueCount);
        return ImmutableCollectionsMarshal.AsImmutableArray(paths);
    }
}
