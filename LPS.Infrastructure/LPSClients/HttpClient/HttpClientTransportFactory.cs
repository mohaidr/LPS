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

    internal static SocketsHttpHandler CreateHandler(ILPSHttpClientConfiguration<HttpRequest> config,
        CookieContainer cookies, X509Certificate2? certificate = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = config.PooledConnectionLifetime,
            PooledConnectionIdleTimeout = config.PooledConnectionIdleTimeout,
            MaxConnectionsPerServer = config.MaxConnectionsPerServer,
            UseCookies = true,
            CookieContainer = cookies,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            EnableMultipleHttp2Connections = true,
            // Local timing diagnostics must not add trace headers to the recorded request.
            ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator()
        };
        if (certificate != null)
            handler.SslOptions.ClientCertificates = new X509CertificateCollection { certificate };
        return handler;
    }
}
