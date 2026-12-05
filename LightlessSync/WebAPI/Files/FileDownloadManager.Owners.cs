using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager
{
    private readonly Lock _ownerDownloadsLock = new();
    private readonly Dictionary<string, OwnerDownloadState> _ownerDownloads = new(StringComparer.Ordinal);

    public bool IsDownloadingFor(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return false;

        lock (_ownerDownloadsLock)
            return _ownerDownloads.ContainsKey(ownerKey);
    }

    public int GetPendingDownloadCount(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return 0;

        lock (_ownerDownloadsLock)
            return _ownerDownloads.TryGetValue(ownerKey, out var state) ? state.PendingDownloadCount : 0;
    }

    internal DownloadStateSignal.Observation ObserveDownloadState(string? ownerKey)
        => ObserveOwnerDownloads(ownerKey, _orchestrator.CurrentConnection) ?? DownloadState.Observe();

    private DownloadStateSignal.Observation? ObserveOwnerDownloads(string? ownerKey, FileTransferConnection? connection)
    {
        if (connection is null || string.IsNullOrWhiteSpace(ownerKey))
            return null;

        lock (_ownerDownloadsLock)
        {
            if (_ownerDownloads.TryGetValue(ownerKey, out var state))
                foreach (var session in state.Sessions)
                    if (CanSupplyOwnerRoutes(session, connection))
                        return state.Observe(_time);
        }

        return null;
    }

    private DownloadStateSignal.Observation? ReuseOwnerTransfers(string? ownerKey, List<string> missingHashes,
        List<DownloadFileTransfer> knownTransfers, IReadOnlyDictionary<string, DownloadAssetRequest> assets,
        FileTransferConnection connection, bool supportsMipRanges)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return null;

        lock (_ownerDownloadsLock)
        {
            if (!_ownerDownloads.TryGetValue(ownerKey, out var state))
                return null;

            var routes = missingHashes.Count > 1 ? state.GetRouteIndex(connection) : null;
            var remaining = 0;
            for (var i = 0; i < missingHashes.Count; i++)
            {
                var hash = missingHashes[i];
                if (state.FindTransfer(hash, assets[hash], connection, routes, supportsMipRanges) is { } transfer)
                {
                    knownTransfers.Add(transfer);
                    continue;
                }

                if (remaining != i)
                    missingHashes[remaining] = hash;
                remaining++;
            }

            var hits = missingHashes.Count - remaining;
            if (hits == 0)
                return null;

            missingHashes.RemoveRange(remaining, hits);
            Interlocked.Add(ref _ownerTransferReuseHits, hits);
            return remaining == 0 && knownTransfers.Count == hits ? state.Observe(_time) : null;
        }
    }

    private void TrackSessionForOwner(DownloadSession session)
    {
        if (string.IsNullOrWhiteSpace(session.OwnerUid))
            return;

        lock (_ownerDownloadsLock)
        {
            if (!_ownerDownloads.TryGetValue(session.OwnerUid, out var state))
                _ownerDownloads[session.OwnerUid] = state = new();

            state.Add(session);
            session.OwnerState = state;
        }
    }

    private void UntrackSessionForOwner(DownloadSession session)
    {
        if (Interlocked.Exchange(ref session.OwnerState, null) is not { } state)
            return;

        DownloadStateSignal? progress;
        lock (_ownerDownloadsLock)
        {
            state.Remove(session);
            if (state.Sessions.Count == 0)
                _ownerDownloads.Remove(session.OwnerUid!);
            progress = state.Progress;
        }

        progress?.Publish();
    }

    private static bool CanSupplyOwnerRoutes(DownloadSession session, FileTransferConnection connection)
        => ReferenceEquals(session.Connection, connection) && !session.CancellationToken.IsCancellationRequested;

    private sealed class OwnerDownloadState
    {
        private (FileTransferConnection Connection, Dictionary<string, OwnerRoute> Routes)? _routeIndex;
        public readonly List<DownloadSession> Sessions = [];
        public int PendingDownloadCount { get; private set; }
        public volatile DownloadStateSignal? Progress;

        public void Add(DownloadSession session)
        {
            Sessions.Add(session);
            PendingDownloadCount += session.Downloads.Count;
            _routeIndex = null;
        }

        public void Remove(DownloadSession session)
        {
            Sessions.Remove(session);
            PendingDownloadCount -= session.Downloads.Count;
            _routeIndex = null;
        }

        public DownloadStateSignal.Observation Observe(TimeProvider time)
            => (Progress ??= new(time)).Observe();

        public Dictionary<string, OwnerRoute>? GetRouteIndex(FileTransferConnection connection)
        {
            if (Sessions.Count == 1)
                return null;
            if (_routeIndex is { } cached && ReferenceEquals(cached.Connection, connection))
                return cached.Routes;

            Dictionary<string, OwnerRoute> routes = new(Sessions[0].Downloads.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var session in Sessions)
                if (CanSupplyOwnerRoutes(session, connection))
                    foreach (var (hash, download) in session.Downloads)
                        routes.TryAdd(hash, new(session, download.Transfer));

            _routeIndex = (connection, routes);
            return routes;
        }

        public DownloadFileTransfer? FindTransfer(string hash, DownloadAssetRequest asset, FileTransferConnection connection,
            Dictionary<string, OwnerRoute>? routes, bool supportsMipRanges)
        {
            if (routes is not null)
            {
                if (!routes.TryGetValue(hash, out var route))
                    return null;
                if (CanSupplyOwnerRoutes(route.Session, connection) && CanReuseMetadata(asset, route.Transfer, supportsMipRanges))
                    return route.Transfer;
            }

            foreach (var session in Sessions)
                if (CanSupplyOwnerRoutes(session, connection) && session.Downloads.TryGetValue(hash, out var download)
                    && CanReuseMetadata(asset, download.Transfer, supportsMipRanges))
                    return download.Transfer;

            return null;
        }
    }

    private readonly record struct OwnerRoute(DownloadSession Session, DownloadFileTransfer Transfer);
}
