using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Domain.Common;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients.EmbeddedResourcesServices;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.Monitoring.Hosts;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;

namespace LPS.Infrastructure.LPSClients;

public sealed class HttpClientService : IRequestAttemptClientService<HttpRequest, HttpResponse>, IDisposable
{
    private readonly HttpClient httpClient;
    private readonly bool _ownsHttpClient;
    private readonly HttpRequestExecutionService _execution;
    private readonly HttpRequestMetrics? _metrics;
    private readonly ILogger _logger;
    private readonly IRuntimeOperationIdProvider _operation;
    private readonly ICacheService<string> _bodies;
    private readonly IMetricsService? _iterationMetrics;
    private readonly IHostMetricsService? _hostMetrics;
    private readonly bool _logBody;
    public string SessionId => _execution.SessionId;
    public string GuidId => _execution.GuidId;

    public HttpClientService(IClientConfiguration<HttpRequest> config,
        ILogger logger, IRuntimeOperationIdProvider runtimeOperationIdProvider,
        ICacheService<string> memoryCacheService,
        ICacheService<IHttpResponseVariableHolder> httpResponseVariableHolderCacheInstance,
        ISessionManager sessionManager, IMessageService messageService,
        IMetricsService? metricsService, IHostMetricsService? hostMetricsService,
        IResponseProcessingService responseProcessingService, IVariableManager variableManager,
        IPlaceholderResolverService placeholderResolver, HttpClient? client = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var settings = (ILPSHttpClientConfiguration<HttpRequest>)config;
        httpClient = client ?? HttpClientTransportFactory.Create(settings);
        _ownsHttpClient = client == null;
        _logger = logger;
        _operation = runtimeOperationIdProvider;
        _bodies = memoryCacheService;
        _iterationMetrics = metricsService;
        _hostMetrics = hostMetricsService;
        _logBody = settings.LogRequestBody;
        _metrics = metricsService != null && hostMetricsService != null
            ? new(metricsService, hostMetricsService, settings.ServerTimeHeader, settings.ServerTimeFormat) : null;
        _execution = new(logger, runtimeOperationIdProvider, memoryCacheService,
            httpResponseVariableHolderCacheInstance, sessionManager, messageService, responseProcessingService,
            variableManager, placeholderResolver, _ownsHttpClient ? new ConnectionInitializationService() : null);
    }

    public Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken token = default)
        => SendAsync(request, 1, token);

    public Task<HttpResponse> SendAsync(HttpRequest request, int attempt, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
        var diagnostics = new HttpRequestDiagnostics(request, SessionId, attempt, _logger, _operation, _logBody);
        return _execution.SendAsync(request, httpClient, diagnostics, token, _metrics,
            downloadEmbeddedResourcesAsync: request.DownloadHtmlEmbeddedResources
                ? (response, host, cancellation) => DownloadResourcesAsync(request, response, host, cancellation) : null);
    }

    private async Task<TimeSpan> DownloadResourcesAsync(HttpRequest request, HttpResponse.SetupCommand response,
        HostKey host, CancellationToken token)
    {
        var watch = new Stopwatch();
        try
        {
            if (response.ContentType == MimeType.TextHtml && response.IsSuccessStatusCode && request.Id == response.HttpRequestId)
            {
                watch.Start();
                var downloader = new HtmlResourceDownloaderService(_logger, _operation, httpClient,
                    _iterationMetrics, _bodies, _hostMetrics, host);
                await downloader.DownloadResourcesAsync(request.Url.Url, request.Id, SessionId, token);
                watch.Stop();
            }
            return watch.Elapsed;
        }
        catch (Exception error)
        {
            _ = _logger.LogAsync(_operation.OperationId, error.Message, LPSLoggingLevel.Error, token);
            return watch.Elapsed;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            httpClient.Dispose();
    }
}
