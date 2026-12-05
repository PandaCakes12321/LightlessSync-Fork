using LightlessSync.API.Dto.Files;
using LightlessSync.API.Routes;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Net.Http.Json;

namespace LightlessSync.WebAPI.Files;

internal sealed record FileTransferEndpoint(string? ShardId, string? RegionId, string? RegionName, Uri BaseUri, ImmutableArray<string> Continents);

internal sealed record FileTransferRegion(string Id, string Name);

internal sealed class FileTransferServerList
{
    internal FileTransferConnection Connection { get; }
    internal IReadOnlyList<FileTransferEndpoint> Endpoints { get; }
    internal IReadOnlyList<string> Servers { get; }
    internal IReadOnlyList<FileTransferRegion> Regions { get; }
    internal string? DetectedContinent { get; }
    internal bool SupportsRegionSelection { get; }

    private FileTransferServerList(FileTransferConnection connection, ImmutableArray<FileTransferEndpoint> endpoints, string? continent, bool supportsRegionSelection)
    {
        Connection = connection;
        Endpoints = endpoints;
        Servers = endpoints.Select(endpoint => endpoint.BaseUri.ToString()).Distinct(StringComparer.Ordinal).ToImmutableArray();
        Dictionary<string, FileTransferRegion> regions = new(StringComparer.Ordinal);
        foreach (FileTransferEndpoint endpoint in endpoints)
            if (endpoint.RegionId is { } id && endpoint.RegionName is { } name)
                regions.TryAdd(id, new(id, name));
        Regions = regions.Values.OrderBy(region => region.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(region => region.Id, StringComparer.Ordinal).ToImmutableArray();
        DetectedContinent = continent;
        SupportsRegionSelection = supportsRegionSelection;
    }

    internal static FileTransferServerList FromPlan(FileTransferConnection connection, DownloadPlanDto plan)
        => new(connection, plan.Endpoints.Select(endpoint => new FileTransferEndpoint(endpoint.ShardId, endpoint.RegionId,
            endpoint.RegionName, endpoint.BaseUri, endpoint.Continents.ToImmutableArray())).ToImmutableArray(), plan.DetectedContinent, true);

    internal static FileTransferServerList FromLegacy(FileTransferConnection connection, IEnumerable<string> urls)
        => new(connection, urls.Select(url => FileTransferConnection.ValidateDownloadUri(new Uri(url, UriKind.Absolute)))
            .Distinct().Select(uri => new FileTransferEndpoint(null, null, null, uri, [])).ToImmutableArray(), null, false);
}

internal sealed record FileTransferCatalogSnapshot(
    FileTransferConnection? Connection, FileTransferServerList? Servers, bool IsLoading, string? Error)
{
    internal static FileTransferCatalogSnapshot Disconnected { get; } = new(null, null, false, null);
}

public partial class FileTransferOrchestrator
{
    private readonly Lock _catalogLock = new();
    private CatalogState? _catalogState;

    private sealed class CatalogState
    {
        internal readonly FileTransferConnection Connection;
        internal readonly CancellationTokenSource Lifetime;
        internal FileTransferCatalogSnapshot Snapshot;
        internal Task<FileTransferServerList?> Work = Task.FromResult<FileTransferServerList?>(null);

        internal CatalogState(FileTransferConnection connection)
        {
            Connection = connection;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(connection.Session.Lifetime);
            Snapshot = new(connection, null, false, null);
        }
    }

    internal FileTransferCatalogSnapshot DownloadCatalog
    {
        get
        {
            CatalogState? state = Volatile.Read(ref _catalogState);
            return state is not null && IsCurrentConnection(state.Connection)
                ? Volatile.Read(ref state.Snapshot) : FileTransferCatalogSnapshot.Disconnected;
        }
    }

    internal async Task<FileTransferServerList?> GetDownloadServersAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileTransferConnection connection = GetConnection();
        Task<FileTransferServerList?> work;
        lock (_catalogLock)
        {
            if (_catalogState is not { } state || !ReferenceEquals(state.Connection, connection))
                throw new OperationCanceledException("The file transfer connection changed.");
            work = state.Work;
        }
        FileTransferServerList? servers = await work.WaitAsync(token).ConfigureAwait(false);
        if (!IsCurrentConnection(connection))
            throw new OperationCanceledException("The file transfer connection changed.");
        return servers;
    }

