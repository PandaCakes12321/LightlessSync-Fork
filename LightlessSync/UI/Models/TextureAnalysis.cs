using LightlessSync.API.Data.Enum;
using LightlessSync.Services;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;

namespace LightlessSync.UI.Models
{
    internal sealed class TextureAnalysis
    {
        private readonly Dictionary<ObjectKind, ObjectTextures> _objects;
        private Filter _filter;
        private View? _view;

        public TextureAnalysis(IReadOnlyList<TextureRow> rows)
        {
            Rows = rows;
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var compressible = new Dictionary<string, TextureRow>(CachePathUtils.LocalPathComparer);
            foreach (var row in rows)
            {
                keys.Add(row.Key);
                if (!row.IsAlreadyCompressed)
                    compressible.TryAdd(row.PrimaryFilePath, row);
            }
            ValidKeys = keys;
            CompressibleFiles = compressible;
            _objects = rows.GroupBy(row => row.ObjectKind)
                .ToDictionary(group => group.Key, group => new ObjectTextures(group.ToArray()));
        }

        public IReadOnlyList<TextureRow> Rows { get; }
        public IReadOnlySet<string> ValidKeys { get; }
        public IReadOnlyDictionary<string, TextureRow> CompressibleFiles { get; }

        public static TextureAnalysis Build(
            IReadOnlyDictionary<ObjectKind, Dictionary<string, CharacterAnalyzer.FileDataEntry>> analysis,
            TextureMetadataHelper metadata, CancellationToken token)
        {
            List<TextureRow> rows = [];
            foreach (var (objectKind, entries) in analysis)
            {
                foreach (var entry in entries.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if (!string.Equals(entry.FileType, "tex", StringComparison.Ordinal) || entry.FilePaths.Count == 0)
                        continue;

                    var mapKind = DetermineMapKind(entry, metadata);
                    rows.Add(new TextureRow(objectKind, entry, mapKind));
                }
            }

            rows.Sort(static (left, right) =>
            {
                int order = left.ObjectKind.CompareTo(right.ObjectKind);
                if (order != 0)
                    return order;

                order = string.Compare(left.Slot, right.Slot, StringComparison.OrdinalIgnoreCase);
                return order != 0 ? order : string.Compare(left.DisplayName, right.DisplayName, StringComparison.OrdinalIgnoreCase);
            });
            return new TextureAnalysis(rows);
        }

        private static TextureMapKind DetermineMapKind(CharacterAnalyzer.FileDataEntry entry, TextureMetadataHelper metadata)
        {
            var lookup = metadata.ForTexture(entry.FilePaths[0]);
            var detected = TextureMapKind.Unknown;
            foreach (var path in entry.GamePaths)
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                var kind = lookup.DetermineMapKind(path);
                if (kind == TextureMapKind.Unknown)
                    continue;

                if (detected != TextureMapKind.Unknown && detected != kind)
                    return TextureMapKind.Unknown;

                detected = kind;
            }

            var first = entry.GamePaths.FirstOrDefault();
            return detected == TextureMapKind.Unknown && string.IsNullOrWhiteSpace(first)
                ? lookup.DetermineMapKind(first)
                : detected;
        }

        public View GetView(Filter filter)
        {
            if (_view is null || _filter != filter)
            {
                var source = _objects.GetValueOrDefault(filter.ObjectKind) ?? ObjectTextures.Empty;
                _view = new View(source, filter);
                _filter = filter;
            }

            return _view;
        }

        internal readonly record struct Filter(ObjectKind ObjectKind, TextureUsageCategory? Category, string Slot,
            TextureMapKind? Map, TextureCompressionTarget? Target, string Search);

        internal enum SizeColumn
        {
            None,
            Original,
            Compressed
        }

        internal readonly record struct Order(TextureFormatSortMode Format, SizeColumn Size, bool Descending);

        internal sealed class ObjectTextures(IReadOnlyList<TextureRow> rows)
        {
            internal static ObjectTextures Empty { get; } = new([]);

            public IReadOnlyList<TextureRow> Rows { get; } = rows;
            public TextureUsageCategory[] Categories { get; } = rows.Select(row => row.Category).Distinct()
                .OrderBy(category => category.ToString(), StringComparer.Ordinal).ToArray();
            public string[] Slots { get; } = rows.Select(row => row.Slot).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(slot => slot, StringComparer.OrdinalIgnoreCase).ToArray();
            public TextureMapKind[] Maps { get; } = rows.Select(row => row.MapKind).Distinct()
                .OrderBy(map => map.ToString(), StringComparer.Ordinal).ToArray();
            public long OriginalSize { get; } = rows.Sum(row => row.OriginalSize);
            public long CompressedSize { get; } = rows.Sum(row => row.CompressedSize);
        }

