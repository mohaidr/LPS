using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.LPSClients.CachService;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using Moq;

namespace LPS.UnitTest;

public class HttpClientConnectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TlsFailureOrCancellation_ClosesTheConnectionBeforeClientDisposal(bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var service = CreateService();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var connecting = ConnectAsync(service, request, cancellation.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        var network = peer.GetStream();
        var header = new byte[5];
        await network.ReadExactlyAsync(header, deadline.Token);
        Assert.Equal(0x16, header[0]);
        await network.ReadExactlyAsync(new byte[(header[3] << 8) | header[4]], deadline.Token);

        if (cancel)
        {
            cancellation.Cancel();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        else
        {
            // A fatal handshake_failure alert rejects TLS without closing the server's socket.
            await network.WriteAsync(new byte[] { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x28 }, deadline.Token);
            await Assert.ThrowsAsync<AuthenticationException>(() => connecting);
        }

        await AssertPeerClosedAsync(network);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulRequests_ReuseTheConnectionUntilClientDisposal(bool https)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var service = CreateService();
        var client = GetClient(service);
        var address = $"{(https ? "https" : "http")}://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var sending = client.GetStringAsync($"{address}/first", deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=localhost", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = certificateRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
        using Stream server = https ? new SslStream(peer.GetStream()) : peer.GetStream();
        if (server is SslStream tls)
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate
            }, deadline.Token);

        using var reader = new StreamReader(server, leaveOpen: true);
        foreach (var page in new[] { "first", "second" })
        {
            Assert.StartsWith($"GET /{page} HTTP/1.1", await reader.ReadLineAsync(deadline.Token));
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(deadline.Token))) { }
            await server.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: keep-alive\r\n\r\nOK"), deadline.Token);
            Assert.Equal("OK", await sending);
            if (page == "first")
                sending = client.GetStringAsync($"{address}/second", deadline.Token);
        }

        service.Dispose();
        await AssertPeerClosedAsync(peer.GetStream());
    }

    [Fact]
    public async Task TcpFailure_PropagatesTheSocketError()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var service = CreateService();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"http://127.0.0.1:{((IPEndPoint)reserved.LocalEndPoint!).Port}/");

        var failure = await Assert.ThrowsAsync<SocketException>(() => ConnectAsync(service, request, deadline.Token));
        Assert.Equal(SocketError.ConnectionRefused, failure.SocketErrorCode);
    }

    private static async Task AssertPeerClosedAsync(NetworkStream network)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var failure = await Record.ExceptionAsync(async () =>
        {
            var buffer = new byte[4096];
            while (await network.ReadAsync(buffer, deadline.Token) != 0) { }
        });
        if (failure != null)
        {
            var io = Assert.IsType<IOException>(failure);
            var socket = Assert.IsType<SocketException>(io.InnerException);
            Assert.Equal(SocketError.ConnectionReset, socket.SocketErrorCode);
        }
    }

    private static Task<Stream> ConnectAsync(HttpClientService service, HttpRequestMessage request, CancellationToken token)
    {
        var handler = Assert.IsType<SocketsHttpHandler>(typeof(HttpMessageInvoker)
            .GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(GetClient(service)));
        var context = Assert.IsType<SocketsHttpConnectionContext>(Activator.CreateInstance(
            typeof(SocketsHttpConnectionContext), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: new object[]
            {
                new DnsEndPoint(request.RequestUri!.Host, request.RequestUri.Port), request
            }, culture: null));
        Assert.NotNull(handler.ConnectCallback);
        return handler.ConnectCallback(context, token).AsTask();
    }

    private static HttpClient GetClient(HttpClientService service) =>
        Assert.IsType<HttpClient>(typeof(HttpClientService)
            .GetField("httpClient", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service));

    private static HttpClientService CreateService()
    {
        var configuration = Mock.Of<ILPSHttpClientConfiguration<HttpRequest>>(value =>
            value.PooledConnectionLifetime == TimeSpan.FromMinutes(1) &&
            value.PooledConnectionIdleTimeout == TimeSpan.FromMinutes(1) &&
            value.MaxConnectionsPerServer == 1 && value.Timeout == TimeSpan.FromSeconds(10));
        return new HttpClientService(configuration, Mock.Of<ILogger>(), Mock.Of<IRuntimeOperationIdProvider>(),
            Mock.Of<ICacheService<string>>(), Mock.Of<ICacheService<IHttpResponseVariableHolder>>(),
            Mock.Of<ISessionManager>(), Mock.Of<IMessageService>(), null, null,
            Mock.Of<IResponseProcessingService>(), Mock.Of<IVariableManager>(), Mock.Of<IPlaceholderResolverService>());
    }
}
