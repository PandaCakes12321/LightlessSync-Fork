using LightlessSync.API.Dto.Files;

namespace LightlessSync.WebAPI.Files;

internal sealed class DownloadRoutingContext
{
    private readonly Dictionary<string, OriginHints> _origins = new(StringComparer.OrdinalIgnoreCase);

    private sealed class OriginHints(string shardId)
    {
        internal string? ShardId = shardId;
        internal string? Region;
        internal HashSet<string>? OtherRegions;
        internal bool HasContinentHint;
    }

    public DownloadRoutingContext(DownloadPlanDto plan)
    {
        string continent = plan.DetectedContinent;
        bool hasKnownContinent = !string.IsNullOrWhiteSpace(continent) && !string.Equals(continent, "*", StringComparison.Ordinal);
        foreach (DownloadEndpointDto endpoint in plan.Endpoints)
        {
            string origin = endpoint.BaseUri.GetLeftPart(UriPartial.Authority);
            if (!_origins.TryGetValue(origin, out OriginHints? hints))
            {
                hints = new(endpoint.ShardId);
                _origins.Add(origin, hints);
            }
            else if (!string.Equals(hints.ShardId, endpoint.ShardId, StringComparison.Ordinal))
            {
                hints.ShardId = null;
            }

            if (endpoint.RegionId is { } region)
            {
                if (hints.Region is null)
                    hints.Region = region;
                else if (!string.Equals(hints.Region, region, StringComparison.Ordinal))
                    (hints.OtherRegions ??= new(StringComparer.Ordinal)).Add(region);
            }
            if (hasKnownContinent && !hints.HasContinentHint)
                hints.HasContinentHint = endpoint.Continents.Contains(continent, StringComparer.OrdinalIgnoreCase);
        }
    }

    public bool IsPreferred(string origin, string? region)
        => region is not null && _origins.TryGetValue(origin, out OriginHints? hints)
            && (string.Equals(hints.Region, region, StringComparison.Ordinal) || hints.OtherRegions?.Contains(region) == true);

    public bool HasContinentHint(string origin)
        => _origins.TryGetValue(origin, out OriginHints? hints) && hints.HasContinentHint;

    public bool SharesShard(string first, string second)
        => string.Equals(first, second, StringComparison.OrdinalIgnoreCase)
            || GetShard(first) is { } shard && string.Equals(shard, GetShard(second), StringComparison.Ordinal);

    public IEnumerable<string> GetAliases(string origin)
    {
        if (GetShard(origin) is not { } shard) yield break;
        foreach (var (other, hints) in _origins)
            if (string.Equals(shard, hints.ShardId, StringComparison.Ordinal)
                && !string.Equals(origin, other, StringComparison.OrdinalIgnoreCase))
                yield return other;
    }

    private string? GetShard(string origin)
        => _origins.TryGetValue(origin, out OriginHints? hints) ? hints.ShardId : null;
}

internal sealed record DownloadMetadataResponse(List<DownloadFileDto> Files, DownloadRoutingContext? Routing)
{
    internal IReadOnlyDictionary<string, TaskCompletionSource<DownloadDerivedRoute?>>? PendingRoutes { get; init; }
}

internal sealed record DownloadDerivedRoute(DownloadFileDerivedDto? File, DownloadRoutingContext? Routing)
{
    internal static readonly DownloadDerivedRoute Unavailable = new(null, null);
}
