using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.LPSClients.CachService;
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.Monitoring.Hosts;
using LPS.Infrastructure.Monitoring.Metrics;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using LPS.UI.Common.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using HttpRequest = LPS.Domain.HttpRequest;
using HttpResponse = LPS.Domain.HttpResponse;
using ILogger = LPS.Domain.Common.Interfaces.ILogger;

namespace LPS.UnitTest;

public class HttpClientConnectionTests
{
    [Theory]
    [InlineData(false, "HTTP/1.1")]
    [InlineData(true, "HTTP/2")]
    public async Task Send_UsesPlatformTimingsOnTheFirstRequestOnly(bool https, string expectedProtocol)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var serverCertificate = https ? CreateCertificate() : null;
        using var clientCertificate = https ? CreateCertificate() : null;
        var requests = new ConcurrentQueue<(string Method, string Protocol, string Connection, bool TraceHeader, string? Certificate)>();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint =>
        {
            endpoint.Protocols = https ? HttpProtocols.Http1AndHttp2 : HttpProtocols.Http1;
            if (serverCertificate is not null)
                endpoint.UseHttps(serverCertificate, tls =>
                {
                    tls.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    tls.ClientCertificateValidation = (certificate, _, _) => certificate.Thumbprint == clientCertificate!.Thumbprint;
                    tls.OnAuthenticate = (_, _) => Thread.Sleep(125);
                });
        }));
        await using var app = builder.Build();
        app.Run(async context =>
        {
            requests.Enqueue((context.Request.Method, context.Request.Protocol, context.Connection.Id,
                context.Request.Headers.ContainsKey("traceparent"), context.Connection.ClientCertificate?.Thumbprint));
            await context.Response.WriteAsync("OK", context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();

        var config = HttpClientConfiguration.GetDefaultInstance();
        using var handler = HttpClientTransportFactory.CreateHandler(config, new CookieContainer(), clientCertificate);
        handler.UseProxy = false;
        if (serverCertificate is not null)
        {
            var policy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            policy.CustomTrustStore.Add(serverCertificate);
            handler.SslOptions.CertificateChainPolicy = policy;
        }
        using var transport = new HttpClient(handler);
        var logger = Mock.Of<ILogger>();
        var operation = Mock.Of<IRuntimeOperationIdProvider>();
        var messageService = new Mock<IMessageService>();
        messageService.Setup(messages => messages.BuildAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpRequest request, string _, CancellationToken _) =>
                (MessageService.CreateRequestMessage(request.Url.Url, request.HttpMethod, request.HttpVersion, false), 0L));
        var processor = new Mock<IResponseProcessingService>();
        processor.Setup(service => service.ProcessResponseAsync(It.IsAny<HttpResponseMessage>(), It.IsAny<HttpRequest>(),
                It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<HostKey>(), It.IsAny<CancellationToken>(), It.IsAny<BoundedBodyBuffer>()))
            .Returns(async (HttpResponseMessage result, HttpRequest request, bool _, string _, HostKey _,
                CancellationToken token, BoundedBodyBuffer _) =>
            {
                Assert.Equal("OK", await result.Content.ReadAsStringAsync(token));
                return (new HttpResponse.SetupCommand
                {
                    HttpRequestId = request.Id, StatusCode = result.StatusCode, IsSuccessStatusCode = result.IsSuccessStatusCode
                }, 0d, TimeSpan.FromMilliseconds(1));
            });
        var timings = new Dictionary<DurationMetricType, double>();
        var metrics = new Mock<IMetricsService>();
        metrics.Setup(service => service.TryUpdateDurationMetricAsync(It.IsAny<Guid>(), It.IsAny<DurationMetricType>(),
                It.IsAny<double>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, DurationMetricType, double, CancellationToken>((_, type, value, _) => timings.Add(type, value))
            .Returns(new ValueTask<bool>(true));
        using var client = new HttpClientService(config, logger, operation,
            Mock.Of<ICacheService<string>>(), Mock.Of<ICacheService<IHttpResponseVariableHolder>>(), Mock.Of<ISessionManager>(),
            messageService.Object, metrics.Object, Mock.Of<IHostMetricsService>(), processor.Object,
            Mock.Of<IVariableManager>(), Mock.Of<IPlaceholderResolverService>(), transport);
        var page = new HttpRequest(new HttpRequest.SetupCommand
        {
            Url = new URL(address), HttpMethod = "GET", HttpVersion = https ? "2.0" : "1.1"
        }, logger, operation);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(page, deadline.Token)).StatusCode);
        Assert.True(timings[DurationMetricType.TCPHandshakeTime] > 0);
        var firstByte = timings[DurationMetricType.TimeToFirstByte];
        var tlsTime = timings[DurationMetricType.TLSHandshakeTime];
        if (https)
            Assert.InRange(tlsTime, 100, firstByte);
        else
            Assert.Equal(0, tlsTime);
        Assert.Equal(1, timings[DurationMetricType.TotalTime] - firstByte, precision: 3);

        timings.Clear();
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(page, deadline.Token)).StatusCode);
        Assert.Equal(0, timings[DurationMetricType.TCPHandshakeTime]);
        Assert.Equal(0, timings[DurationMetricType.TLSHandshakeTime]);
        var received = requests.ToArray();
        Assert.Equal(2, received.Length);
        Assert.All(received, request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.Equal(expectedProtocol, request.Protocol);
            Assert.False(request.TraceHeader);
            Assert.Equal(clientCertificate?.Thumbprint, request.Certificate);
        });
        Assert.Equal(received[0].Connection, received[1].Connection);
    }

    [Theory]
    [InlineData("missing-section", false)]
    [InlineData("missing-option", false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData("invalid-section", false)]
    public async Task ServerCertificateValidation_RequiresValidExplicitOptIn(string configuration, bool acceptsUntrustedCertificate)
    {
        const string section = "LPSAppSettings:HttpClient:";
        var settings = new Dictionary<string, string?>();
        if (configuration != "missing-section")
        {
            settings[section + "ClientTimeoutInSeconds"] = configuration == "invalid-section" ? "0" : "17";
            settings[section + "PooledConnectionLifeTimeInSeconds"] = "60";
            settings[section + "PooledConnectionIdleTimeoutInSeconds"] = "30";
            settings[section + "MaxConnectionsPerServer"] = "10";
            settings[section + "HeaderValidationMode"] = nameof(HeaderValidationMode.Lenient);
            settings[section + "AllowHostOverride"] = "false";
            if (configuration != "missing-option")
                settings[section + "AllowInvalidServerCertificates"] = configuration == "false" ? "false" : "true";
        }

        var logger = new Mock<ILogger>();
        using var host = new HostBuilder()
            .ConfigureAppConfiguration((_, builder) => builder.AddInMemoryCollection(settings))
            .ConfigureServices((_, services) => services.AddSingleton(logger.Object))
            .UseHttpClient()
            .Build();
        var config = Assert.IsType<HttpClientConfiguration>(
            host.Services.GetRequiredService<IClientConfiguration<HttpRequest>>());
        var usesDefaults = configuration is "missing-section" or "invalid-section";
        Assert.Equal(usesDefaults ? HttpClientConfiguration.GetDefaultInstance().Timeout : TimeSpan.FromSeconds(17), config.Timeout);
        logger.Verify(log => log.Log(It.IsAny<string>(), It.Is<string>(message =>
            message.Contains("server certificate validation is disabled")), LPSLoggingLevel.Warning, CancellationToken.None),
            acceptsUntrustedCertificate ? Times.Once() : Times.Never());

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var certificate = CreateCertificate();
        var requests = 0;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        await using var app = builder.Build();
        app.Run(async context =>
        {
            Interlocked.Increment(ref requests);
            await context.Response.WriteAsync("OK", context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();

        using var handler = HttpClientTransportFactory.CreateHandler(config, new CookieContainer());
        handler.UseProxy = false;
        using var client = new HttpClient(handler);
        if (acceptsUntrustedCertificate)
            Assert.Equal("OK", await client.GetStringAsync(address, deadline.Token));
        else
            Assert.Equal(HttpRequestError.SecureConnectionError, (await Assert.ThrowsAsync<HttpRequestException>(
                () => client.GetStringAsync(address, deadline.Token))).HttpRequestError);
        Assert.Equal(acceptsUntrustedCertificate ? 1 : 0, Volatile.Read(ref requests));
    }

    [Fact]
    public async Task ConnectFailure_PropagatesTheSocketError()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = HttpClientTransportFactory.Create(HttpClientConfiguration.GetDefaultInstance(), new CookieContainer());
        var uri = $"http://127.0.0.1:{((IPEndPoint)reserved.LocalEndPoint!).Port}/";
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(uri, deadline.Token));
        Assert.Equal(SocketError.ConnectionRefused, Assert.IsType<SocketException>(failure.InnerException).SocketErrorCode);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=LPS local TLS test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var pfx = generated.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
}
