using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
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
    private const string HttpClientSection = "LPSAppSettings:HttpClient:";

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
        var settings = configuration == "missing-section" ? new Dictionary<string, string?>() : ValidClientSettings();
        if (configuration == "invalid-section")
            settings[HttpClientSection + "ClientTimeoutInSeconds"] = "0";
        if (configuration is not ("missing-section" or "missing-option"))
            settings[HttpClientSection + "AllowInvalidServerCertificates"] = configuration == "false" ? "false" : "true";

        var logger = new Mock<ILogger>();
        var config = LoadClientConfiguration(settings, logger.Object);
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

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    public async Task Redirects_RespectRunSettingsButPreviewShowsTheFirstResponse(bool includeSection, bool? allowAutoRedirect)
    {
        var settings = includeSection ? ValidClientSettings() : new Dictionary<string, string?>();
        if (allowAutoRedirect.HasValue)
            settings[HttpClientSection + "AllowAutoRedirect"] = allowAutoRedirect.Value.ToString();
        var config = LoadClientConfiguration(settings);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/start", () => Results.Redirect("/final", permanent: false, preserveMethod: true));
        app.MapGet("/final", () => "final response");
        await app.StartAsync(deadline.Token);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();

        using var run = HttpClientTransportFactory.Create(config, new CookieContainer());
        using var preview = HttpClientTransportFactory.CreatePreview(config, null);
        using var runResponse = await run.GetAsync($"{address}/start", deadline.Token);
        if (allowAutoRedirect ?? true)
        {
            Assert.Equal(HttpStatusCode.OK, runResponse.StatusCode);
            Assert.Equal("final response", await runResponse.Content.ReadAsStringAsync(deadline.Token));
        }
        else
        {
            Assert.Equal(HttpStatusCode.TemporaryRedirect, runResponse.StatusCode);
            Assert.Equal("/final", runResponse.Headers.Location?.OriginalString);
        }

        using var previewResponse = await preview.GetAsync($"{address}/start", deadline.Token);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, previewResponse.StatusCode);
        Assert.Equal("/final", previewResponse.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    public async Task Cookies_UseTheRunSettingOrPreviewToggleAndKeepManualHeaders(bool includeSection, bool? useCookies)
    {
        var settings = includeSection ? ValidClientSettings() : new Dictionary<string, string?>();
        if (useCookies.HasValue)
            settings[HttpClientSection + "UseCookies"] = useCookies.Value.ToString();
        var config = LoadClientConfiguration(settings);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/set", (HttpContext context) =>
        {
            context.Response.Cookies.Append("state", "stored");
            return Results.NoContent();
        });
        app.MapGet("/echo", (HttpContext context) => context.Request.Headers.Cookie.ToString());
        await app.StartAsync(deadline.Token);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();

        using var run = HttpClientTransportFactory.Create(config, new CookieContainer());
        using var preview = HttpClientTransportFactory.CreatePreview(config, new CookieContainer());
        using var previewWithoutCookies = HttpClientTransportFactory.CreatePreview(config, null);
        await CheckCookiesAsync(run, useCookies ?? true);
        await CheckCookiesAsync(preview, true);
        await CheckCookiesAsync(previewWithoutCookies, false);

        async Task CheckCookiesAsync(HttpClient client, bool expectAutomatic)
        {
            using var set = await client.GetAsync($"{address}/set", deadline.Token);
            Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);

            using var request = new HttpRequestMessage(HttpMethod.Get, $"{address}/echo");
            Assert.True(request.Headers.TryAddWithoutValidation("Cookie", "manual=sent"));
            using var response = await client.SendAsync(request, deadline.Token);
            response.EnsureSuccessStatusCode();
            var sent = await response.Content.ReadAsStringAsync(deadline.Token);
            Assert.Contains("manual=sent", sent);
            if (expectAutomatic)
                Assert.Contains("state=stored", sent);
            else
                Assert.Equal("manual=sent", sent);
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Compression_DefaultsOnAndCanBeDisabledForRuns(bool includeSection, bool? enabled)
    {
        var settings = includeSection ? ValidClientSettings() : new Dictionary<string, string?>();
        if (enabled.HasValue)
            settings[HttpClientSection + "EnableAutomaticDecompression"] = enabled.Value.ToString();
        var config = LoadClientConfiguration(settings);

        var decoded = Encoding.UTF8.GetBytes(new string('x', 1024));
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(decoded);
        var encoded = compressed.ToArray();
        var acceptEncoding = new ConcurrentQueue<string>();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.Run(async context =>
        {
            acceptEncoding.Enqueue(context.Request.Headers.AcceptEncoding.ToString());
            context.Response.Headers.ContentEncoding = "gzip";
            await context.Response.Body.WriteAsync(encoded, context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();

        using var run = HttpClientTransportFactory.Create(config, new CookieContainer());
        using var preview = HttpClientTransportFactory.CreatePreview(config, null);
        await CheckResponseAsync(run, enabled ?? true);
        await CheckResponseAsync(preview, automatic: true);
        if (enabled == false)
            await CheckResponseAsync(run, automatic: false, explicitHeader: true);

        async Task CheckResponseAsync(HttpClient client, bool automatic, bool explicitHeader = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (explicitHeader)
                request.Headers.AcceptEncoding.ParseAdd("gzip");
            using var response = await client.SendAsync(request, deadline.Token);
            response.EnsureSuccessStatusCode();
            Assert.True(acceptEncoding.TryDequeue(out var observed));
            if (automatic)
                Assert.Contains("gzip", observed.Split(',', StringSplitOptions.TrimEntries));
            else
                Assert.Equal(explicitHeader ? "gzip" : "", observed);
            Assert.Equal(automatic ? decoded : encoded, await response.Content.ReadAsByteArrayAsync(deadline.Token));
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, false)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    public async Task Http2_UsesTheConfiguredConnectionPolicyWhenTheFirstStreamIsBusy(bool preview, bool? enableMultiple)
    {
        var settings = ValidClientSettings();
        if (enableMultiple.HasValue)
            settings[HttpClientSection + "EnableMultipleHttp2Connections"] = enableMultiple.Value.ToString();
        var config = LoadClientConfiguration(settings);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.Http2.MaxStreamsPerConnection = 1;
            options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Protocols = HttpProtocols.Http2);
        });
        await using var app = builder.Build();
        app.Run(async context =>
        {
            context.Response.Headers["X-Connection"] = context.Connection.Id;
            if (context.Request.Path == "/hold")
            {
                await context.Response.StartAsync(context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                await releaseFirst.Task.WaitAsync(context.RequestAborted);
            }
            await context.Response.WriteAsync(context.Connection.Id, context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();

        using var client = preview ? HttpClientTransportFactory.CreatePreview(config, null)
            : HttpClientTransportFactory.Create(config, new CookieContainer());
        client.DefaultRequestVersion = HttpVersion.Version20;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        using var first = await client.GetAsync($"{address}/hold", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        var firstConnection = first.Headers.GetValues("X-Connection").Single();
        var second = client.GetStringAsync($"{address}/next", deadline.Token);
        var opensMultiple = enableMultiple ?? true;
        try
        {
            if (opensMultiple)
                Assert.NotEqual(firstConnection, await second);
            else
                await Assert.ThrowsAsync<TimeoutException>(() => second.WaitAsync(TimeSpan.FromMilliseconds(750), deadline.Token));
        }
        finally
        {
            releaseFirst.TrySetResult();
        }
        Assert.Equal(firstConnection, await first.Content.ReadAsStringAsync(deadline.Token));
        if (!opensMultiple)
            Assert.Equal(firstConnection, await second);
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

    private static Dictionary<string, string?> ValidClientSettings() => new()
    {
        [HttpClientSection + "ClientTimeoutInSeconds"] = "17",
        [HttpClientSection + "PooledConnectionLifeTimeInSeconds"] = "60",
        [HttpClientSection + "PooledConnectionIdleTimeoutInSeconds"] = "30",
        [HttpClientSection + "MaxConnectionsPerServer"] = "10",
        [HttpClientSection + "HeaderValidationMode"] = nameof(HeaderValidationMode.Lenient),
        [HttpClientSection + "AllowHostOverride"] = "false"
    };

    private static HttpClientConfiguration LoadClientConfiguration(Dictionary<string, string?> settings, ILogger? logger = null)
    {
        using var host = new HostBuilder()
            .ConfigureAppConfiguration((_, builder) => builder.AddInMemoryCollection(settings))
            .ConfigureServices((_, services) => services.AddSingleton(logger ?? Mock.Of<ILogger>()))
            .UseHttpClient()
            .Build();
        return Assert.IsType<HttpClientConfiguration>(
            host.Services.GetRequiredService<IClientConfiguration<HttpRequest>>());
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
