using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LPS.Domain.LPSSession;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.LPSClients.Certificates;
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.UI.Common.DTOs;
using LPS.UI.Core.Build.Services;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceRequestService(HttpClient client, IWorkspaceSettingsService settings) : IWorkspaceRequestService
{
    private const int MaximumBodyBytes = 1024 * 1024;

    public async Task<WorkspaceRequestResult> SendAsync(HttpRequestDto request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Uri.TryCreate(request.URL, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            throw new ArgumentException("Enter an absolute HTTP or HTTPS request URL.");
        var method = request.HttpMethod?.ToUpperInvariant();
        if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS"))
            throw new ArgumentException("Choose a supported HTTP method.");
        if (request.HttpVersion is not ("1.1" or "2.0"))
            throw new ArgumentException("Choose HTTP 1.1 or 2.0.");
        if (!string.IsNullOrWhiteSpace(request.ClientCertificatePath) && uri.Scheme != "https")
            throw new ArgumentException("Client certificate authentication requires an HTTPS request URL.");

        using var message = MessageService.CreateRequestMessage(request.URL, method, request.HttpVersion,
            string.Equals(request.SupportH2C, "true", StringComparison.OrdinalIgnoreCase));
        if (MessageService.SupportsContent(method) && request.Payload != null)
        {
            try
            {
                message.Content = PayloadContentFactory.Create(await PayloadLoader.LoadAsync(request.Payload, token));
            }
            catch (IOException exception)
            {
                throw new ArgumentException("The payload file could not be read. Choose the file again or check its local path.", exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new ArgumentException("The payload file could not be read. Check its access permissions.", exception);
            }
        }
        var httpSettings = (await settings.GetAsync(token)).Settings.HttpClient;
        var defaults = HttpClientConfiguration.GetDefaultInstance();
        try
        {
            foreach (var header in request.HttpHeaders ?? [])
                HttpHeadersService.ApplyHeader(message, header.Key, header.Value,
                    httpSettings?.HeaderValidationMode ?? defaults.HeaderMode,
                    httpSettings?.AllowHostOverride ?? defaults.AllowHostOverride);
        }
        catch (NotSupportedException exception)
        {
            throw new ArgumentException(exception.Message, exception);
        }

        using var certificate = LoadCertificate(request);
        // Do not reuse TLS connections across requests with different client identities.
        using var certificateClient = certificate == null ? null : new HttpClient(CreateCertificateHandler(certificate)) { Timeout = client.Timeout };
        var sender = certificateClient ?? client;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation.CancelAfter(client.Timeout);
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await sender.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
            var buffer = new byte[MaximumBodyBytes + 1];
            var received = 0;
            while (received < buffer.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(received), cancellation.Token);
                if (count == 0) break;
                received += count;
            }
            var length = Math.Min(received, MaximumBodyBytes);
            var contentType = response.Content.Headers.ContentType;
            var mediaType = contentType?.MediaType;
            var text = mediaType == null || mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)
                || mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase)
                || mediaType is "application/javascript" or "application/x-www-form-urlencoded";
            using var content = new ByteArrayContent(buffer, 0, length);
            content.Headers.ContentType = contentType;
            var body = text ? await content.ReadAsStringAsync(cancellation.Token) : Convert.ToBase64String(buffer, 0, length);
            var headers = response.Headers.Concat(response.Content.Headers)
                .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.SelectMany(header => header.Value).ToArray(), StringComparer.OrdinalIgnoreCase);
            return new WorkspaceRequestResult((int)response.StatusCode, response.ReasonPhrase ?? "", response.Version.ToString(),
                headers, body, text ? "text" : "base64", length, received > MaximumBodyBytes, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The API request timed out.");
        }
    }

    private static X509Certificate2? LoadCertificate(HttpRequestDto request)
    {
        if (string.IsNullOrWhiteSpace(request.ClientCertificatePath)) return null;
        X509Certificate2 certificate;
        try
        {
            certificate = ClientCertificateLoader.Load(request.ClientCertificatePath, request.ClientCertificatePassword);
        }
        catch (CryptographicException exception)
        {
            throw new ArgumentException("The client certificate could not be opened. Check the file and its password.", exception);
        }
        catch (IOException exception)
        {
            throw new ArgumentException("The client certificate file could not be read. Choose the file again.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new ArgumentException("The client certificate file could not be read. Check its access permissions.", exception);
        }
        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new ArgumentException("The client certificate has no private key. Choose a PFX or P12 containing its private key.");
        }
        return certificate;
    }

    internal static SocketsHttpHandler CreateCertificateHandler(X509Certificate2 certificate) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        SslOptions = new() { ClientCertificates = new X509CertificateCollection { certificate } }
    };
}