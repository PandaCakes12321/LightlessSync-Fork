using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.AspNetCore.Http.Connections;
using System.Security.Cryptography;
using System.Text;

namespace LightlessSync.WebAPI.SignalR;

internal sealed record ConnectionConfigurationSignature(
    int CurrentServerIndex,
    string ServiceUri,
    HttpTransportType TransportType,
    bool EnableGateways,
    bool UseOAuth2,
    string CredentialFingerprint,
    string Uid,
    OAuthMisconfigReason MisconfigReason)
{
    internal string? PreferredGatewayId { get; init; }

    internal static ConnectionConfigurationSignature Create(
        int currentServerIndex,
        ServerStorage server,
        string? credential,
        string? uid,
        OAuthMisconfigReason misconfigReason)
    {
        string serviceUri = ServerConfigurationMaintenance.TryNormalizeServiceUri(server.ServerUri, out string normalizedUri)
            ? normalizedUri
            : server.ServerUri.Trim();

        return new ConnectionConfigurationSignature(
            currentServerIndex,
            serviceUri,
            server.HttpTransportType,
            server.EnableGateways,
            server.UseOAuth2,
            ComputeCredentialFingerprint(credential),
            server.UseOAuth2 ? uid ?? string.Empty : string.Empty,
            server.UseOAuth2 ? misconfigReason : OAuthMisconfigReason.None)
        {
            PreferredGatewayId = server.EnableGateways ? server.PreferredGatewayId : null,
        };
    }

    private static string ComputeCredentialFingerprint(string? credential)
        => string.IsNullOrEmpty(credential)
            ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));
}
