using LightlessSync.API.Dto;
using LightlessSync.API.Routes;
using LightlessSync.API.Routing;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files.Models;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;

namespace LightlessSync.WebAPI.Files;

internal sealed record FileTransferConnection(
    ApiConnectionSession Session,
    Uri AdvertisedFilesBaseUri,
    FileTransferCapabilitySnapshot Capabilities)
{
    internal Guid Id { get; } = Guid.NewGuid();
    internal Uri FilesServiceUri { get; } = Session.Route.ResolveFilesServiceBase(AdvertisedFilesBaseUri);

    internal Uri ResolveServiceUri(Uri uri) => Session.Route.ResolveFileService(uri, AdvertisedFilesBaseUri);

    internal Uri? GetDownloadFallback(Uri uri, Exception failure, CancellationToken token)
    {
        if (token.IsCancellationRequested || Session.Lifetime.IsCancellationRequested || Session.Route.IsDirect
            || !IsDownloadRouteFailure(failure)) return null;
        Uri fallback = ResolveServiceUri(uri);
        return fallback == uri ? null : fallback;
    }

    private static bool IsDownloadRouteFailure(Exception failure)
    {
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } status })
                return status == HttpStatusCode.RequestTimeout || (int)status is >= 500 and <= 599;
            if (current is TimeoutException or TaskCanceledException or SocketException or HttpIOException
                || current is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError
                    or HttpRequestError.NameResolutionError or HttpRequestError.HttpProtocolError or HttpRequestError.ResponseEnded })
                return true;
        }
        return false;
    }

    internal static Uri ValidateDownloadUri(Uri uri)
    {
        if (!LightlessFiles.IsDownloadUri(uri))
            throw new HttpRequestException("File download requires an absolute HTTP or HTTPS URL without user information");
        return uri;
    }

    internal static Uri ResolveDownloadRedirect(Uri requestUri, Uri location)
    {
        Uri destination = ValidateDownloadUri(location.IsAbsoluteUri ? location : new Uri(requestUri, location));
        if (string.Equals(requestUri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            && !string.Equals(destination.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
            throw new HttpRequestException("File download redirect cannot downgrade HTTPS");
        return destination;
    }
}

internal sealed record FileTransferCapabilitySnapshot(
    bool SupportsAscfUpload,
    bool SupportsAscfDownload,
    bool SupportsAscfResume,
    bool SupportsAscfChunkUpload,
    int AscfUploadChunkSizeBytes,
    long MaxUploadSizeBytes,
    bool SupportsXubc7DerivedDownload,
    string Xubc7DerivedProfile)
{
    internal int DownloadPlanVersion { get; init; }
    internal static FileTransferCapabilitySnapshot Empty { get; } = Create(null);

    internal static FileTransferCapabilitySnapshot Create(FileTransferCapabilitiesDto? capabilities)
        => new(
            capabilities?.SupportsAscfUpload ?? false,
            capabilities?.SupportsAscfDownload ?? false,
            capabilities?.SupportsAscfResume ?? false,
            capabilities?.SupportsAscfChunkUpload ?? false,
            capabilities?.AscfUploadChunkSizeBytes ?? 0,
            capabilities?.MaxUploadSizeBytes ?? 0,
            capabilities?.SupportsXubc7DerivedDownload ?? false,
            string.IsNullOrWhiteSpace(capabilities?.Xubc7DerivedProfile)
                ? LightlessFiles.DerivedXubc7DefaultProfile
                : capabilities.Xubc7DerivedProfile)
        { DownloadPlanVersion = capabilities?.DownloadPlanVersion ?? 0 };
}

public partial class FileTransferOrchestrator : DisposableMediatorSubscriberBase
{
    private const int MaxEarlyReadySignals = 256;
    private static readonly TimeSpan EarlyReadyLifetime = TimeSpan.FromSeconds(30);
    private readonly Lock _downloadReadyLock = new();
    private readonly Dictionary<Guid, TaskCompletionSource> _downloadReady = [];
    private readonly OrderedDictionary<Guid, long> _earlyDownloadReady = [];
    private readonly ApiConnectionSessionSource _connectionSessionSource;
    private readonly HttpClient _httpClient;
    private readonly LightlessConfigService _lightlessConfig;
    private readonly List<FileTransfer> _forbiddenTransfers = [];
    private readonly Lock _forbiddenTransfersLock = new();
    private string? _forbiddenServiceUri;
    private readonly TokenProvider _tokenProvider;
    private readonly ConcurrentDictionary<string, byte> _observedHttpProtocols = new(StringComparer.Ordinal);

    private readonly DownloadTransferScheduler _downloadScheduler;
    private readonly ConcurrencyMetrics _downloadSlotMetrics = new();
    private FileTransferConnection? _connection;
    private volatile Crypto.HashAlgo _preferredFileHashAlgorithm = Crypto.HashAlgo.Blake3;

    private int CurrentlyUsedDownloadSlots => _downloadScheduler.UsedSlots;

    public FileTransferOrchestrator(
        ILogger<FileTransferOrchestrator> logger,
        LightlessConfigService lightlessConfig,
        LightlessMediator mediator,
        TokenProvider tokenProvider,
        ApiConnectionSessionSource connectionSessionSource,
        [FromKeyedServices(GatewayDirectory.HttpClientKey)] HttpClient httpClient) : base(logger, mediator)
    {
        _lightlessConfig = lightlessConfig;
        _tokenProvider = tokenProvider;
        _connectionSessionSource = connectionSessionSource;
        _httpClient = httpClient;

        Logger.LogInformation("QUIC/h3 supported by runtime: {supported}", System.Net.Quic.QuicConnection.IsSupported);

        _downloadScheduler = new DownloadTransferScheduler(ConfiguredParallelDownloads);

        _connectionSessionSource.Subscribe(SetConnectionSession);
        Mediator.Subscribe<DownloadReadyMessage>(this, msg => MarkDownloadReady(msg.RequestId));
    }

    /// <summary> selected destination for file service requests </summary>
    public Uri? FilesServiceUri => Volatile.Read(ref _connection)?.FilesServiceUri;
    private FileTransferCapabilitySnapshot CurrentCapabilities
        => Volatile.Read(ref _connection)?.Capabilities ?? FileTransferCapabilitySnapshot.Empty;
    public bool SupportsAscfUpload => CurrentCapabilities.SupportsAscfUpload;
    internal Crypto.HashAlgo PreferredFileHashAlgorithm => _preferredFileHashAlgorithm;
    public bool SupportsAscfDownload => CurrentCapabilities.SupportsAscfDownload;
    public bool SupportsAscfResume => CurrentCapabilities.SupportsAscfResume;
    public bool SupportsAscfChunkUpload => CurrentCapabilities.SupportsAscfChunkUpload;
    public int AscfUploadChunkSizeBytes => CurrentCapabilities.AscfUploadChunkSizeBytes;
    public long MaxUploadSizeBytes => CurrentCapabilities.MaxUploadSizeBytes;
    public bool SupportsXubc7DerivedDownload => CurrentCapabilities.SupportsXubc7DerivedDownload;
    public string Xubc7DerivedProfile => CurrentCapabilities.Xubc7DerivedProfile;

    public int ForbiddenTransferCount
    {
        get
        {
            lock (_forbiddenTransfersLock)
            {
                return _forbiddenTransfers.Count;
            }
        }
    }

    /// <summary>
    /// Is the FileTransferOrchestrator initialized
    /// </summary>
    public bool IsInitialized => FilesServiceUri != null;

    internal FileTransferConnection GetConnection()
        => Volatile.Read(ref _connection)
            ?? throw new InvalidOperationException("File transfer connection is unavailable");

    /// <summary>
    /// Configured parallel downloads in settings (ParallelDownloads)
    /// </summary>
    public int ConfiguredParallelDownloads
        => TransferConcurrencyLimits.ClampParallelDownloads(_lightlessConfig.Current.ParallelDownloads);

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        var slotMetrics = _downloadSlotMetrics.Snapshot(ConfiguredParallelDownloads);
        return new Dictionary<string, object?>
        {
            ["isInitialized"] = IsInitialized,
            ["filesServiceUri"] = FilesServiceUri?.ToString(),
            ["configuredParallelDownloads"] = ConfiguredParallelDownloads,
            ["currentlyUsedDownloadSlots"] = CurrentlyUsedDownloadSlots,
            ["downloadSlotMetrics"] = new
            {
                metricsSinceUtc = slotMetrics.MetricsSinceUtc.ToString("O"),
                waiting = slotMetrics.Waiting,
                peakWaiting = slotMetrics.PeakWaiting,
                peakUsed = slotMetrics.PeakActive,
                acquisitionCount = slotMetrics.AcquisitionCount,
                contendedAcquisitionCount = slotMetrics.ContendedAcquisitionCount,
                totalWaitMs = slotMetrics.TotalWaitMs,
                maxWaitMs = slotMetrics.MaxWaitMs,
            },
            ["observedHttpProtocols"] = _observedHttpProtocols.Keys.Order(StringComparer.Ordinal).ToArray(),
            ["forbiddenTransferCount"] = ForbiddenTransferCount,
            ["directDownloadsConfigEnabled"] = _lightlessConfig.Current.UseDirectDownloads,
            ["supportsAscfUpload"] = SupportsAscfUpload,
            ["supportsAscfDownload"] = SupportsAscfDownload,
            ["supportsAscfResume"] = SupportsAscfResume,
            ["supportsAscfChunkUpload"] = SupportsAscfChunkUpload,
            ["ascfUploadChunkSizeBytes"] = AscfUploadChunkSizeBytes,
            ["maxUploadSizeBytes"] = MaxUploadSizeBytes,
            ["supportsXubc7DerivedDownload"] = SupportsXubc7DerivedDownload,
            ["xubc7DerivedProfile"] = Xubc7DerivedProfile,
            ["downloadLimitPerSlotBytesPerSecond"] = DownloadLimitPerSlot(),
        };
    }

    internal bool AddForbiddenTransfer(FileTransfer transfer, FileTransferConnection connection)
    {
        if (string.IsNullOrWhiteSpace(transfer.Hash))
        {
            return false;
        }

        lock (_forbiddenTransfersLock)
        {
            if (!ReferenceEquals(connection, _connection))
            {
                return false;
            }

            if (_forbiddenTransfers.Exists(f => string.Equals(f.Hash, transfer.Hash, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            _forbiddenTransfers.Add(transfer);
            return true;
        }
    }

    public bool HasForbiddenTransfer(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        lock (_forbiddenTransfersLock)
        {
            return _forbiddenTransfers.Exists(f => string.Equals(f.Hash, hash, StringComparison.OrdinalIgnoreCase));
        }
    }

    public HashSet<string> GetForbiddenTransferHashes()
    {
        lock (_forbiddenTransfersLock)
        {
            return _forbiddenTransfers
                .Select(static transfer => transfer.Hash)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    public List<FileTransfer> GetForbiddenTransfersSnapshot()
    {
        lock (_forbiddenTransfersLock)
        {
            return [.. _forbiddenTransfers];
        }
    }

    /// <summary>
    /// Clears the download request for the given guid
    /// </summary>
    /// <param name="guid">Guid of download request</param>
    public void ClearDownloadRequest(Guid guid)
    {
        lock (_downloadReadyLock)
        {
            _earlyDownloadReady.Remove(guid);
            if (_downloadReady.Remove(guid, out var signal))
                signal.TrySetCanceled();
        }
    }

    /// <summary>
    /// Is the download ready for the given guid
    /// </summary>
    /// <param name="guid">Guid of download request</param>
    /// <returns>Completion of the download</returns>
    public bool IsDownloadReady(Guid guid)
    {
        lock (_downloadReadyLock)
        {
            return _downloadReady.TryGetValue(guid, out var signal) && signal.Task.IsCompletedSuccessfully
                || _earlyDownloadReady.TryGetValue(guid, out long timestamp) && IsRecentReadySignal(timestamp);
        }
    }

    /// <summary>
    /// Completes when the server signals the download request for the given guid is ready
    /// </summary>
    /// <param name="guid">Guid of download request</param>
    public Task WaitForDownloadReadyAsync(Guid guid, CancellationToken ct)
    {
        lock (_downloadReadyLock)
        {
            if (!_downloadReady.TryGetValue(guid, out var signal))
            {
                signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _downloadReady.Add(guid, signal);
                if (_earlyDownloadReady.Remove(guid, out long timestamp) && IsRecentReadySignal(timestamp))
                    signal.SetResult();
            }
            return signal.Task.WaitAsync(ct);
        }
    }

    private void MarkDownloadReady(Guid guid)
    {
        lock (_downloadReadyLock)
        {
            if (_downloadReady.TryGetValue(guid, out var signal))
            {
                signal.TrySetResult();
                return;
            }

            // A notification can arrive before the enqueue response supplies the request ID.
            _earlyDownloadReady.Remove(guid);
            if (_earlyDownloadReady.Count >= MaxEarlyReadySignals) _earlyDownloadReady.RemoveAt(0);
            _earlyDownloadReady.Add(guid, Stopwatch.GetTimestamp());
        }
    }

    private static bool IsRecentReadySignal(long timestamp)
        => Stopwatch.GetElapsedTime(timestamp) < EarlyReadyLifetime;

    /// <summary>
    /// Release a download slot after download is complete
    /// </summary>
    public void ReleaseDownloadSlot()
    {
        _downloadScheduler.Release();
        _downloadSlotMetrics.Released();
        Mediator.Publish(new DownloadLimitChangedMessage());
    }

    /// <summary> waits for a download slot with priority and fair session scheduling </summary>
    /// <param name="sessionId">stable identifier for the active download session</param>
    /// <param name="priority">priority assigned to the transfer</param>
    /// <param name="token">cancellation token</param>
    public async Task WaitForDownloadSlotAsync(Guid sessionId, DownloadPriority priority, CancellationToken token)
    {
        _downloadScheduler.SetMaxSlots(ConfiguredParallelDownloads);

        var waitStarted = Stopwatch.GetTimestamp();
        var wasContended = _downloadScheduler.AvailableSlots == 0;
        if (wasContended)
            _downloadSlotMetrics.EnterQueue();

        try
        {
            await _downloadScheduler.WaitAsync(sessionId, priority, token).ConfigureAwait(false);
        }
        finally
        {
            if (wasContended)
                _downloadSlotMetrics.LeaveQueue();
        }

        _downloadSlotMetrics.Acquired(waitStarted);
        OperationTimingProfile.Current?.RecordElapsed("download.http_slot_wait", waitStarted);

        Mediator.Publish(new DownloadLimitChangedMessage());
    }

    /// <summary>
    /// Download limit per slot in bytes
    /// </summary>
    /// <returns>Bytes of the download limit</returns>
    public long DownloadLimitPerSlot()
    {
        long limit = _lightlessConfig.Current.DownloadSpeedLimitInBytes;
        if (limit <= 0) return 0;

        limit = _lightlessConfig.Current.DownloadSpeedType switch
        {
            LightlessConfiguration.Models.DownloadSpeeds.Bps => limit,
            LightlessConfiguration.Models.DownloadSpeeds.KBps => limit * 1024,
            LightlessConfiguration.Models.DownloadSpeeds.MBps => limit * 1024 * 1024,
            _ => limit,
        };

        var usedSlots = CurrentlyUsedDownloadSlots;
        var divided = limit / (usedSlots <= 0 ? 1 : usedSlots);

        if (divided < 0)
        {
            Logger.LogWarning(
                "Calculated Bandwidth Limit is negative, returning Infinity: {value}, usedSlots={usedSlots}, limit={limit}, avail={avail}, currentCount={count}",
                divided, usedSlots, limit, _downloadScheduler.MaxSlots, _downloadScheduler.AvailableSlots);
            return long.MaxValue;
        }

        return Math.Clamp(divided, 1, long.MaxValue);
    }

    /// <summary>
    /// sends an HTTP request without content serialization
    /// </summary>
    /// <param name="method">HttpMethod for the request</param>
    /// <param name="uri">Uri for the request</param>
    /// <param name="ct">Cancellation Token</param>
    /// <param name="httpCompletionOption">Enum of HttpCollectionOption</param>
    /// <param name="connection">connection that owns the request</param>
    /// <param name="configure">optional request configuration</param>
    /// <param name="allowRetry">false when the caller owns retries and download slots</param>
    /// <returns>HTTP response</returns>
    internal Task<HttpResponseMessage> SendRequestAsync(
        FileTransferConnection connection,
        HttpMethod method,
        Uri uri,
        CancellationToken? ct = null,
        HttpCompletionOption httpCompletionOption = HttpCompletionOption.ResponseContentRead,
        Action<HttpRequestMessage>? configure = null,
        bool allowRetry = true)
        => SendRequestInternalAsync(
            () =>
            {
                var requestMessage = new HttpRequestMessage(method, uri);
                configure?.Invoke(requestMessage);
                return requestMessage;
            },
            ct,
            httpCompletionOption,
            connection,
            allowRetry: allowRetry);

    internal Task<HttpResponseMessage> SendDownloadRequestAsync(
        FileTransferConnection connection,
        HttpMethod method,
        Uri uri,
        CancellationToken? ct = null,
        HttpCompletionOption httpCompletionOption = HttpCompletionOption.ResponseContentRead,
        Action<HttpRequestMessage>? configure = null,
        bool allowRetry = true)
    {
        if (method != HttpMethod.Get && method != HttpMethod.Head)
            throw new ArgumentException("Download requests must use GET or HEAD", nameof(method));

        return SendRequestInternalAsync(
            () =>
            {
                var requestMessage = new HttpRequestMessage(method, uri);
                configure?.Invoke(requestMessage);
                return requestMessage;
            },
            ct,
            httpCompletionOption,
            connection,
            allowRetry: allowRetry,
            isDownload: true);
    }

    /// <summary>
    /// Sends an HTTP request with JSON content serialization
    /// </summary>
    /// <typeparam name="T">JSON payload type</typeparam>
    /// <param name="method">HTTP method</param>
    /// <param name="uri">Url of the direct download link</param>
    /// <param name="content">content of the request</param>
    /// <param name="ct">cancellation token</param>
    /// <param name="connection">connection that owns the request</param>
    /// <returns>HTTP response</returns>
    internal Task<HttpResponseMessage> SendJsonRequestAsync<T>(
        FileTransferConnection connection,
        HttpMethod method,
        Uri uri,
        T content,
        CancellationToken ct,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead) where T : class
        => SendRequestInternalAsync(
            () => new HttpRequestMessage(method, uri)
            {
                Content = JsonContent.Create(content),
            },
            ct,
            completionOption,
            connection,
            allowRetry: true);

    internal Task<HttpResponseMessage> SendRequestStreamAsync(
        FileTransferConnection connection,
        HttpMethod method,
        Uri uri,
        HttpContent content,
        CancellationToken ct)
        => SendRequestInternalAsync(
            () => new HttpRequestMessage(method, uri) { Content = content },
            ct,
            HttpCompletionOption.ResponseHeadersRead,
            connection,
            allowRetry: false);

    /// <summary>
    /// sends an HTTP request with optional retry logic for transient network errors
    /// </summary>
    /// <param name="requestFactory">Request factory</param>
    /// <param name="ct">Cancellation Token</param>
    /// <param name="httpCompletionOption">response completion behavior</param>
    /// <param name="connection">connection that owns the request and its network route</param>
    /// <param name="allowRetry">whether transient failures may be retried</param>
    /// <param name="isDownload">whether to validate the content destination and omit service credentials</param>
    /// <returns>HTTP response</returns>
    private async Task<HttpResponseMessage> SendRequestInternalAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken? ct,
        HttpCompletionOption httpCompletionOption,
        FileTransferConnection connection,
        bool allowRetry,
        bool isDownload = false)
    {
        const int maxAttempts = 2;
        var attempt = 0;
        int redirects = 0;
        Uri? redirectedUri = null;
        ApiConnectionSession session = connection.Session;

        CancellationToken cancellationToken = ct ?? CancellationToken.None;
        using CancellationTokenSource requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime);
        CancellationToken requestToken = requestCts.Token;

        while (true)
        {
            if (!IsCurrentConnection(connection))
                throw new InvalidOperationException("The active file transfer connection changed");

            attempt++;
            using var requestMessage = requestFactory();
            if (redirectedUri is not null)
                requestMessage.RequestUri = redirectedUri;
            if (requestMessage.RequestUri is { } requestUri)
                requestMessage.RequestUri = isDownload
                    ? FileTransferConnection.ValidateDownloadUri(requestUri)
                    : connection.ResolveServiceUri(requestUri);

            // Manually set HTTP/3 here
            // as documented here: https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultrequestversion?view=net-10.0
            // "The DefaultRequestVersion property doesn't apply to the SendAsync method"
            requestMessage.Version = HttpVersion.Version30;
            requestMessage.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;

            if (!isDownload)
            {
                string token = await _tokenProvider
                    .GetOrUpdateToken(session.Identifier, requestToken, session.Route)
                    .ConfigureAwait(false);
                if (!IsCurrentConnection(connection))
                    throw new InvalidOperationException("The active file transfer connection changed");

                requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                if (requestMessage.Content is JsonContent jsonContent)
                {
                    var content = await jsonContent.ReadAsStringAsync().ConfigureAwait(false);
                    Logger.LogDebug("Sending {method} to {uri} (Content: {content})", requestMessage.Method, requestMessage.RequestUri?.GetLeftPart(UriPartial.Path), content);
                }
                else
                {
                    Logger.LogDebug("Sending {method} to {uri}", requestMessage.Method, requestMessage.RequestUri?.GetLeftPart(UriPartial.Path));
                }
            }

            try
            {
                // send request
                var response = await _httpClient
                    .SendAsync(requestMessage, httpCompletionOption, requestToken)
                    .ConfigureAwait(false);
                if (!IsCurrentConnection(connection))
                {
                    response.Dispose();
                    throw new InvalidOperationException("The active file transfer connection changed");
                }

                RecordNegotiatedProtocol(requestMessage, response);
                if (isDownload && response.Headers.Location is { } location
                    && response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    using (response)
                    {
                        if (++redirects > 5)
                            throw new HttpRequestException("File download exceeded the redirect limit");
                        redirectedUri = FileTransferConnection.ResolveDownloadRedirect(requestMessage.RequestUri!, location);
                    }
                    continue;
                }
                return response;
            }
            catch (TaskCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (allowRetry && attempt < maxAttempts
                && (requestMessage.Method == HttpMethod.Get || requestMessage.Method == HttpMethod.Head)
                && IsTransientNetworkException(ex))
            {
                Logger.LogWarning(ex, "Transient error during SendRequestInternal for {uri}, retrying attempt {attempt}/{maxAttempts}",
                    requestMessage.RequestUri?.GetLeftPart(UriPartial.Path), attempt, maxAttempts);

                await Task.Delay(TimeSpan.FromMilliseconds(200), requestToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new HttpRequestException($"Error during SendRequestInternal for {requestMessage.RequestUri?.GetLeftPart(UriPartial.Path)}", ex);
            }
        }
    }

    private void SetConnectionSession(ApiConnectionSession? session)
    {
        FileTransferConnection? connection = null;
        if (session?.Connection.ServerInfo.FileServerAddress is { } fileServerAddress)
        {
            var capabilities = FileTransferCapabilitySnapshot.Create(
                session.Connection.ServerCapabilities?.FileTransfers);
            connection = new FileTransferConnection(session, fileServerAddress, capabilities);
        }

        lock (_forbiddenTransfersLock)
        {
            if (connection is not null &&
                !string.Equals(_forbiddenServiceUri, connection.Session.ServiceUri, StringComparison.Ordinal))
            {
                _forbiddenTransfers.Clear();
                _forbiddenServiceUri = connection.Session.ServiceUri;
            }

            if (connection is not null)
                _preferredFileHashAlgorithm = connection.Capabilities.SupportsAscfUpload ? Crypto.HashAlgo.Blake3 : Crypto.HashAlgo.Sha1;
            Volatile.Write(ref _connection, connection);
        }
        _observedHttpProtocols.Clear();
        _downloadSlotMetrics.Reset();
        SetCatalogConnection(connection);
    }

    private bool IsCurrentConnection(FileTransferConnection connection)
        => ReferenceEquals(connection, Volatile.Read(ref _connection))
            && _connectionSessionSource.IsCurrent(connection.Session);

    private void RecordNegotiatedProtocol(HttpRequestMessage request, HttpResponseMessage response)
    {
        var authority = request.RequestUri?.GetLeftPart(UriPartial.Authority) ?? "unknown";
        var key = $"{authority}|HTTP/{response.Version}";
        if (!_observedHttpProtocols.TryAdd(key, 0))
            return;

        Logger.LogInformation(
            "HTTP protocol negotiated for {authority}: HTTP/{responseVersion} (requested HTTP/{requestVersion}, policy={versionPolicy})",
            authority,
            response.Version,
            request.Version,
            request.VersionPolicy);
    }

    /// <summary>
    /// Is the exception a transient network exception
    /// </summary>
    /// <param name="ex">expection</param>
    /// <returns>Is transient network expection</returns>
    internal static bool IsTransientNetworkException(Exception ex)
    {
        var current = ex;
        while (current != null)
        {
            if (current is SocketException socketEx)
            {
                return socketEx.SocketErrorCode is
                    SocketError.ConnectionReset or
                    SocketError.ConnectionAborted or
                    SocketError.TimedOut;
            }
            current = current.InnerException;
        }
        return false;
    }

    /// <summary>
    /// Dispose the orchestrator and release resources
    /// </summary>
    /// <param name="disposing"></param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _connectionSessionSource.Unsubscribe(SetConnectionSession);
            Volatile.Write(ref _connection, null);
            SetCatalogConnection(null);
            _downloadScheduler.Dispose();
        }

        base.Dispose(disposing);
    }
}
