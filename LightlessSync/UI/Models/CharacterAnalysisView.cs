using LightlessSync.API.Data.Enum;
using LightlessSync.Services.TextureCompression;
using FileDataEntry = LightlessSync.Services.CharacterAnalyzer.FileDataEntry;

namespace LightlessSync.UI.Models
{
    internal sealed class CharacterAnalysisView
    {
        public static CharacterAnalysisView Empty { get; } = new([]);

        public CharacterAnalysisView(Dictionary<ObjectKind, Dictionary<string, FileDataEntry>> entries)
        {
            Entries = entries;
            var fileTypes = new Dictionary<string, Totals>(StringComparer.Ordinal);
            var objects = new List<ObjectFiles>(entries.Count);
            var models = new Dictionary<string, FileDataEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (kind, files) in entries)
            {
                var groups = files.GroupBy(pair => pair.Value.FileType, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
                    .Select(group => new FileGroup(group, files)).ToArray();
                var objectFiles = new ObjectFiles(kind, groups);
                objects.Add(objectFiles);
                Total += objectFiles.Total;
                foreach (var group in groups)
                {
                    fileTypes[group.Key] = fileTypes.GetValueOrDefault(group.Key) + group.Total;
                    if (group.IsModel)
                        foreach (var row in group.Rows)
                            models.TryAdd(row.Entry.Hash, row.Entry);
                }
            }

            Objects = objects;
            Models = models;
            Breakdown = FormatBreakdown(fileTypes.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        }

        public IReadOnlyDictionary<ObjectKind, Dictionary<string, FileDataEntry>> Entries { get; }
        public IReadOnlyList<ObjectFiles> Objects { get; }
        public IReadOnlyDictionary<string, FileDataEntry> Models { get; }
        public Totals Total { get; }
        public string Breakdown { get; }

        private static string FormatBreakdown(IEnumerable<KeyValuePair<string, Totals>> fileTypes)
            => string.Join(Environment.NewLine, fileTypes.Select(pair =>
                $"{pair.Key}: {pair.Value.Count} files, size: {UiSharedService.ByteToString(pair.Value.OriginalSize)}, compressed: {UiSharedService.ByteToString(pair.Value.CompressedSize)}"));

        internal readonly record struct Totals(int Count, long OriginalSize, long CompressedSize, long Triangles, bool HasPendingSizes)
        {
            public static Totals operator +(Totals left, Totals right)
                => new(left.Count + right.Count, left.OriginalSize + right.OriginalSize,
                    left.CompressedSize + right.CompressedSize, left.Triangles + right.Triangles,
                    left.HasPendingSizes || right.HasPendingSizes);
        }

        internal sealed class ObjectFiles
        {
            public ObjectFiles(ObjectKind kind, FileGroup[] groups)
            {
                Kind = kind;
                Id = kind.ToString();
                foreach (var group in groups)
                    Total += group.Total;

                ModelGroup = Array.Find(groups, group => group.IsModel);
                TextureGroup = Array.Find(groups, group => group.IsTexture);
                OtherGroups = groups.Where(group => !group.IsModel && !group.IsTexture).ToArray();
                Breakdown = FormatBreakdown(groups.Select(group => KeyValuePair.Create(group.Key, group.Total)));
                TabLabel = $"{Id}{(Total.HasPendingSizes ? " (!)" : string.Empty)}###{Id}";
            }

            public ObjectKind Kind { get; }
            public string Id { get; }
            public Totals Total { get; }
            public string Breakdown { get; }
            public string TabLabel { get; }
            public FileGroup? TextureGroup { get; }
            public FileGroup? ModelGroup { get; }
            public IReadOnlyList<FileGroup> OtherGroups { get; }
        }

        internal enum Column
        {
            Default,
            Name,
            Slot,
            Triangles,
            OriginalSize,
            CompressedSize,
            FilePaths,
            GamePaths
        }

        internal readonly record struct RowOrder(Column Column, bool Ascending, string Search);

        internal sealed class FileGroup
        {
            private readonly Dictionary<string, FileDataEntry> _entries;
            private readonly FileRow[] _rows;
            private RowOrder _order;
            private IReadOnlyList<FileRow>? _view;

            public FileGroup(IGrouping<string, KeyValuePair<string, FileDataEntry>> group, Dictionary<string, FileDataEntry> entries)
            {
                _entries = entries;
                Key = group.Key;
                IsModel = string.Equals(Key, "mdl", StringComparison.OrdinalIgnoreCase);
                IsTexture = string.Equals(Key, "tex", StringComparison.Ordinal);
                _rows = IsTexture ? [] : group.Select(pair => new FileRow(pair, IsModel)).ToArray();
                foreach (var (_, entry) in group)
                    Total += new Totals(1, entry.OriginalSize, entry.CompressedSize, entry.Triangles, !entry.IsComputed);

                TabLabel = $"{Key} [{Total.Count}]{(Total.HasPendingSizes ? " (!)" : string.Empty)}###other_{Key}";
            }

            public string Key { get; }
            public bool IsModel { get; }
            public bool IsTexture { get; }
            internal ReadOnlySpan<FileRow> Rows => _rows;
            public Totals Total { get; }
            public string TabLabel { get; }

            public FileDataEntry? Find(string key)
                => _entries.TryGetValue(key, out var item) && string.Equals(Key, item.FileType, StringComparison.Ordinal) ? item : null;

            public IReadOnlyList<FileRow> GetRows(RowOrder order)
            {
                if (_view is not null && _order == order)
                    return _view;

                _order = order;
                string term = order.Search.Trim();
                var rows = term.Length == 0 ? _rows : Array.FindAll(_rows, row => row.Matches(term));
                _view = order.Column switch
                {
                    Column.Name when IsModel => Sort(rows, order, row => row.Name, StringComparer.OrdinalIgnoreCase),
                    Column.Name => Sort(rows, order, row => row.Key, StringComparer.Ordinal),
                    Column.Slot => Sort(rows, order, row => row.Slot, StringComparer.OrdinalIgnoreCase),
                    Column.Triangles => Sort(rows, order, row => row.Entry.Triangles),
                    Column.OriginalSize => Sort(rows, order, row => row.Entry.OriginalSize),
                    Column.CompressedSize => Sort(rows, order, row => row.Entry.CompressedSize),
                    Column.FilePaths => Sort(rows, order, row => row.Entry.FilePaths.Count),
                    Column.GamePaths => Sort(rows, order, row => row.Entry.GamePaths.Count),
                    _ => rows
                };
                return _view;
            }

            private static FileRow[] Sort<T>(FileRow[] rows, RowOrder order, Func<FileRow, T> key, IComparer<T>? comparer = null)
                => (order.Ascending ? rows.OrderBy(key, comparer) : rows.OrderByDescending(key, comparer)).ToArray();
        }

        internal readonly struct FileRow
        {
            public FileRow(KeyValuePair<string, FileDataEntry> pair, bool isModel)
            {
                Key = pair.Key;
                Entry = pair.Value;
                var source = isModel ? Entry.FilePaths.FirstOrDefault() : null;
                Name = string.IsNullOrWhiteSpace(source) ? Entry.Hash : Path.GetFileName(source);
                if (!isModel)
                    return;

                var path = Entry.GamePaths.FirstOrDefault();
                if (string.IsNullOrWhiteSpace(path))
                    path = source;
                (_, Slot) = TextureMetadataHelper.DetermineCategoryAndSlot(path);
            }

            public string Key { get; }
            public FileDataEntry Entry { get; }
            public string Name { get; }
            public string Slot { get; } = string.Empty;

            public bool Matches(string term)
                => Entry.Hash.Contains(term, StringComparison.OrdinalIgnoreCase)
                   || Slot.Contains(term, StringComparison.OrdinalIgnoreCase)
                   || Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                   || ContainsPath(Entry.FilePaths, term)
                   || ContainsPath(Entry.GamePaths, term);

            private static bool ContainsPath(List<string> paths, string term)
            {
                foreach (var path in paths)
                    if (path.Contains(term, StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }
        }
    }
}
