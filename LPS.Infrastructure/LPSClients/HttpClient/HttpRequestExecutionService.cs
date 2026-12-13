using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using AsyncKeyedLock;
using LPS.Domain;
using LPS.Domain.Common;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients.CachService;
using LPS.Infrastructure.LPSClients.Certificates;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.Monitoring.Hosts;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using LPS.Infrastructure.VariableServices.VariableHolders;

namespace LPS.Infrastructure.LPSClients;

internal sealed class HttpRequestExecutionService(
    ILogger logger, IRuntimeOperationIdProvider operation, ICacheService<string> bodies,
    ICacheService<IHttpResponseVariableHolder> captures, ISessionManager sessions, IMessageService messages,
    IResponseProcessingService responses, IVariableManager variables, IPlaceholderResolverService resolver,
    ConnectionInitializationService? connectionInitialization = null)
{
    private static int _clientNumber;
    private static readonly AsyncKeyedLocker<string> CaptureLocks = new();
    private readonly ConnectionInitializationService _requestTiming = connectionInitialization ?? new();
    public string SessionId { get; } = Interlocked.Increment(ref _clientNumber).ToString(CultureInfo.InvariantCulture);
    public string GuidId { get; } = Guid.NewGuid().ToString();

    public async Task<HttpResponse> SendAsync(HttpRequest request, HttpClient client,
        HttpRequestDiagnostics diagnostics, CancellationToken token, HttpRequestMetrics? metrics = null,
        ResponseBodyPreview? capture = null,
        Func<HttpResponse.SetupCommand, HostKey, CancellationToken, Task<TimeSpan>>? downloadEmbeddedResourcesAsync = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var headersWatch = new Stopwatch();
        var receiving = TimeSpan.Zero;
        var embeddedResourcesDownloadTime = TimeSpan.Zero;
        double dns = 0, tcp = 0, tls = 0, sending = 0;
        HttpRequestMessage? message = null;
        X509Certificate2? certificate = null;
        HostKey? host = null;
        try
        {
            using var timeout = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            timeout.CancelAfter(client.Timeout);
            (message, _) = await messages.BuildAsync(request, SessionId, linked.Token);
            var resolvedHost = HostKey.From(message.RequestUri);
            host = resolvedHost;
            if (metrics != null && message.Content != null)
                message.Content = metrics.TrackUpload(request, message, resolvedHost, linked.Token);
            diagnostics.TrackBody(message);

            // Externally configured transports own their certificate and connection policies.
            if (connectionInitialization != null && !string.IsNullOrEmpty(request.ClientCertificatePath))
            {
                certificate = ClientCertificateLoader.Load(request.ClientCertificatePath, request.ClientCertificatePassword);
                message.Options.Set(new HttpRequestOptionsKey<X509Certificate2>("ClientCertificate"), certificate);
            }
            if (metrics != null)
                await metrics.StartingAsync(request.Id, resolvedHost, token);
            var optionsTiming = connectionInitialization != null
                ? await connectionInitialization.InitializeConnectionAsync(client, message, logger, linked.Token)
                : new ConnectionTiming(0, 0, 0, false, true);

            diagnostics.Sending(message);
            headersWatch.Start();
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            headersWatch.Stop();
            await diagnostics.SentAsync(message, response.Version, token);

            var requestTiming = _requestTiming.ExtractTimingFromRequest(message);
            dns = optionsTiming.DnsResolutionMs > 0 ? optionsTiming.DnsResolutionMs : requestTiming.DnsResolutionMs;
            tcp = optionsTiming.TcpHandshakeMs > 0 ? optionsTiming.TcpHandshakeMs : requestTiming.TcpHandshakeMs;
            tls = optionsTiming.TlsHandshakeMs > 0 ? optionsTiming.TlsHandshakeMs : requestTiming.TlsHandshakeMs;
            if (message.Options.TryGetValue(new HttpRequestOptionsKey<double>("UploadTime"), out var uploaded))
                sending = uploaded;

            var mime = MimeTypeExtensions.FromContentType(response.Content.Headers.ContentType?.MediaType);
            var captureResponse = request.Capture != null && request.Capture.IsValid;
            var cacheResponse = captureResponse || (mime == MimeType.TextHtml && request.DownloadHtmlEmbeddedResources);
            (HttpResponse.SetupCommand command, _, receiving) = await responses.ProcessResponseAsync(
                response, request, cacheResponse, SessionId, resolvedHost, linked.Token, capture);
            if (captureResponse)
                await CaptureResponseAsync(request, response, mime, token, linked.Token);
            if (downloadEmbeddedResourcesAsync != null)
                embeddedResourcesDownloadTime = await downloadEmbeddedResourcesAsync(command, resolvedHost, linked.Token);

            var connectionTime = TimeSpan.FromMilliseconds(dns + tcp + tls);
            command.TotalTime = headersWatch.Elapsed + embeddedResourcesDownloadTime + receiving + connectionTime;
            var result = new HttpResponse(command, logger, operation);
            result.SetHttpRequest(request);
            var timing = new HttpRequestTiming(headersWatch.Elapsed, receiving, dns, tcp, tls, sending,
                Math.Max(0, headersWatch.Elapsed.TotalMilliseconds - sending));
            if (metrics != null)
                await metrics.CompletedAsync(request, resolvedHost, command, response, timing, linked.Token);
            await diagnostics.LogResponseAsync(message, response, command, timing, token);
            return result;
        }
        catch (Exception error)
        {
            await diagnostics.LogPendingRequestAsync(message);
            var failure = new HttpResponse.SetupCommand
            {
                StatusCode = 0, StatusMessage = error.InnerException?.Message ?? error.Message,
                LocationToResponse = string.Empty, IsSuccessStatusCode = false, HttpRequestId = request.Id,
                TotalTime = headersWatch.Elapsed + embeddedResourcesDownloadTime + receiving
            };
            var timing = new HttpRequestTiming(headersWatch.Elapsed, receiving, dns, tcp, tls, sending,
                Math.Max(0, headersWatch.Elapsed.TotalMilliseconds - dns - tcp - tls - sending));
            if (metrics != null)
                await metrics.FailedAsync(request.Id, host, failure, timing, token);
            await diagnostics.FailedAsync(message, error, token);
            throw;
        }
        finally
        {
            diagnostics.DisposeDetachedBody(message);
            message?.Dispose();
            certificate?.Dispose();
        }
    }

    private async Task CaptureResponseAsync(HttpRequest request, HttpResponseMessage response,
        MimeType mime, CancellationToken token, CancellationToken sendToken)
    {
        var target = request.Capture;
        var key = $"{target.To}-{(target.MakeGlobal != true ? SessionId : string.Empty)}";
        var handle = request.CaptureEveryResponse
            ? await CaptureLocks.LockAsync(key, token)
            : await CaptureLocks.LockOrNullAsync(key, 0, token);
        if (handle == null)
            return;
        using (handle)
        {
            var cacheKey = $"{CachePrefixes.Variable}{key}";
            var existing = request.CaptureEveryResponse ? null : await captures.GetItemAsync(cacheKey);
            if (existing != null)
                return;
            var content = await bodies.GetItemAsync($"{CachePrefixes.Content}{request.Id}-{SessionId}");
            if (!target.As.TryToVariableType(out VariableType type))
                type = mime switch
                {
                    MimeType.ApplicationJson => VariableType.JsonString,
                    MimeType.RawXml or MimeType.TextXml or MimeType.ApplicationXml => VariableType.XmlString,
                    MimeType.TextCsv => VariableType.CsvString,
                    _ => VariableType.String
                };
            var holder = await sessions.GetVariableAsync(SessionId, target.To, token);
            if (holder == null && await variables.GetAsync(target.To, token) is IHttpResponseVariableHolder global)
                holder = global;
            var bodyHolder = (holder as IHttpResponseVariableHolder)?.Body;
            var responseMaintainer = holder?.Maintainer != null
                ? (HttpResponseVariableHolder.VMaintainer)holder.Maintainer
                : new HttpResponseVariableHolder.VMaintainer(resolver, logger, operation);
            var bodyMaintainer = bodyHolder?.Maintainer != null
                ? (StringVariableHolder.VMaintainer)bodyHolder.Maintainer
                : new StringVariableHolder.VMaintainer(resolver, logger, operation);
            bodyHolder = content != null
                ? (IStringVariableHolder)await bodyMaintainer.WithType(type).WithPattern(target.Regex)
                    .WithRawValue(content).UpdateAsync(token)
                : null;
            holder = await responseMaintainer.WithBody(bodyHolder).WithStatusCode(response.StatusCode)
                .WithStatusReason(response.ReasonPhrase)
                .WithHeaders(response.Headers.Concat(response.Content.Headers)
                    .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.SelectMany(header => header.Value)))
                .UpdateAsync(token);
            if (target.MakeGlobal == true)
            {
                holder = await responseMaintainer.SetGlobal().UpdateAsync(token);
                await logger.LogAsync(operation.OperationId,
                    $"Setting {(MimeTypeExtensions.IsTextContent(mime) ? content : "BinaryContent ")} to {target.To} as a global variable",
                    LPSLoggingLevel.Verbose, sendToken);
                await variables.PutAsync(target.To, holder, token);
            }
            else
            {
                await logger.LogAsync(operation.OperationId,
                    $"Setting {(MimeTypeExtensions.IsTextContent(mime) ? content : "BinaryContent ")} to {target.To} under Session {SessionId}",
                    LPSLoggingLevel.Verbose, sendToken);
                await sessions.PutVariableAsync(SessionId, target.To, holder, sendToken);
            }
            if (!request.CaptureEveryResponse)
                await captures.SetItemAsync(cacheKey, (HttpResponseVariableHolder)holder, TimeSpan.FromSeconds(5));
        }
    }
}
