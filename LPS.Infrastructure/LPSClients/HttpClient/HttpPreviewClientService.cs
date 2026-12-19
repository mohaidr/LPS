using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;

namespace LPS.Infrastructure.LPSClients;

public interface IHttpPreviewClientService
{
    string SessionId { get; }
    Task<HttpResponsePreview> SendAsync(HttpRequest request, int maximumBodyBytes,
        CancellationToken token = default, HttpClient? transport = null, int attempt = 1);
}

public sealed class HttpPreviewClientService : IHttpPreviewClientService
{
    private readonly HttpRequestExecutionService _execution;
    private readonly HttpClient _client;
    private readonly ILogger _logger;
    private readonly IRuntimeOperationIdProvider _operation;
    private readonly bool _logBody;
    public string SessionId => _execution.SessionId;

    public HttpPreviewClientService(IClientConfiguration<HttpRequest> config,
        ILogger logger, IRuntimeOperationIdProvider operation, ICacheService<string> bodies,
        ICacheService<IHttpResponseVariableHolder> captures, ISessionManager sessions,
        IMessageService messages, IResponseProcessingService responses, IVariableManager variables,
        IPlaceholderResolverService resolver, HttpClient client)
    {
        _client = client;
        _logger = logger;
        _operation = operation;
        _logBody = ((ILPSHttpClientConfiguration<HttpRequest>)config).LogRequestBody;
        _execution = new(logger, operation, bodies, captures, sessions, messages, responses, variables, resolver);
    }

    public async Task<HttpResponsePreview> SendAsync(HttpRequest request, int maximumBodyBytes,
        CancellationToken token = default, HttpClient? transport = null, int attempt = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
        using var body = new BoundedBodyBuffer(maximumBodyBytes);
        var diagnostics = new HttpRequestDiagnostics(request, SessionId, attempt, _logger, _operation, _logBody, maximumBodyBytes);
        var response = await _execution.SendAsync(request, transport ?? _client, diagnostics, token, capture: body);
        return new(response, body.HttpVersion, body.Headers, body.ToArray(), body.Truncated, diagnostics.RequestPreview);
    }
}
