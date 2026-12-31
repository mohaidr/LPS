using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using LPS.Domain;
using LPS.Infrastructure.Common.Interfaces;

namespace LPS.Infrastructure.LPSClients;

internal static class HttpClientTransportFactory
{
    public static HttpClient Create(ILPSHttpClientConfiguration<HttpRequest> config,
        CookieContainer cookies, X509Certificate2? certificate = null)
        => new(CreateHandler(config, cookies, certificate)) { Timeout = config.Timeout };

    // Each preview owns its handler while its optional cookie container can outlive it.
    internal static HttpClient CreatePreview(ILPSHttpClientConfiguration<HttpRequest> config,
        CookieContainer? cookies, X509Certificate2? certificate = null)
        => new(CreateHandler(config, cookies, certificate, preview: true)) { Timeout = config.Timeout };

    internal static SocketsHttpHandler CreateHandler(ILPSHttpClientConfiguration<HttpRequest> config,
        CookieContainer? cookies, X509Certificate2? certificate = null, bool preview = false)
        => new()
        {
            PooledConnectionLifetime = config.PooledConnectionLifetime,
            PooledConnectionIdleTimeout = config.PooledConnectionIdleTimeout,
            MaxConnectionsPerServer = config.MaxConnectionsPerServer,
            // Preview uses the tab's cookie choice, independently of load runs.
            UseCookies = cookies != null && (preview || config.UseCookies),
            CookieContainer = cookies ?? new CookieContainer(),
            // Test API shows the original redirect response instead of following it.
            AllowAutoRedirect = !preview && config.AllowAutoRedirect,
            MaxAutomaticRedirections = 5,
            EnableMultipleHttp2Connections = config.EnableMultipleHttp2Connections,
            AutomaticDecompression = preview || config.EnableAutomaticDecompression
                ? DecompressionMethods.All
                : DecompressionMethods.None,
            SslOptions =
            {
                RemoteCertificateValidationCallback = config.AllowInvalidServerCertificates
                    ? static (_, _, _, _) => true
                    : null,
                ClientCertificates = certificate != null ? new X509CertificateCollection { certificate } : null
            },
            // Local timing diagnostics must not add trace headers to the recorded request.
            ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator()
        };
}
