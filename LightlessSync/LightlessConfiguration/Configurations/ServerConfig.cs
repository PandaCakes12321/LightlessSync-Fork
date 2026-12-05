using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightlessSync.LightlessConfiguration.Configurations;

[Serializable]
public class ServerConfig : ILightlessConfiguration, IJsonOnDeserialized
{
    public int CurrentServer { get; set; } = 0;

    public SnapshotList<ServerStorage> ServerStorage { get; set; } = new()
    {
        { new ServerStorage() { ServerName = ApiController.MainServer, ServerUri = ApiController.MainServiceUri, UseOAuth2 = true, AuthProvider = AuthProvider.Discord } },
    };

    public bool SendCensusData { get; set; } = false;
    public bool ShownCensusPopup { get; set; } = false;

    public int Version { get; set; } = 4;

    /// <inheritdoc />
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (ServerStorage is null || ServerStorage.Any(server => server is null
                || server.Authentications is null || server.SecretKeys is null
                || server.Authentications.Any(authentication => authentication is null)
                || server.SecretKeys.Values.Any(key => key is null)))
        {
            throw new JsonException("Server configuration contains null service, authentication or secret key collections or entries.");
        }
    }
}