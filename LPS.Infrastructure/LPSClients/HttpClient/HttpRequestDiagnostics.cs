using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;

namespace LPS.Infrastructure.LPSClients;

/// <summary>Records one request attempt for logs and sent-request previews without executing it.</summary>
internal sealed class HttpRequestDiagnostics(
    HttpRequest request, string sessionId, int attempt, ILogger logger, IRuntimeOperationIdProvider operation,
    bool logBody, int? previewBytes = null)
{
    private const int MaximumLoggedBodyBytes = 16 * 1024;
    private readonly bool _verbose = logger.IsEnabled(LPSLoggingLevel.Verbose);
    private RequestBodyCaptureContent? _body;
    private ResolvedRequestLog? _resolved;
    private bool _requestLogged;
    private string Context => $"Client: {sessionId} - Request ID: {request.Id} - Request: '{request.Name}' - Attempt: {attempt}";
    public HttpRequestPreview? RequestPreview { get; private set; }

    /// <summary>Attaches a bounded body copy only when logging or sent-request inspection needs it.</summary>
    public void TrackBody(HttpRequestMessage message)
    {
        if (message.Content != null && (previewBytes != null || (logBody && _verbose)))
        {
            _body = new RequestBodyCaptureContent(message.Content, previewBytes ?? MaximumLoggedBodyBytes);
            message.Content = _body;
        }
    }

    public void Sending(HttpRequestMessage message)
    {
        if (_verbose)
            _resolved = BuildResolvedRequestLog(message);
    }

    public async Task SentAsync(HttpRequestMessage message, Version version, CancellationToken token)
    {
        await LogRequestAsync(message, token);
        if (previewBytes != null)
        {
            var headers = message.Headers.ToDictionary(header => header.Key,
                header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            if (message.Content != null)
                foreach (var header in message.Content.Headers)
                    headers[header.Key] = header.Value.ToArray();
            RequestPreview = new(message.Method.Method, message.RequestUri!.AbsoluteUri, version, headers,
                _body?.ToArray() ?? Array.Empty<byte>(), _body?.Truncated ?? false, _body?.TotalBodyBytes ?? 0);
        }
    }

    public Task LogResponseAsync(HttpRequestMessage message, HttpResponseMessage response,
        HttpResponse.SetupCommand command, HttpRequestTiming timing, CancellationToken token)
        => logger.LogAsync(operation.OperationId,
            $"{Context} - Response received: {message.Method} {message.RequestUri} Http/{response.Version}\n\tTotal Time: {command.TotalTime.TotalMilliseconds} MS\n\tTTFB: {timing.Headers.TotalMilliseconds} MS\n\tWaiting: {timing.Waiting} MS\n\tDNS Resolution: {timing.Dns} MS\n\tTCP Handshake: {timing.Tcp} MS\n\tTLS Handshake: {timing.Tls} MS\n\tSending: {timing.Sending} MS\n\tStatus Code: {(int)response.StatusCode} Reason: {response.ReasonPhrase}\n\tSaved Response File: {command.LocationToResponse}\n\tResponse Headers: {response.Headers}{response.Content.Headers}",
            LPSLoggingLevel.Verbose, token);

    public async Task FailedAsync(HttpRequestMessage? message, Exception error, CancellationToken token)
    {
        if (error.Message.Contains("socket") || error.Message.Contains("buffer") ||
            error.InnerException != null && (error.InnerException.Message.Contains("socket") || error.InnerException.Message.Contains("buffer")))
            await logger.LogAsync(operation.OperationId,
                $"Client: {sessionId} - Request ID: {request.Id} {message?.Method} {message?.RequestUri} Http/{message?.Version}\n\t  The request (ID: {request.Id}) failed with the following exception {error.InnerException?.Message}\n\t{error.Message}\n{error.StackTrace}",
                LPSLoggingLevel.Critical, token);
        await logger.LogAsync(operation.OperationId,
            $"{Context} - {message?.Method} {message?.RequestUri} Http/{message?.Version}\n\t The request failed with the following exception {error.InnerException?.Message}\n\t{error.Message}\n{error.StackTrace}",
            LPSLoggingLevel.Error, token);
    }

    public Task LogPendingRequestAsync(HttpRequestMessage? message)
        => message == null ? Task.CompletedTask : LogRequestAsync(message, CancellationToken.None);

    public void DisposeDetachedBody(HttpRequestMessage? message)
    {
        if (_body != null && !ReferenceEquals(message?.Content, _body))
            _body.Dispose();
    }

    private sealed record ResolvedRequestLog(string Details, bool HasBody, string? MediaType, string? Charset);

    private ResolvedRequestLog BuildResolvedRequestLog(HttpRequestMessage message)
    {
        var log = new StringBuilder();
        log.AppendLine($"{Context} - Resolved request details");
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

    private Task LogRequestAsync(HttpRequestMessage message, CancellationToken token)
    {
        if (!_verbose || _requestLogged)
            return Task.CompletedTask;
        _requestLogged = true;
        var resolved = _resolved ?? BuildResolvedRequestLog(message);
        var log = new StringBuilder(resolved.Details);
        if (!resolved.HasBody)
            log.AppendLine("Request Body: (empty)");
        else if (!logBody)
            log.AppendLine("Request Body: (not logged; enable HttpClient.LogRequestBody for diagnostics)");
        else if (_body != null)
        {
            var captured = _body.ToArray();
            var bytes = captured.AsSpan(0, Math.Min(captured.Length, MaximumLoggedBodyBytes));
            var charset = resolved.Charset?.Trim('"');
            var text = (charset == null || charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase) ||
                charset.Equals("utf8", StringComparison.OrdinalIgnoreCase)) &&
                (resolved.MediaType == null || resolved.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                resolved.MediaType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                resolved.MediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
                resolved.MediaType is "application/javascript" or "application/x-www-form-urlencoded");
            log.AppendLine($"Request Body ({(text ? "UTF-8 text" : "Base64")}): {_body.TotalBodyBytes} serialized bytes; {bytes.Length} bytes captured{(_body.TotalBodyBytes > bytes.Length ? " (truncated)" : "")}");
            log.AppendLine(text ? Encoding.UTF8.GetString(bytes) : Convert.ToBase64String(bytes));
        }
        else
            log.AppendLine("Request Body: (not serialized)");
        return logger.LogAsync(operation.OperationId, log.ToString(), LPSLoggingLevel.Verbose, token);
    }
}
