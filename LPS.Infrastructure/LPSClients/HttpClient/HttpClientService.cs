using AsyncKeyedLock;
using Google.Protobuf.WellKnownTypes;
using LPS.Domain;
using LPS.Domain.Common;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients.CachService;
using LPS.Infrastructure.LPSClients.Certificates;
using LPS.Infrastructure.LPSClients.EmbeddedResourcesServices;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.Monitoring.Metrics;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using LPS.Infrastructure.VariableServices.VariableHolders;
using LPS.Infrastructure.LPSClients.ServerTiming;
using LPS.Infrastructure.Monitoring.Hosts;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YamlDotNet.Core.Tokens;

namespace LPS.Infrastructure.LPSClients
{
    public class HttpClientService : IRequestAttemptClientService<HttpRequest, HttpResponse>, IDisposable
    {
        readonly HttpClient httpClient;
        private readonly bool _ownsHttpClient;
        readonly ILogger _logger;
        private static int _clientNumber;
        private static object _lock = new();
        private readonly ConnectionInitializationService _connectionInitService = new();
        public string SessionId { get; private set; }
        public string GuidId { get; private set; }
        readonly ICacheService<string> _memoryCacheService;
        readonly ICacheService<IHttpResponseVariableHolder> _httpResponseVariableHolderCacheInstance;
        readonly IRuntimeOperationIdProvider _runtimeOperationIdProvider;
        readonly IMetricsService? _metricsService;
        readonly IHostMetricsService? _hostMetricsService;
        readonly IMessageService _messageService;
        readonly IResponseProcessingService _responseProcessingService;
        readonly ISessionManager _sessionManager;
        readonly IVariableManager _variableManager;
        readonly IPlaceholderResolverService _placeholderResolverService;
        private static readonly AsyncKeyedLocker<string> _variablelocker = new();
        readonly string? _serverTimeHeader;
        readonly ServerTimeFormat _serverTimeFormat;
        readonly bool _logRequestBody;
        private const int MaximumLoggedBodyBytes = 16 * 1024;

