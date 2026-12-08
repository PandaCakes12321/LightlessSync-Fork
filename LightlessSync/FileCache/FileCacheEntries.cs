namespace LightlessSync.FileCache;

internal readonly struct FileCacheEntries
{
    private readonly FileCacheEntity? _single;
    private readonly FileCacheEntity[]? _multiple;

    private FileCacheEntries(FileCacheEntity? single, FileCacheEntity[]? multiple)
    {
        _single = single;
        _multiple = multiple;
    }

    public int Count => _multiple?.Length ?? (_single is null ? 0 : 1);

    public bool IsEmpty => _single is null && _multiple is null;

    public FileCacheEntity this[int index] => _multiple is not null
        ? _multiple[index]
        : index == 0 && _single is not null
            ? _single
            : throw new ArgumentOutOfRangeException(nameof(index));

    public static FileCacheEntries FromSingle(FileCacheEntity entry)
        => new(entry, null);

    public static FileCacheEntries FromMultiple(FileCacheEntity[] entries)
        => new(null, entries);

    public int IndexOf(FileCacheEntity entry)
    {
        if (_multiple is not { } current)
            return ReferenceEquals(_single, entry) ? 0 : -1;

        for (int index = 0; index < current.Length; index++)
        {
            if (ReferenceEquals(current[index], entry))
                return index;
        }

        return -1;
    }

    public FileCacheEntries Append(FileCacheEntity entry)
    {
        if (_multiple is not { } current)
            return FromMultiple([_single!, entry]);

        var entries = new FileCacheEntity[current.Length + 1];
        current.CopyTo(entries, 0);
        entries[^1] = entry;
        return FromMultiple(entries);
    }

    public FileCacheEntries Replace(FileCacheEntity oldEntry, FileCacheEntity newEntry)
    {
        if (_multiple is not { } current)
            return FromSingle(newEntry);

        var entries = (FileCacheEntity[])current.Clone();
        entries[IndexOf(oldEntry)] = newEntry;
        return FromMultiple(entries);
    }

    public FileCacheEntries RemoveAt(int index)
    {
        if (_multiple is not { } current)
            return default;
        if (current.Length == 2)
            return FromSingle(current[1 - index]);

        var entries = new FileCacheEntity[current.Length - 1];
        current.AsSpan(0, index).CopyTo(entries);
        current.AsSpan(index + 1).CopyTo(entries.AsSpan(index));
        return FromMultiple(entries);
    }

    public Enumerator GetEnumerator()
        => new(this);

    internal struct Enumerator(FileCacheEntries entries)
    {
        private int _index = -1;

        public readonly FileCacheEntity Current
            => entries._multiple is { } multiple ? multiple[_index] : entries._single!;

        public bool MoveNext()
        {
            if (_index + 1 >= entries.Count)
                return false;
            _index++;
            return true;
        }
    }
}
