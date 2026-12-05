using Microsoft.AspNetCore.Http.Connections;

using LightlessSync.Utils;
using System.Collections.Concurrent;

namespace LightlessSync.LightlessConfiguration.Models;

public enum AuthProvider
{
    SecretKey = 0,
    Discord = 1,
    XIVAuth = 2
}

[Serializable]
public class ServerStorage
{
    private string? _oauthToken;
    private string? _preferredDownloadRegion;
    private string? _preferredGatewayId;

    public string? PreferredDownloadRegionId
    {
        get => Volatile.Read(ref _preferredDownloadRegion);
        set => Volatile.Write(ref _preferredDownloadRegion, string.IsNullOrWhiteSpace(value) ? null : value);
    }

    public SnapshotList<Authentication> Authentications { get; set; } = [];
    public bool FullPause { get; set; } = false;
    public ConcurrentDictionary<int, SecretKey> SecretKeys { get; set; } = [];
    public string ServerName { get; set; } = string.Empty;
    public string ServerUri { get; set; } = string.Empty;
    public bool EnableGateways { get; set; } = true;

    public string? PreferredGatewayId
    {
        get => Volatile.Read(ref _preferredGatewayId);
        set => Volatile.Write(ref _preferredGatewayId, string.IsNullOrWhiteSpace(value) ? null : value);
    }

    public bool UseOAuth2 { get; set; } = false;
    public AuthProvider AuthProvider { get; set; } = AuthProvider.SecretKey;

    public string? OAuthToken
    {
        get => Volatile.Read(ref _oauthToken);
        set => Volatile.Write(ref _oauthToken, value);
    }

    public HttpTransportType HttpTransportType { get; set; } = HttpTransportType.WebSockets;

    public int AddSecretKey(SecretKey key)
    {
        var keys = SecretKeys.Keys;
        var index = keys.Count == 0 ? 0 : keys.Max() + 1;
        while (!SecretKeys.TryAdd(index, key))
            ++index;
        return index;
    }

    internal bool IsCurrentOAuthToken(string? expectedToken)
        => expectedToken is not null
            && ReferenceEquals(Volatile.Read(ref _oauthToken), expectedToken);

    internal bool TryReplaceOAuthToken(string? expectedToken, string? replacementToken)
        => expectedToken is not null
            && ReferenceEquals(Interlocked.CompareExchange(ref _oauthToken, replacementToken, expectedToken), expectedToken);

    internal string? ClearOAuthToken()
        => Interlocked.Exchange(ref _oauthToken, null);
}