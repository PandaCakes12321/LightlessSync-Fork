using LightlessSync.API.Routing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LightlessSync.WebAPI.Routing
{
    internal sealed record GatewayService(Uri ServiceUri, Uri[] Directories,
        IReadOnlyDictionary<string, string> PublicKeys)
    {
        internal GatewayService(Uri serviceUri, GatewayEndpoint[] gateways)
            : this(serviceUri, [], new Dictionary<string, string>())
        {
            GatewayDirectory.ValidateEndpoints(serviceUri, gateways);
            Gateways = gateways;
        }

        internal GatewayEndpoint[] Gateways { get; } = [];
    }

    internal sealed class GatewayDiscovery
    {
        private readonly GatewayService _service;
        private readonly HttpClient _http;
        private readonly TimeProvider _time;
        private string? _verifiedDocument;
        private GatewayManifest? _manifest;
        private DateTimeOffset _checkedAt;

        internal GatewayDiscovery(GatewayService service, HttpClient http, TimeProvider? time = null)
        {
            if (!GatewayUri.TryNormalize(service.ServiceUri, out _) || service.Directories.Length > 4
                || (service.Directories.Length == 0 && service.Gateways.Length == 0)
                || service.Directories.Any(uri => !uri.IsAbsoluteUri
                || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
                || (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                    && (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) || !uri.IsLoopback))))
                throw new InvalidDataException("Gateway discovery URLs are invalid");
            _service = service;
            _http = http;
            _time = time ?? TimeProvider.System;
        }

        internal async Task RefreshAsync(CancellationToken cancellationToken)
        {
            if (_service.Gateways.Length != 0 || _time.GetUtcNow() - _checkedAt < TimeSpan.FromMinutes(5))
                return;
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            string?[] documents = await Task.WhenAll(_service.Directories.Select(uri => DownloadAsync(uri, deadline.Token)))
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _checkedAt = _time.GetUtcNow();
            foreach (string? document in documents)
            {
                GatewayManifest? manifest = string.Equals(document, _verifiedDocument, StringComparison.Ordinal) ? null : Verify(document);
                if (manifest is null || manifest.Revision <= (_manifest?.Revision ?? 0))
                    continue;
                _verifiedDocument = document;
                _manifest = manifest;
            }
        }

        internal GatewayEndpoint[] GetApproved()
        {
            GatewayEndpoint[] gateways = _service.Gateways;
            if (gateways.Length == 0)
            {
                if (_manifest is not { } manifest || !manifest.IsCurrent(_time.GetUtcNow()))
                    return [];
                gateways = manifest.Gateways;
            }
            return gateways.Where(endpoint => endpoint.Enabled && endpoint.Capabilities == GatewayCapabilities.All).ToArray();
        }

        private GatewayManifest? Verify(string? document)
        {
            if (document is null || document.Length > GatewayDirectory.MaximumDocumentBytes)
                return null;
            try
            {
                GatewayManifest manifest = GatewayDirectory.Verify(Encoding.UTF8.GetBytes(document), _service.PublicKeys, _service.ServiceUri);
                return manifest.IssuedAt > _time.GetUtcNow().AddMinutes(5) ? null : manifest;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or CryptographicException or FormatException or ArgumentException)
            {
                return null;
            }
        }

        private async Task<string?> DownloadAsync(Uri uri, CancellationToken cancellationToken)
        {
            try
            {
                return Encoding.UTF8.GetString(await ReadPublicAsync(_http, uri, GatewayDirectory.MaximumDocumentBytes, cancellationToken)
                    .ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
            {
                return null;
            }
        }

        internal static async Task<byte[]> ReadPublicAsync(HttpClient http, Uri uri, int maximumBytes, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maximumBytes)
                throw new InvalidDataException("Public gateway response exceeds its size limit");
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            byte[] buffer = new byte[maximumBytes + 1];
            int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            if (count > maximumBytes)
                throw new InvalidDataException("Public gateway response exceeds its size limit");
            return buffer.AsSpan(0, count).ToArray();
        }
    }
}
