using LightlessSync.API.Dto.Files;
using LightlessSync.FileCache;
using LightlessSync.WebAPI.Files.Models;
using System.Net.Http.Json;

namespace LightlessSync.WebAPI.Files
{
    internal sealed class QueuedDownloadRequest
    {
        private readonly Array _payload;

        public QueuedDownloadRequest(IReadOnlyList<DownloadFileTransfer> transfers, bool includeRoutes)
        {
            Origin = transfers[0].DownloadUri;
            _payload = includeRoutes
                ? transfers.Select(static transfer => new QueuedDownloadFileDto
                {
                    Hash = transfer.Hash,
                    RouteHashes = BuildRouteHashes(transfer),
                }).ToArray()
                : transfers.Select(static transfer => transfer.Hash).ToArray();
        }

        public Uri Origin { get; }
        public int Count => _payload.Length;

        public JsonContent CreateContent() => JsonContent.Create(_payload, _payload.GetType());

        private static List<string> BuildRouteHashes(DownloadFileTransfer transfer)
        {
            var routeHashes = new List<string>(transfer.QueueRouteHashes.Count + 1);
            Add(transfer.Hash);
            foreach (var hash in transfer.QueueRouteHashes)
                Add(hash);
            return routeHashes;

            void Add(string? hash)
            {
                if (FileCacheKey.TryNormalizeExactHash(hash, out var normalized) && !routeHashes.Contains(normalized))
                    routeHashes.Add(normalized);
            }
        }
    }
}