        public HttpClientService(IClientConfiguration<HttpRequest> config,
            ILogger logger, IRuntimeOperationIdProvider runtimeOperationIdProvider,
            ICacheService<string> memoryCacheService,
            ICacheService<IHttpResponseVariableHolder> httpResponseVariableHolderCacheInstance,
            ISessionManager sessionManager,
            IMessageService messageService,
            IMetricsService? metricsService,
            IHostMetricsService? hostMetricsService,
            IResponseProcessingService responseProcessingService,
            IVariableManager variableManager,
            IPlaceholderResolverService placeholderResolver,
            HttpClient? client = null)
        {
            ArgumentNullException.ThrowIfNull(config, nameof(config));
            _logger = logger;
            _runtimeOperationIdProvider = runtimeOperationIdProvider;
            _memoryCacheService = memoryCacheService;
            _metricsService = metricsService;
            _hostMetricsService = hostMetricsService;
            _sessionManager = sessionManager;
            _messageService = messageService;
            _responseProcessingService = responseProcessingService;
            _variableManager = variableManager;
            _placeholderResolverService = placeholderResolver;
            _httpResponseVariableHolderCacheInstance = httpResponseVariableHolderCacheInstance;
            _ownsHttpClient = client == null;
            if (client != null)
            {
                httpClient = client;
            }
            else
            {
                SocketsHttpHandler socketsHandler = new()
                {
                    PooledConnectionLifetime = ((ILPSHttpClientConfiguration<HttpRequest>)config).PooledConnectionLifetime,
                    PooledConnectionIdleTimeout = ((ILPSHttpClientConfiguration<HttpRequest>)config).PooledConnectionIdleTimeout,
                    MaxConnectionsPerServer = ((ILPSHttpClientConfiguration<HttpRequest>)config).MaxConnectionsPerServer,
                    UseCookies = true,
                    AllowAutoRedirect = true,
                    MaxAutomaticRedirections = 5,
                    EnableMultipleHttp2Connections = true,
                    ConnectCallback = async (context, cancellationToken) =>
                    {
                        // Measure DNS resolution time
                        var dnsStopwatch = Stopwatch.StartNew();
                        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
                        dnsStopwatch.Stop();

                        // Store DNS resolution time in request options
                        context.InitialRequestMessage.Options.Set(new HttpRequestOptionsKey<double>("DnsResolutionTime"), dnsStopwatch.Elapsed.TotalMilliseconds);

                        // Measure TCP connect time using resolved IP address
                        var tcpStopwatch = Stopwatch.StartNew();
                        var socket = new Socket(addresses[0].AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                        IDisposable connection = socket;
                        try
                        {
                            await socket.ConnectAsync(addresses[0], context.DnsEndPoint.Port, cancellationToken);
                            tcpStopwatch.Stop();

                            // Store TCP handshake time in request options
                            context.InitialRequestMessage.Options.Set(new HttpRequestOptionsKey<double>("TcpHandshakeTime"), tcpStopwatch.Elapsed.TotalMilliseconds);

                            var netStream = new NetworkStream(socket, ownsSocket: true);
                            connection = netStream;

                            // Decide TLS only for HTTPS
                            bool isHttps =
                                string.Equals(context.InitialRequestMessage?.RequestUri?.Scheme,
                                              Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                                || context.DnsEndPoint.Port == 443;

                            if (!isHttps)
                            {
                                // HTTP: no TLS, so TLS time is 0
                                context.InitialRequestMessage.Options.Set(new HttpRequestOptionsKey<double>("TlsHandshakeTime"), 0.0);
                                return netStream;
                            }

                            // HTTPS: Measure TLS handshake time
                            var tlsStopwatch = Stopwatch.StartNew();
                            var ssl = new SslStream(netStream, leaveInnerStreamOpen: false,
                                                    userCertificateValidationCallback: (_, __, ___, ____) => true);
                            connection = ssl;
                            var sslOptions = new SslClientAuthenticationOptions
                            {
                                TargetHost = context.DnsEndPoint.Host
                            };

                            // Check if client certificate was provided in request options
                            if (context.InitialRequestMessage.Options.TryGetValue(
                                new HttpRequestOptionsKey<X509Certificate2>("ClientCertificate"), out var clientCert))
                            {
                                sslOptions.ClientCertificates = new X509CertificateCollection { clientCert };
                            }

                            await ssl.AuthenticateAsClientAsync(sslOptions, cancellationToken);
                            tlsStopwatch.Stop();

                            // Store TLS handshake time in request options
                            context.InitialRequestMessage.Options.Set(new HttpRequestOptionsKey<double>("TlsHandshakeTime"), tlsStopwatch.Elapsed.TotalMilliseconds);

                            return ssl;
                        }
                        catch
                        {
                            // The outermost stream owns the inner stream and socket until returned to the handler.
                            connection.Dispose();
                            throw;
                        }
                    }
                };
                httpClient = new HttpClient(socketsHandler)
                {
                    Timeout = ((ILPSHttpClientConfiguration<HttpRequest>)config).Timeout
                };
            }
            var httpConfig = (ILPSHttpClientConfiguration<HttpRequest>)config;
            _serverTimeHeader = httpConfig.ServerTimeHeader;
            _serverTimeFormat = httpConfig.ServerTimeFormat;
            _logRequestBody = httpConfig.LogRequestBody;
            GuidId = Guid.NewGuid().ToString();
            lock (_lock)
            {
                SessionId = (++_clientNumber).ToString();
            }
        }

        public Task<HttpResponse> SendAsync(HttpRequest httpRequestEntity, CancellationToken token = default)
            => SendAsync(httpRequestEntity, 1, token);

        public Task<HttpResponse> SendAsync(HttpRequest request, int attempt, CancellationToken token = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
            return SendCoreAsync(request, null, null, attempt, token);
        }

        public async Task<HttpResponsePreview> SendPreviewAsync(HttpRequest request, int maximumBodyBytes,
            CancellationToken token = default, HttpClient? transport = null)
        {
            using var preview = new ResponseBodyPreview(maximumBodyBytes);
            var response = await SendCoreAsync(request, preview, transport, 1, token);
            return new(response, preview.HttpVersion, preview.Headers, preview.ToArray(), preview.Truncated, preview.Request);
        }

        private async Task<HttpResponse> SendCoreAsync(HttpRequest httpRequestEntity, ResponseBodyPreview? preview,
            HttpClient? transport, int attempt, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(httpRequestEntity);
            var client = transport ?? httpClient;
            HttpResponse lpsHttpResponse;
            Stopwatch timeToHeadersWatch = new();
            TimeSpan downStreamTime = TimeSpan.FromSeconds(0);
            TimeSpan htmlDownloadTime = TimeSpan.FromSeconds(0);
            double tcpHandshakeTime = 0;
            double tlsHandshakeTime = 0;
            double dnsResolutionTime = 0;
            double uploadTime = 0;
            HttpRequestMessage httpRequestMessage = null;
            X509Certificate2? clientCertificate = null;
            HostKey? hostKey = null;
            RequestPreviewContent? requestPreview = null;
            var logRequestDetails = _logger.IsEnabled(LPSLoggingLevel.Verbose);
            var requestDetailsLogged = false;
            ResolvedRequestLog? requestLog = null;
            try
            {
                using var timeoutCts = new CancellationTokenSource();
                {
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);
                    {
                        timeoutCts.CancelAfter(client.Timeout);

                        #region Build The Message
                        (httpRequestMessage, long dataSentSize) = await _messageService.BuildAsync(httpRequestEntity, this.SessionId, linkedCts.Token);
                        var resolvedHostKey = HostKey.From(httpRequestMessage.RequestUri);
                        hostKey = resolvedHostKey;
                        if (preview == null && _metricsService != null && _hostMetricsService != null && httpRequestMessage.Content != null)
                            httpRequestMessage.Content = WrapWithProgressContentAsync(httpRequestEntity, httpRequestMessage.Content, httpRequestMessage, resolvedHostKey, linkedCts.Token);
                        if (httpRequestMessage.Content != null && (preview != null || (_logRequestBody && logRequestDetails)))
                        {
                            requestPreview = new RequestPreviewContent(httpRequestMessage.Content, preview?.MaximumBytes ?? MaximumLoggedBodyBytes);
                            httpRequestMessage.Content = requestPreview;
                        }
                        #endregion

                        #region Set Client Certificate
                        // Caller-supplied transports own their handler policy and client-certificate selection.
                        if (_ownsHttpClient && !string.IsNullOrEmpty(httpRequestEntity.ClientCertificatePath))
                        {
                            clientCertificate = ClientCertificateLoader.Load(httpRequestEntity.ClientCertificatePath, httpRequestEntity.ClientCertificatePassword);
                            httpRequestMessage.Options.Set(new HttpRequestOptionsKey<X509Certificate2>("ClientCertificate"), clientCertificate);
                        }
                        #endregion

                        //Update Throughput Metric
                        if (preview == null && _metricsService != null && _hostMetricsService != null)
                        {
                            await _metricsService.TryIncreaseConnectionsCountAsync(httpRequestEntity.Id, token);
                            await _hostMetricsService.IncreaseConnectionsCountAsync(resolvedHostKey, httpRequestEntity.Id, token);
                        }

                        // Initialize connection for first request to host (OPTIONS pre-flight)
                        var optionsTiming = _ownsHttpClient && preview == null ? await _connectionInitService.InitializeConnectionAsync(
                            client,
                            httpRequestMessage,
                            _logger,
                            linkedCts.Token) : new ConnectionTiming(0, 0, 0, false, true);

                        //Start the http Request
                        if (logRequestDetails)
                            requestLog = BuildResolvedRequestLog(httpRequestEntity, httpRequestMessage, attempt);
                        timeToHeadersWatch.Start();
                        using var responseMessage = await client.SendAsync(httpRequestMessage, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
                        timeToHeadersWatch.Stop();
                        if (requestLog != null)
                        {
                            requestDetailsLogged = true;
                            await LogResolvedRequestAsync(requestLog, requestPreview, token);
                        }
                        if (preview != null)
                        {
                            var headers = httpRequestMessage.Headers.ToDictionary(header => header.Key,
                                header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
                            if (httpRequestMessage.Content != null)
                                foreach (var header in httpRequestMessage.Content.Headers)
                                    headers[header.Key] = header.Value.ToArray();
                            preview.Request = new HttpRequestPreview(httpRequestMessage.Method.Method,
                                httpRequestMessage.RequestUri!.AbsoluteUri, responseMessage.Version, headers,
                                requestPreview?.ToArray() ?? Array.Empty<byte>(), requestPreview?.Truncated ?? false,
                                requestPreview?.TotalBodyBytes ?? 0);
                        }

                        // Extract connection timing: use OPTIONS timing if available, otherwise extract from actual request
                        var requestTiming = _connectionInitService.ExtractTimingFromRequest(httpRequestMessage);

                        // Use OPTIONS timing (from InitializeConnection) if connection was reused, otherwise use actual request timing
                        dnsResolutionTime = optionsTiming.DnsResolutionMs > 0 ? optionsTiming.DnsResolutionMs : requestTiming.DnsResolutionMs;
                        tcpHandshakeTime = optionsTiming.TcpHandshakeMs > 0 ? optionsTiming.TcpHandshakeMs : requestTiming.TcpHandshakeMs;
                        tlsHandshakeTime = optionsTiming.TlsHandshakeMs > 0 ? optionsTiming.TlsHandshakeMs : requestTiming.TlsHandshakeMs;

                        if (httpRequestMessage.Options.TryGetValue(new HttpRequestOptionsKey<double>("UploadTime"), out var upload))
                        {
                            uploadTime = upload;
                        }

                        #region Take Content Caching Decesion
                        string contentType = responseMessage?.Content?.Headers?.ContentType?.MediaType;
                        MimeType mimeType = MimeTypeExtensions.FromContentType(contentType);
                        bool captureResponse = httpRequestEntity.Capture != null && httpRequestEntity.Capture.IsValid;
                        bool cacheResponse = (mimeType == MimeType.TextHtml && httpRequestEntity.DownloadHtmlEmbeddedResources) || captureResponse;
                        #endregion

                        //Read the Response and total time spent to read the data represented as timespan
                        // Received bytes (iteration + host) are reported per-chunk inside ProcessResponseAsync
                        (HttpResponse.SetupCommand command, double _, downStreamTime) = (await _responseProcessingService.ProcessResponseAsync(responseMessage, httpRequestEntity, cacheResponse, SessionId, resolvedHostKey, linkedCts.Token, preview));
                        HttpResponse.SetupCommand responseCommand = command;


                        #region Capture Response
                        if (captureResponse)
                        {
                            var key = $"{httpRequestEntity.Capture.To}-{(httpRequestEntity.Capture.MakeGlobal != true ? this.SessionId : string.Empty)}";
                            var lockHandle = httpRequestEntity.CaptureEveryResponse
                                ? await _variablelocker.LockAsync(key, token)
                                : await _variablelocker.LockOrNullAsync(key, 0, token);
                            if (lockHandle != null) // Successfully acquired lock
                            {
                                using (lockHandle)
                                {
                                    // Check if variable is already cached - skip processing if so
                                    var cacheKey = $"{CachePrefixes.Variable}{key}";
                                    var cachedVariable = httpRequestEntity.CaptureEveryResponse
                                        ? null
                                        : await _httpResponseVariableHolderCacheInstance.GetItemAsync(cacheKey);
                                    if (cachedVariable == null)
                                    {
                                        var rawContent = await _memoryCacheService.GetItemAsync($"{CachePrefixes.Content}{httpRequestEntity.Id}-{SessionId}");
                                        bool typeDetected = httpRequestEntity.Capture.As.TryToVariableType(out VariableType type);

                                        // auto detect type if type if not provided, if not detected; default to string if not
                                        if (!typeDetected)
                                        {
                                            switch (mimeType)
                                            {
                                                case MimeType.ApplicationJson:
                                                    type = VariableType.JsonString;
                                                    break;
                                                case MimeType.RawXml:
                                                case MimeType.TextXml:
                                                case MimeType.ApplicationXml:
                                                    type = VariableType.XmlString;
                                                    break;
                                                case MimeType.TextCsv:
                                                    type = VariableType.CsvString;
                                                    break;
                                                default:
                                                    type = VariableType.String;
                                                    break;
                                            }
                                        }

                                        var responseVariableHolder =
                                            await _sessionManager.GetVariableAsync(this.SessionId, httpRequestEntity.Capture.To, token);

                                        if (responseVariableHolder is null)
                                        {
                                            if (await _variableManager.GetAsync(httpRequestEntity.Capture.To, token) is IHttpResponseVariableHolder httpResponseVariable)
                                            {
                                                responseVariableHolder = httpResponseVariable;
                                            }
                                        }

                                        var bodyVariableHolder = ((IHttpResponseVariableHolder)responseVariableHolder)?.Body;
                                        var responseVariableMaintainer = responseVariableHolder?.Maintainer != null ? ((HttpResponseVariableHolder.VMaintainer)responseVariableHolder.Maintainer) : new HttpResponseVariableHolder.VMaintainer(_placeholderResolverService, _logger, _runtimeOperationIdProvider);
                                        var stringVariableMaintainer = bodyVariableHolder?.Maintainer != null ? ((StringVariableHolder.VMaintainer)bodyVariableHolder?.Maintainer) : new StringVariableHolder.VMaintainer(_placeholderResolverService, _logger, _runtimeOperationIdProvider);


                                        bodyVariableHolder = rawContent != null ?
                                            (IStringVariableHolder)await stringVariableMaintainer
                                            .WithType(type)
                                            .WithPattern(httpRequestEntity.Capture.Regex)
                                            .WithRawValue(rawContent)
                                            .UpdateAsync(token)
                                        : null;


                                        responseVariableHolder = await responseVariableMaintainer
                                             .WithBody(bodyVariableHolder)
                                             .WithStatusCode(responseMessage.StatusCode)
                                             .WithStatusReason(responseMessage.ReasonPhrase)
                                             .WithHeaders(responseMessage.Headers.Concat(responseMessage.Content.Headers)
                                                 .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
                                                 .ToDictionary(group => group.Key, group => group.SelectMany(header => header.Value)))
                                             .UpdateAsync(token);


                                        if (httpRequestEntity.Capture.MakeGlobal == true)
                                        {
                                            responseVariableHolder = await responseVariableMaintainer.SetGlobal().UpdateAsync(token);
                                            await _logger.LogAsync(_runtimeOperationIdProvider.OperationId, $"Setting {(MimeTypeExtensions.IsTextContent(mimeType) ? rawContent : "BinaryContent ")} to {httpRequestEntity.Capture.To} as a global variable", LPSLoggingLevel.Verbose, linkedCts.Token);
                                            await _variableManager.PutAsync(httpRequestEntity.Capture.To, responseVariableHolder, token);
                                        }
                                        else
                                        {
                                            await _logger.LogAsync(_runtimeOperationIdProvider.OperationId, $"Setting {(MimeTypeExtensions.IsTextContent(mimeType) ? rawContent : "BinaryContent ")} to {httpRequestEntity.Capture.To} under Session {this.SessionId}", LPSLoggingLevel.Verbose, linkedCts.Token);
                                            await _sessionManager.PutVariableAsync(this.SessionId, httpRequestEntity.Capture.To, responseVariableHolder, linkedCts.Token);
                                        }

                                        // Cache the variable for 5 seconds to prevent redundant updates
                                        if (!httpRequestEntity.CaptureEveryResponse)
                                            await _httpResponseVariableHolderCacheInstance.SetItemAsync(cacheKey, (HttpResponseVariableHolder)responseVariableHolder, TimeSpan.FromSeconds(5));
                                    }

                                }
                            }
                        }
                        #endregion

                        // Download Html Embdedded Resources, conditonally
                        (bool hasDownloaded, htmlDownloadTime) = await TryDownloadHtmlResourcesAsync(responseCommand, httpRequestEntity, client, resolvedHostKey, linkedCts.Token);
                        // Total time includes connection establishment (DNS/TCP/TLS) + TTFB + Download + HTML resources
                        var connectionTime = TimeSpan.FromMilliseconds(dnsResolutionTime + tcpHandshakeTime + tlsHandshakeTime);
                        responseCommand.TotalTime = timeToHeadersWatch.Elapsed + htmlDownloadTime + downStreamTime + connectionTime;
                        lpsHttpResponse = new HttpResponse(responseCommand, _logger, _runtimeOperationIdProvider);
                        lpsHttpResponse.SetHttpRequest(httpRequestEntity);

                        double waitingTime = Math.Max(0, timeToHeadersWatch.Elapsed.TotalMilliseconds - uploadTime);
                        if (preview == null && _metricsService != null && _hostMetricsService != null)
                        {
                            //Update Response Break Down Metrics
                            await _metricsService.TryUpdateResponseMetricsAsync(httpRequestEntity.Id, responseCommand, linkedCts.Token);
                            await _hostMetricsService.UpdateResponseAsync(resolvedHostKey, httpRequestEntity.Id, responseCommand, linkedCts.Token);
                            await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.ReceivingTime, downStreamTime.TotalMilliseconds, linkedCts.Token); // RENAMED
                            await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.ReceivingTime, downStreamTime.TotalMilliseconds, linkedCts.Token);
                            await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.TotalTime, responseCommand.TotalTime.TotalMilliseconds, linkedCts.Token);
                            await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.TotalTime, responseCommand.TotalTime.TotalMilliseconds, linkedCts.Token);

                            // Update TCP, TLS, Upload (Sending), TTFB, and Waiting Time metrics
                            await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.TCPHandshakeTime, tcpHandshakeTime, linkedCts.Token);
                            await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.TCPHandshakeTime, tcpHandshakeTime, linkedCts.Token);
                            await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.TLSHandshakeTime, tlsHandshakeTime, linkedCts.Token);
                            await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.TLSHandshakeTime, tlsHandshakeTime, linkedCts.Token);
                            await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.SendingTime, uploadTime, linkedCts.Token); // RENAMED
                            await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.SendingTime, uploadTime, linkedCts.Token);
                            var ttfb = timeToHeadersWatch.Elapsed.TotalMilliseconds + dnsResolutionTime + tcpHandshakeTime + tlsHandshakeTime;
                            await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.TimeToFirstByte, ttfb, linkedCts.Token);
                            await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.TimeToFirstByte, ttfb, linkedCts.Token);

                            // Calculate and update Waiting Time (TTFB - DNS - TCP - TLS - Upload)
                            await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.WaitingTime, waitingTime, linkedCts.Token);
                            await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.WaitingTime, waitingTime, linkedCts.Token);

                            // Extract and update Server Time from response header (if configured)
                            if (ServerTimingParser.TryParse(responseMessage.Headers, _serverTimeHeader, _serverTimeFormat, out var serverTimeBreakdown))
                            {
                                // Always report the total server time
                                if (serverTimeBreakdown.Total > 0)
                                {
                                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.ServerTime, serverTimeBreakdown.Total, linkedCts.Token);
                                    await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.ServerTime, serverTimeBreakdown.Total, linkedCts.Token);
                                }

                                // Report breakdown metrics if available (from Server-Timing header)
                                if (serverTimeBreakdown.DB > 0)
                                {
                                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.ServerTimeDB, serverTimeBreakdown.DB, linkedCts.Token);
                                    await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.ServerTimeDB, serverTimeBreakdown.DB, linkedCts.Token);
                                }
                                if (serverTimeBreakdown.Cache > 0)
                                {
                                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.ServerTimeCache, serverTimeBreakdown.Cache, linkedCts.Token);
                                    await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.ServerTimeCache, serverTimeBreakdown.Cache, linkedCts.Token);
                                }
                                if (serverTimeBreakdown.App > 0)
                                {
                                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.ServerTimeApp, serverTimeBreakdown.App, linkedCts.Token);
                                    await _hostMetricsService.UpdateDurationAsync(resolvedHostKey, DurationMetricType.ServerTimeApp, serverTimeBreakdown.App, linkedCts.Token);
                                }
                            }

                            //Update Throughput Metrics
                            await _metricsService.TryDecreaseConnectionsCountAsync(httpRequestEntity.Id, linkedCts.Token);
                            await _hostMetricsService.DecreaseConnectionsCountAsync(resolvedHostKey, linkedCts.Token);
                        }
                        await _logger.LogAsync(_runtimeOperationIdProvider.OperationId, $"{RequestLogContext(httpRequestEntity, attempt)} - Response received: {httpRequestMessage?.Method} {httpRequestMessage?.RequestUri} Http/{httpRequestMessage?.Version}\n\tTotal Time: {responseCommand?.TotalTime.TotalMilliseconds} MS\n\tTTFB: {timeToHeadersWatch.Elapsed.TotalMilliseconds} MS\n\tWaiting: {waitingTime} MS\n\tDNS Resolution: {dnsResolutionTime} MS\n\tTCP Handshake: {tcpHandshakeTime} MS\n\tTLS Handshake: {tlsHandshakeTime} MS\n\tSending: {uploadTime} MS\n\tStatus Code: {(int)responseMessage?.StatusCode} Reason: {responseMessage?.ReasonPhrase}\n\tSaved Response File: {responseCommand?.LocationToResponse}\n\tResponse Headers: {responseMessage?.Headers}{responseMessage?.Content?.Headers}", LPSLoggingLevel.Verbose, token);
                    }
                }
            }
            catch (Exception ex)
            {
                if (logRequestDetails && !requestDetailsLogged && httpRequestMessage != null)
                    await LogResolvedRequestAsync(requestLog ?? BuildResolvedRequestLog(httpRequestEntity, httpRequestMessage, attempt),
                        requestPreview, CancellationToken.None);
                if (preview == null && _metricsService != null && _hostMetricsService != null)
                {
                    //Decrease Connections On Failure
                    await _metricsService.TryDecreaseConnectionsCountAsync(httpRequestEntity.Id, token);
                    if (hostKey != null)
                        await _hostMetricsService.DecreaseConnectionsCountAsync(hostKey.Value, token);
                }

                HttpResponse.SetupCommand lpsResponseCommand = new()
                {
                    StatusCode = 0,
                    StatusMessage = ex?.InnerException?.Message ?? ex?.Message,
                    LocationToResponse = string.Empty,
                    IsSuccessStatusCode = false,
                    HttpRequestId = httpRequestEntity.Id,
                    TotalTime = timeToHeadersWatch.Elapsed + htmlDownloadTime + downStreamTime,
                };

                lpsHttpResponse = new HttpResponse(lpsResponseCommand, _logger, _runtimeOperationIdProvider);
                lpsHttpResponse.SetHttpRequest(httpRequestEntity);
                if (preview == null && _metricsService != null && _hostMetricsService != null)
                {
                    await _metricsService.TryUpdateResponseMetricsAsync(httpRequestEntity.Id, lpsResponseCommand, token);
                    if (hostKey != null)
                        await _hostMetricsService.UpdateResponseAsync(hostKey.Value, httpRequestEntity.Id, lpsResponseCommand, token);
                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.ReceivingTime, downStreamTime.TotalMilliseconds, token); // RENAMED
                    if (hostKey != null)
                        await _hostMetricsService.UpdateDurationAsync(hostKey.Value, DurationMetricType.ReceivingTime, downStreamTime.TotalMilliseconds, token);
                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.TotalTime, lpsResponseCommand.TotalTime.TotalMilliseconds, token);
                    if (hostKey != null)
                        await _hostMetricsService.UpdateDurationAsync(hostKey.Value, DurationMetricType.TotalTime, lpsResponseCommand.TotalTime.TotalMilliseconds, token);

                    // Update TCP, TLS, Sending, and Waiting metrics even on failure
                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.TCPHandshakeTime, tcpHandshakeTime, token);
                    if (hostKey != null)
                        await _hostMetricsService.UpdateDurationAsync(hostKey.Value, DurationMetricType.TCPHandshakeTime, tcpHandshakeTime, token);
                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.TLSHandshakeTime, tlsHandshakeTime, token);
                    if (hostKey != null)
                        await _hostMetricsService.UpdateDurationAsync(hostKey.Value, DurationMetricType.TLSHandshakeTime, tlsHandshakeTime, token);
                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.SendingTime, uploadTime, token); // RENAMED
                    if (hostKey != null)
                        await _hostMetricsService.UpdateDurationAsync(hostKey.Value, DurationMetricType.SendingTime, uploadTime, token);

                    // Calculate and update Waiting Time even on failure
                    double waitingTime = Math.Max(0, timeToHeadersWatch.Elapsed.TotalMilliseconds - dnsResolutionTime - tcpHandshakeTime - tlsHandshakeTime - uploadTime);
                    await _metricsService.TryUpdateDurationMetricAsync(httpRequestEntity.Id, DurationMetricType.WaitingTime, waitingTime, token);
                    if (hostKey != null)
                        await _hostMetricsService.UpdateDurationAsync(hostKey.Value, DurationMetricType.WaitingTime, waitingTime, token);
                }

                if (ex.Message.Contains("socket") || ex.Message.Contains("buffer") || ex.InnerException != null && (ex.InnerException.Message.Contains("socket") || ex.InnerException.Message.Contains("buffer")))
                {
                    await _logger.LogAsync(_runtimeOperationIdProvider.OperationId, $"Client: {SessionId} - Request ID: {httpRequestEntity.Id} {httpRequestMessage?.Method} {httpRequestMessage?.RequestUri} Http/{httpRequestMessage?.Version}\n\t  The request (ID: {httpRequestEntity.Id}) failed with the following exception  {(ex.InnerException != null ? ex.InnerException.Message : string.Empty)} \n\t  {ex.Message} \n  {ex.StackTrace}", LPSLoggingLevel.Critical, token);
                }

                await _logger.LogAsync(_runtimeOperationIdProvider.OperationId, $"{RequestLogContext(httpRequestEntity, attempt)} - {httpRequestMessage?.Method} {httpRequestMessage?.RequestUri} Http/{httpRequestMessage?.Version}\n\t The request failed with the following exception  {(ex.InnerException != null ? ex.InnerException.Message : string.Empty)} \n\t  {ex.Message} \n  {ex.StackTrace}", LPSLoggingLevel.Error, token);
                throw;
            }
            finally
            {
                if (requestPreview != null && !ReferenceEquals(httpRequestMessage?.Content, requestPreview))
                    requestPreview.Dispose();
                httpRequestMessage?.Dispose();
                clientCertificate?.Dispose();
            }
            return lpsHttpResponse;
        }

        public void Dispose()
        {
            if (_ownsHttpClient)
                httpClient.Dispose();
        }

        private string RequestLogContext(HttpRequest request, int attempt) =>
            $"Client: {SessionId} - Request ID: {request.Id} - Request: '{request.Name}' - Attempt: {attempt}";

        private sealed record ResolvedRequestLog(string Details, bool HasBody, string? MediaType, string? Charset);

        private ResolvedRequestLog BuildResolvedRequestLog(HttpRequest request, HttpRequestMessage message, int attempt)
        {
            var log = new StringBuilder();
            log.AppendLine($"{RequestLogContext(request, attempt)} - Resolved request details");
            log.AppendLine($"Method: {message.Method}");
            log.AppendLine($"URL: {message.RequestUri}");
            log.AppendLine($"HTTP version requested: {message.Version}");
            log.AppendLine("Request Headers (HTTP client; transport-managed headers may be omitted):");
            AppendHeaders(message.Headers);
            if (message.Content != null)
                AppendHeaders(message.Content.Headers);
            return new(log.ToString(), message.Content != null,
                message.Content?.Headers.ContentType?.MediaType, message.Content?.Headers.ContentType?.CharSet);

            void AppendHeaders(HttpHeaders headers)
            {
                foreach (var header in headers)
                {
                    var sensitive = header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                        header.Key.Equals("X-Api-Key", StringComparison.OrdinalIgnoreCase);
                    log.AppendLine($"{header.Key}: {(sensitive ? "[redacted]" : string.Join(", ", header.Value))}");
                }
            }
        }

        private Task LogResolvedRequestAsync(ResolvedRequestLog request, RequestPreviewContent? body, CancellationToken token)
        {
            var log = new StringBuilder(request.Details);
            if (!request.HasBody)
                log.AppendLine("Request Body: (empty)");
            else if (!_logRequestBody)
                log.AppendLine("Request Body: (not logged; enable HttpClient.LogRequestBody for diagnostics)");
            else if (body != null)
            {
                var bytes = body.ToArray();
                var charset = request.Charset?.Trim('"');
                var text = (charset == null || charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase) ||
                    charset.Equals("utf8", StringComparison.OrdinalIgnoreCase)) &&
                    (request.MediaType == null || request.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                    request.MediaType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                    request.MediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                    request.MediaType is "application/javascript" or "application/x-www-form-urlencoded");
                log.AppendLine($"Request Body ({(text ? "UTF-8 text" : "Base64")}): {body.TotalBodyBytes} serialized bytes; {bytes.Length} bytes captured{(body.Truncated ? " (truncated)" : "")}");
                log.AppendLine(text ? Encoding.UTF8.GetString(bytes) : Convert.ToBase64String(bytes));
            }
            else
                log.AppendLine("Request Body: (not serialized)");
            return _logger.LogAsync(_runtimeOperationIdProvider.OperationId, log.ToString(), LPSLoggingLevel.Verbose, token);
        }

        private HttpContent WrapWithProgressContentAsync(HttpRequest request, HttpContent content, HttpRequestMessage httpRequestMessage, HostKey hostKey, CancellationToken token)
        {
            if (content is null)
            {
                throw new ArgumentNullException(nameof(content));
            }

            var progress = new Progress<long>(async (bytesRead) =>
            {
                await _metricsService.TryUpdateDataSentAsync(request.Id, bytesRead, token);
                await _hostMetricsService.UpdateDataSentAsync(hostKey, bytesRead, token);
            });

            return new ProgressContent(content, progress, httpRequestMessage, token);
        }

        private async Task<(bool, TimeSpan)> TryDownloadHtmlResourcesAsync(HttpResponse.SetupCommand responseCommand, HttpRequest httpRequest, HttpClient client, HostKey hostKey, CancellationToken token = default)
        {
            Stopwatch downloadWatch = new();

            if (!httpRequest.DownloadHtmlEmbeddedResources)
            {
                return (false, TimeSpan.FromSeconds(0));
            }

            try
            {
                if (responseCommand.ContentType == MimeType.TextHtml && responseCommand.IsSuccessStatusCode && httpRequest.Id == responseCommand.HttpRequestId)
                {
                    downloadWatch.Start();
                    var htmlResourceDownloader = new HtmlResourceDownloaderService(_logger, _runtimeOperationIdProvider, client, _metricsService, _memoryCacheService, _hostMetricsService, hostKey);
                    await htmlResourceDownloader.DownloadResourcesAsync(httpRequest.Url.Url, httpRequest.Id, SessionId, token);
                    downloadWatch.Stop();
                }
                return (true, downloadWatch.Elapsed);
            }
            catch (Exception ex)
            {
                _ = _logger.LogAsync(_runtimeOperationIdProvider.OperationId, ex.Message, LPSLoggingLevel.Error, token);
                return (false, downloadWatch.Elapsed);
            }
        }

    }
}