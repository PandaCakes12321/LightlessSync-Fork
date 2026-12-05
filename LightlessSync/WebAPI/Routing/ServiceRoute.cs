using LightlessSync.API.Routing;
using LightlessSync.Services.ServerConfiguration;

namespace LightlessSync.WebAPI.Routing
{
    public sealed record ServiceRoute
    {
        public string ServiceUri { get; }
        public Uri ServiceOrigin { get; }
        public Uri BaseUri { get; }
        public string? GatewayId { get; }
        public string Name { get; }
        public bool IsDirect => GatewayId is null;

        public ServiceRoute(string serviceUri, Uri? baseUri = null, string? gatewayId = null, string name = "Direct")
        {
            if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(serviceUri, out Uri? origin))
                throw new InvalidOperationException("Current server URI is invalid");
            ServiceUri = serviceUri.Trim().TrimEnd('/');
            ServiceOrigin = origin;
            BaseUri = baseUri ?? origin;
            GatewayId = gatewayId;
            Name = name;
        }

        public static ServiceRoute Direct(string serviceUri) => new(serviceUri);

        internal void ValidateService(string serviceUri)
        {
            if (!string.Equals(ServiceUri, serviceUri, StringComparison.OrdinalIgnoreCase)
                && (!ServerConfigurationMaintenance.TryGetHttpBaseUri(serviceUri, out var origin) || origin != ServiceOrigin))
                throw new InvalidOperationException("Authentication route belongs to a different service");
        }

        public Uri ResolveService(Uri uri)
        {
            if (!uri.IsAbsoluteUri)
            {
                uri = new Uri(ServiceOrigin, uri);
                if (!GatewayUri.SameOrigin(uri, ServiceOrigin))
                    throw new InvalidOperationException("Relative service URL changes the request origin");
            }
            return GatewayUri.SameOrigin(ServiceOrigin, uri) ? Rebase(uri) : uri;
        }

        public Uri ResolveFilesServiceBase(Uri advertisedBase) => IsDirect ? advertisedBase : BaseUri;

        public Uri ResolveFileService(Uri uri, Uri advertisedFilesBase)
            => !IsDirect && GatewayUri.SameOrigin(uri, advertisedFilesBase) ? Rebase(uri) : ResolveService(uri);

        private Uri Rebase(Uri uri) => new(BaseUri.GetLeftPart(UriPartial.Authority) + uri.PathAndQuery);
    }
}