        internal sealed class View
        {
            private readonly Dictionary<string, TextureRow> _rowsByKey = new(StringComparer.Ordinal);
            private Order _order;
            private IReadOnlyList<TextureRow>? _ordered;

            public View(ObjectTextures source, Filter filter)
            {
                Source = source;
                List<TextureRow> selected = [];
                var term = filter.Search.Trim();
                bool filterSlot = !string.Equals(filter.Slot, "All", StringComparison.Ordinal);
                foreach (var row in source.Rows)
                {
                    if (filter.Category is { } category && row.Category != category
                        || filterSlot && !string.Equals(row.Slot, filter.Slot, StringComparison.OrdinalIgnoreCase)
                        || filter.Map is { } map && row.MapKind != map
                        || filter.Target is { } target && (row.CurrentTarget ?? row.SuggestedTarget) != target)
                        continue;

                    if (term.Length != 0 && !row.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                        && !row.PrimaryGamePath.Contains(term, StringComparison.OrdinalIgnoreCase)
                        && !row.Hash.Contains(term, StringComparison.OrdinalIgnoreCase))
                        continue;

                    selected.Add(row);
                    _rowsByKey.TryAdd(row.Key, row);
                    OriginalSize = checked(OriginalSize + row.OriginalSize);
                    CompressedSize = checked(CompressedSize + row.CompressedSize);
                }

                Rows = selected;
            }

            public ObjectTextures Source { get; }
            public IReadOnlyList<TextureRow> Rows { get; }
            public long OriginalSize { get; }
            public long CompressedSize { get; }

            public TextureRow? Find(string key) => _rowsByKey.GetValueOrDefault(key);

            public IReadOnlyList<TextureRow> GetOrderedRows(Order order)
            {
                if (_ordered is not null && _order == order)
                    return _ordered;

                IOrderedEnumerable<TextureRow>? sorted = null;
                if (order.Format != TextureFormatSortMode.None)
                {
                    bool compressedFirst = order.Format == TextureFormatSortMode.CompressedFirst;
                    sorted = Rows.OrderBy(row => row.IsAlreadyCompressed != compressedFirst);
                }

                if (order.Size != SizeColumn.None)
                {
                    Func<TextureRow, long> size = order.Size == SizeColumn.Original
                        ? static row => row.OriginalSize : static row => row.CompressedSize;
                    if (sorted is null)
                        sorted = order.Descending ? Rows.OrderByDescending(size) : Rows.OrderBy(size);
                    else
                        sorted = order.Descending ? sorted.ThenByDescending(size) : sorted.ThenBy(size);
                }

                _ordered = sorted?.ToArray() ?? Rows;
                _order = order;
                return _ordered;
            }
        }
    }

    internal sealed class TextureRow
    {
        internal TextureRow(ObjectKind kind, CharacterAnalyzer.FileDataEntry entry, TextureMapKind mapKind)
        {
            ObjectKind = kind;
            PrimaryFilePath = entry.FilePaths[0];
            DuplicateFilePaths = entry.FilePaths.Skip(1).ToArray();
            GamePaths = entry.GamePaths.ToArray();
            PrimaryGamePath = GamePaths.FirstOrDefault() ?? string.Empty;
            DisplayName = Path.GetFileName(PrimaryFilePath);
            Key = $"{kind}|{PrimaryFilePath}".ToLowerInvariant();
            Hash = entry.Hash;
            OriginalSize = entry.OriginalSize;
            CompressedSize = entry.CompressedSize;
            Format = entry.Format.Value;
            MapKind = mapKind;

            var classificationPath = PrimaryGamePath.Length == 0 ? PrimaryFilePath : PrimaryGamePath;
            (Category, Slot) = TextureMetadataHelper.DetermineCategoryAndSlot(classificationPath);
            var suggestion = TextureMetadataHelper.GetSuggestedTarget(Format, mapKind, classificationPath, out var current);
            CurrentTarget = current;
            SuggestedTarget = suggestion?.Target;
            SuggestionReason = suggestion?.Reason;
        }

        public ObjectKind ObjectKind { get; }
        public string PrimaryFilePath { get; }
        public IReadOnlyList<string> DuplicateFilePaths { get; }
        public IReadOnlyList<string> GamePaths { get; }
        public string PrimaryGamePath { get; }
        public string Format { get; }
        public TextureMapKind MapKind { get; }
        public TextureUsageCategory Category { get; }
        public string Slot { get; }
        public string DisplayName { get; }
        public TextureCompressionTarget? CurrentTarget { get; }
        public TextureCompressionTarget? SuggestedTarget { get; }
        public string? SuggestionReason { get; }
        public string Key { get; }
        public string Hash { get; }
        public long OriginalSize { get; }
        public long CompressedSize { get; }
        public bool IsComputed => OriginalSize > 0 && CompressedSize > 0;
        public bool IsAlreadyCompressed => CurrentTarget.HasValue;
    }
}