    internal void RefreshDownloadServers()
    {
        lock (_catalogLock)
            if (_catalogState is { Work.IsCompleted: true } state)
                StartCatalogRefresh(state);
    }

    private void SetCatalogConnection(FileTransferConnection? connection)
    {
        CatalogState? previous;
        lock (_catalogLock)
        {
            previous = _catalogState;
            Volatile.Write(ref _catalogState, connection is null ? null : new(connection));
            if (_catalogState is { } state) StartCatalogRefresh(state);
        }
        if (previous is not null) _ = StopCatalogAsync(previous);
    }

    private Task<FileTransferServerList?> StartCatalogRefresh(CatalogState state)
    {
        Volatile.Write(ref state.Snapshot, new(state.Connection, state.Snapshot.Servers, true, null));
        return state.Work = Task.Run(async () =>
        {
            FileTransferServerList? servers = null;
            string? error = null;
            try
            {
                servers = await FetchDownloadServersAsync(state.Connection, state.Lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (state.Lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.LogWarning(ex, "Could not refresh the download server catalog");
            }
            lock (_catalogLock)
            {
                if (ReferenceEquals(state, _catalogState) && !state.Lifetime.IsCancellationRequested)
                {
                    Volatile.Write(ref state.Snapshot, new(state.Connection, servers ?? state.Snapshot.Servers, false, error));
                }
                return state.Snapshot.Servers;
            }
        });
    }

    private async Task StopCatalogAsync(CatalogState state)
    {
        try
        {
            await ShutdownSequence.CancelAndDrainAsync(state.Lifetime, state.Work).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not stop download server discovery");
        }
        finally
        {
            state.Lifetime.Dispose();
        }
    }

    private async Task<FileTransferServerList> FetchDownloadServersAsync(FileTransferConnection connection, CancellationToken token)
    {
        if (connection.Capabilities.DownloadPlanVersion == DownloadPlanDto.ContractVersion)
        {
            using HttpResponseMessage response = await SendRequestAsync(connection, HttpMethod.Get,
                LightlessFiles.ServerFilesDownloadPlanFullPath(connection.FilesServiceUri, GetDownloadFormat(connection)),
                token, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            DownloadPlanDto plan = await ReadDownloadPlanAsync(response, connection, token).ConfigureAwait(false);
            return FileTransferServerList.FromPlan(connection, plan);
        }

        using HttpResponseMessage legacy = await SendRequestAsync(connection, HttpMethod.Get,
            new Uri(connection.FilesServiceUri, "files/downloadServers"), token, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        legacy.EnsureSuccessStatusCode();
        using HttpContent payload = await FileHttpResponseReader.ReadBufferedAsync(legacy, DownloadPlanDto.MaximumBytes, token).ConfigureAwait(false);
        List<string> urls = await payload.ReadFromJsonAsync<List<string>>(token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Download server list cannot be null.");
        return FileTransferServerList.FromLegacy(connection, urls);
    }

    internal static string GetDownloadFormat(FileTransferConnection connection)
        => connection.Capabilities.SupportsAscfDownload ? LightlessFiles.FileFormatAscf : LightlessFiles.FileFormatWrappedLz4;

    internal static async Task<DownloadPlanDto> ReadDownloadPlanAsync(
        HttpResponseMessage response, FileTransferConnection connection, CancellationToken token)
    {
        if (response.IsSuccessStatusCode && !string.Equals(response.Content.Headers.ContentType?.MediaType,
                DownloadPlanDto.MediaType, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Download plan response has an unsupported content type.");
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, connection.Session.Lifetime);
        using FileHttpResponseReader.BufferedContent payload = await FileHttpResponseReader.ReadAsync(response, DownloadPlanDto.MaximumBytes, lifetime.Token).ConfigureAwait(false);
        return DecodeDownloadPlan(payload.Payload, GetDownloadFormat(connection));
    }

    internal static DownloadPlanDto DecodeDownloadPlan(ReadOnlyMemory<byte> payload, string format)
    {
        DownloadPlanDto plan = DownloadPlanDto.Deserialize(payload);
        if (!string.Equals(plan.Format, format, StringComparison.Ordinal))
            throw new InvalidDataException("Download plan uses an unexpected file format.");
        return plan;
    }
}
