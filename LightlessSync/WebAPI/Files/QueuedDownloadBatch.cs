using LightlessSync.WebAPI.Files.Models;
using System.Runtime.InteropServices;

namespace LightlessSync.WebAPI.Files
{
    internal sealed record QueuedDownloadBatch(string StatusKey, List<DownloadFileTransfer> Items)
    {
        public static QueuedDownloadBatch[] Create(IReadOnlyList<DownloadFileTransfer> downloads, int maxBatchesPerHost)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchesPerHost, 1);
            if (downloads.Count == 0)
                return [];

            var groups = new OrderedDictionary<(string Host, int Port), List<DownloadFileTransfer>>();
            (string? Url, List<DownloadFileTransfer>? Items) current = default, previous = default;
            foreach (var download in downloads)
            {
                string url = download.QueueDownloadUrl;
                if (current.Items is null || !string.Equals(current.Url, url, StringComparison.Ordinal))
                {
                    if (previous.Items is not null && string.Equals(previous.Url, url, StringComparison.Ordinal))
                    {
                        (current, previous) = (previous, current);
                    }
                    else
                    {
                        Uri uri = download.DownloadUri;
                        var key = (uri.Host, uri.Port);
                        if (!groups.TryGetValue(key, out var items))
                        {
                            items = [];
                            groups.Add(key, items);
                        }
                        if (!ReferenceEquals(items, current.Items))
                            previous = current;
                        current = (url, items);
                    }
                }
                current.Items.Add(download);
            }

            List<QueuedDownloadBatch> result = [];
            foreach (var (origin, items) in groups)
            {
                int chunkSize = (items.Count - 1) / Math.Min(maxBatchesPerHost, items.Count) + 1;
                int batchCount = (items.Count - 1) / chunkSize + 1;
                List<DownloadFileTransfer>[] batches = Balance(items, batchCount, chunkSize);
                for (int index = 0; index < batches.Length; index++)
                    result.Add(new QueuedDownloadBatch($"{origin.Host}:{origin.Port}#{index + 1}", batches[index]));
            }

            return result.ToArray();
        }

        private static List<DownloadFileTransfer>[] Balance(List<DownloadFileTransfer> items, int batchCount, int chunkSize)
        {
            if (batchCount == 1)
                return [items];

            UInt128 originalMaximum = 0;
            UInt128 totalSize = 0;
            ulong largestFile = 0;
            for (int batch = 0; batch < batchCount; batch++)
            {
                UInt128 originalSize = 0;
                int start = batch * chunkSize;
                int end = start + Math.Min(chunkSize, items.Count - start);
                for (int index = start; index < end; index++)
                {
                    ulong size = (ulong)Math.Max(0, items[index].Total);
                    originalSize += size;
                    largestFile = Math.Max(largestFile, size);
                }

                totalSize += originalSize;
                originalMaximum = UInt128.Max(originalMaximum, originalSize);
            }

            List<DownloadFileTransfer>[] batches = new List<DownloadFileTransfer>[batchCount];
            if (originalMaximum > largestFile && (originalMaximum - 1) * (uint)batchCount >= totalSize
                && TryImproveBalance(items, batches, chunkSize, originalMaximum))
                return batches;

            var source = CollectionsMarshal.AsSpan(items);
            for (int index = 0; index < batchCount; index++)
            {
                int start = index * chunkSize;
                var original = source.Slice(start, Math.Min(chunkSize, items.Count - start));
                var batch = batches[index] ??= new(original.Length);
                batch.Clear();
                batch.AddRange(original);
            }

            return batches;
        }

        private static bool TryImproveBalance(List<DownloadFileTransfer> items, List<DownloadFileTransfer>[] batches,
            int chunkSize, UInt128 originalMaximum)
        {
            Span<UInt128> sizes = batches.Length <= 64 ? stackalloc UInt128[batches.Length] : new UInt128[batches.Length];
            sizes.Clear();
            for (int index = 0; index < batches.Length; index++)
                batches[index] = new List<DownloadFileTransfer>(chunkSize);

            foreach (var item in items.OrderByDescending(static item => item.Total)
                         .ThenBy(static item => item.Hash, StringComparer.OrdinalIgnoreCase))
            {
                int next = 0;
                for (int index = 1; index < sizes.Length; index++)
                {
                    if (sizes[index] < sizes[next]
                        || sizes[index] == sizes[next] && batches[index].Count < batches[next].Count)
                        next = index;
                }

                sizes[next] += (ulong)Math.Max(0, item.Total);
                if (sizes[next] >= originalMaximum)
                    return false;

                batches[next].Add(item);
            }

            return true;
        }
    }
}
