using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using LPS.Domain;
using LPS.Infrastructure.Common.Interfaces;

namespace LPS.Infrastructure.LPSClients;

internal static class HttpClientTransportFactory
{
    public static HttpClient Create(ILPSHttpClientConfiguration<HttpRequest> config)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = config.PooledConnectionLifetime,
            PooledConnectionIdleTimeout = config.PooledConnectionIdleTimeout,
            MaxConnectionsPerServer = config.MaxConnectionsPerServer,
            UseCookies = true,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            EnableMultipleHttp2Connections = true,
            ConnectCallback = async (context, token) =>
            {
                var dnsWatch = Stopwatch.StartNew();
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
                dnsWatch.Stop();
                context.InitialRequestMessage.Options.Set(
                    new HttpRequestOptionsKey<double>("DnsResolutionTime"), dnsWatch.Elapsed.TotalMilliseconds);

                var tcpWatch = Stopwatch.StartNew();
                var socket = new Socket(addresses[0].AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                IDisposable connection = socket;
                try
                {
                    await socket.ConnectAsync(addresses[0], context.DnsEndPoint.Port, token);
                    tcpWatch.Stop();
                    context.InitialRequestMessage.Options.Set(
                        new HttpRequestOptionsKey<double>("TcpHandshakeTime"), tcpWatch.Elapsed.TotalMilliseconds);

                    var stream = new NetworkStream(socket, ownsSocket: true);
                    connection = stream;
                    var https = string.Equals(context.InitialRequestMessage.RequestUri?.Scheme,
                        Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port == 443;
                    if (!https)
                    {
                        context.InitialRequestMessage.Options.Set(new HttpRequestOptionsKey<double>("TlsHandshakeTime"), 0d);
                        return stream;
                    }

                    var tlsWatch = Stopwatch.StartNew();
                    var tls = new SslStream(stream, leaveInnerStreamOpen: false,
                        userCertificateValidationCallback: (_, _, _, _) => true);
                    connection = tls;
                    var options = new SslClientAuthenticationOptions { TargetHost = context.DnsEndPoint.Host };
                    if (context.InitialRequestMessage.Options.TryGetValue(
                        new HttpRequestOptionsKey<X509Certificate2>("ClientCertificate"), out var certificate))
                        options.ClientCertificates = new X509CertificateCollection { certificate };

                    await tls.AuthenticateAsClientAsync(options, token);
                    tlsWatch.Stop();
                    context.InitialRequestMessage.Options.Set(
                        new HttpRequestOptionsKey<double>("TlsHandshakeTime"), tlsWatch.Elapsed.TotalMilliseconds);
                    return tls;
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            }
        };
        return new HttpClient(handler) { Timeout = config.Timeout };
    }
}
